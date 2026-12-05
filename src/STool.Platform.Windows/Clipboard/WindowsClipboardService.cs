using System.Collections.Concurrent;
using System.Runtime.InteropServices;
using System.Text;
using STool.Core.Clipboard;
using STool.Core.Diagnostics;
using Windows.Win32;
using Windows.Win32.Foundation;
using Windows.Win32.System.Memory;
using Windows.Win32.System.Threading;
using Windows.Win32.UI.Shell;
using Windows.Win32.UI.WindowsAndMessaging;

namespace STool.Platform.Windows.Clipboard;

/// <summary>
/// Hardened Win32 Clipboard service (ARCHITECTURE.md §2.2):
/// - Strict separation of dedicated Reader STA thread and dedicated Writer STA thread (never UI thread, never await Task.Delay on STA).
/// - Custom clipboard format tag ("STool.v2.SelfWrite") for exact self-write suppression.
/// - Fail-closed privacy format filtering (ExcludeClipboardContentFromMonitorProcessing, Clipboard Viewer Ignore, CanIncludeInClipboardHistory).
/// - Excluded process filtering via owner/foreground executable name.
/// - Zero ForegroundPaste / SendInput.
/// </summary>
public sealed class WindowsClipboardService : IDisposable
{
    private const uint CfUnicodeText = 13;
    private const uint CfDib = 8;
    private const uint CfHDrop = 15;
    private const uint WmQuitReader = PInvoke.WM_APP + 10;

    private readonly DiagnosticLogger _logger;
    private readonly Func<bool> _isRecordingEnabled;
    private readonly Func<string, bool> _isProcessExcluded;

    private readonly BlockingCollection<Action> _writerQueue = [];
    private readonly ManualResetEventSlim _readerReady = new(false);

    private uint _fmtSelfWrite;
    private uint _fmtPng;
    private uint _fmtExcludeMonitor;
    private uint _fmtViewerIgnore;
    private uint _fmtCanIncludeHistory;

    private Thread? _readerThread;
    private Thread? _writerThread;
    private HWND _readerHwnd;
    private WNDPROC? _readerWndProc;
    private string? _readerClassName;
    private bool _started;
    private bool _disposed;

    public WindowsClipboardService(
        DiagnosticLogger logger,
        Func<bool> isRecordingEnabled,
        Func<string, bool> isProcessExcluded)
    {
        _logger = logger;
        _isRecordingEnabled = isRecordingEnabled;
        _isProcessExcluded = isProcessExcluded;
    }

    public event Action<ClipboardCapturePayload>? ClipboardCaptured;

    public void Start()
    {
        if (_started) return;
        _started = true;

        _fmtSelfWrite = RegisterFormat("STool.v2.SelfWrite");
        _fmtPng = RegisterFormat("PNG");
        _fmtExcludeMonitor = RegisterFormat("ExcludeClipboardContentFromMonitorProcessing");
        _fmtViewerIgnore = RegisterFormat("Clipboard Viewer Ignore");
        _fmtCanIncludeHistory = RegisterFormat("CanIncludeInClipboardHistory");

        _writerThread = new Thread(WriterLoop)
        {
            Name = "STool.ClipboardWriterSTA",
            IsBackground = true
        };
        _writerThread.SetApartmentState(ApartmentState.STA);
        _writerThread.Start();

        _readerThread = new Thread(ReaderLoop)
        {
            Name = "STool.ClipboardReaderSTA",
            IsBackground = true
        };
        _readerThread.SetApartmentState(ApartmentState.STA);
        _readerThread.Start();
        _readerReady.Wait(TimeSpan.FromSeconds(5));
    }

    public Task<bool> WriteTextAsync(string text)
    {
        Start();
        var tcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        if (_writerQueue.IsAddingCompleted)
        {
            tcs.SetResult(false);
            return tcs.Task;
        }

        _writerQueue.Add(() => tcs.SetResult(WriteTextOnWriterSta(text)));
        return tcs.Task;
    }

    public async Task<bool> WriteImagePngAsync(byte[] pngBytes, bool suppressHistoryRecord = true)
    {
        if (pngBytes.Length == 0) return false;
        Start();

        // Decode PNG -> universal 32bpp CF_DIB on an MTA ThreadPool thread (never block STA on WinRT async).
        var dibBytes = await Task.Run(() =>
            DibPngCodec.TryConvertPngToDib(pngBytes, out var dib) ? dib : null);

        var tcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        if (_writerQueue.IsAddingCompleted)
        {
            tcs.SetResult(false);
            return await tcs.Task;
        }

        _writerQueue.Add(() => tcs.SetResult(WriteImageOnWriterSta(pngBytes, dibBytes, suppressHistoryRecord)));
        return await tcs.Task;
    }

    public Task<bool> WriteFilesAsync(IReadOnlyList<string> filePaths)
    {
        Start();
        var tcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        if (_writerQueue.IsAddingCompleted)
        {
            tcs.SetResult(false);
            return tcs.Task;
        }

        var snapshot = filePaths.Where(FileOrDirExists).ToList();
        if (snapshot.Count == 0)
        {
            tcs.SetResult(false);
            return tcs.Task;
        }

        _writerQueue.Add(() => tcs.SetResult(WriteFilesOnWriterSta(snapshot)));
        return tcs.Task;
    }

    private void WriterLoop()
    {
        try
        {
            foreach (var work in _writerQueue.GetConsumingEnumerable())
            {
                try
                {
                    work();
                }
                catch (Exception ex)
                {
                    _logger.Error("ClipboardWriter", "Clipboard write failed", ex);
                }
            }
        }
        catch (OperationCanceledException)
        {
        }
    }

    private unsafe void ReaderLoop()
    {
        _readerClassName = $"STool_ClipReader_{Guid.NewGuid():N}";
        _readerWndProc = ReaderWndProc;
        var hInstance = PInvoke.GetModuleHandle((PCWSTR)null);
        var instanceHandle = new HINSTANCE(hInstance.Value);
        var hwndMessage = new HWND((nint)(-3));

        fixed (char* clsPtr = _readerClassName)
        {
            var wc = new WNDCLASSEXW
            {
                cbSize = (uint)Marshal.SizeOf<WNDCLASSEXW>(),
                lpfnWndProc = _readerWndProc,
                hInstance = instanceHandle,
                lpszClassName = clsPtr
            };

            PInvoke.RegisterClassEx(wc);
            _readerHwnd = PInvoke.CreateWindowEx(
                0,
                clsPtr,
                clsPtr,
                0,
                0, 0, 0, 0,
                hwndMessage,
                default,
                instanceHandle,
                null);
        }

        if (!_readerHwnd.IsNull)
        {
            PInvoke.AddClipboardFormatListener(_readerHwnd);
        }

        _readerReady.Set();

        if (_readerHwnd.IsNull)
        {
            _logger.Error("ClipboardReader", "Failed to create clipboard listener message window.");
            return;
        }

        while (PInvoke.GetMessage(out var msg, HWND.Null, 0, 0) > 0)
        {
            PInvoke.TranslateMessage(msg);
            PInvoke.DispatchMessage(msg);
        }

        PInvoke.RemoveClipboardFormatListener(_readerHwnd);
        PInvoke.DestroyWindow(_readerHwnd);
        _readerHwnd = HWND.Null;

        fixed (char* clsPtr = _readerClassName)
        {
            PInvoke.UnregisterClass(clsPtr, instanceHandle);
        }
    }

    private LRESULT ReaderWndProc(HWND hwnd, uint msg, WPARAM wParam, LPARAM lParam)
    {
        if (msg == PInvoke.WM_CLIPBOARDUPDATE)
        {
            HandleClipboardUpdateOnReaderSta();
            return new LRESULT(0);
        }

        if (msg == WmQuitReader)
        {
            PInvoke.PostQuitMessage(0);
            return new LRESULT(0);
        }

        return PInvoke.DefWindowProc(hwnd, msg, wParam, lParam);
    }

    private void HandleClipboardUpdateOnReaderSta()
    {
        if (!_isRecordingEnabled()) return;

        // Exact self-write suppression (no fragile time-window guesses).
        if (_fmtSelfWrite != 0 && PInvoke.IsClipboardFormatAvailable(_fmtSelfWrite))
        {
            return;
        }

        // Fail-closed privacy checks before reading any data.
        if (_fmtExcludeMonitor != 0 && PInvoke.IsClipboardFormatAvailable(_fmtExcludeMonitor)) return;
        if (_fmtViewerIgnore != 0 && PInvoke.IsClipboardFormatAvailable(_fmtViewerIgnore)) return;

        var sourceApp = ResolveClipboardSourceProcessName();
        if (!string.IsNullOrEmpty(sourceApp) && _isProcessExcluded(sourceApp))
        {
            return;
        }

        if (!TryOpenClipboardOnSta(_readerHwnd))
        {
            return;
        }

        ClipboardCapturePayload? captured = null;
        try
        {
            // Re-check self-write and privacy formats inside the lock.
            if (_fmtSelfWrite != 0 && PInvoke.IsClipboardFormatAvailable(_fmtSelfWrite)) return;
            if (_fmtExcludeMonitor != 0 && PInvoke.IsClipboardFormatAvailable(_fmtExcludeMonitor)) return;
            if (_fmtViewerIgnore != 0 && PInvoke.IsClipboardFormatAvailable(_fmtViewerIgnore)) return;

            if (_fmtCanIncludeHistory != 0 && PInvoke.IsClipboardFormatAvailable(_fmtCanIncludeHistory))
            {
                if (!TryReadDwordFormat(_fmtCanIncludeHistory, out var canInclude) || canInclude == 0)
                {
                    // Fail-closed: if unreadable or 0, do not record.
                    return;
                }
            }

            if (PInvoke.IsClipboardFormatAvailable(CfHDrop))
            {
                var files = ReadFileListLocked();
                if (files.Count > 0)
                {
                    captured = ClipboardCapturePayload.FromFiles(files, sourceApp);
                }
            }
            else if (_fmtPng != 0 && PInvoke.IsClipboardFormatAvailable(_fmtPng))
            {
                var pngBytes = ReadRawBytesLocked(_fmtPng);
                if (pngBytes is not null &&
                    pngBytes.Length <= ClipboardCapturePayload.MaxImageBytes &&
                    DibPngCodec.TryReadPngDimensions(pngBytes, out var w, out var h) &&
                    w > 1 && h > 1)
                {
                    captured = ClipboardCapturePayload.FromImage(pngBytes, w, h, sourceApp);
                }
            }
            else if (PInvoke.IsClipboardFormatAvailable(CfDib))
            {
                var dibBytes = ReadRawBytesLocked(CfDib);
                if (dibBytes is not null &&
                    DibPngCodec.TryConvertDibToPng(dibBytes, out var pngBytes, out var w, out var h) &&
                    pngBytes.Length <= ClipboardCapturePayload.MaxImageBytes)
                {
                    captured = ClipboardCapturePayload.FromImage(pngBytes, w, h, sourceApp);
                }
            }
            else if (PInvoke.IsClipboardFormatAvailable(CfUnicodeText))
            {
                var text = ReadUnicodeTextLocked();
                if (!string.IsNullOrWhiteSpace(text))
                {
                    captured = ClipboardCapturePayload.FromText(text, sourceApp);
                }
            }
        }
        catch (Exception ex)
        {
            _logger.Warn("ClipboardReader", $"Failed reading clipboard update: {ex.Message}");
        }
        finally
        {
            PInvoke.CloseClipboard();
        }

        if (captured is not null)
        {
            ClipboardCaptured?.Invoke(captured);
        }
    }

    private bool WriteTextOnWriterSta(string text)
    {
        if (!TryOpenClipboardOnSta(HWND.Null)) return false;
        try
        {
            if (!PInvoke.EmptyClipboard()) return false;
            var bytes = Encoding.Unicode.GetBytes(text + "\0");
            if (!SetGlobalBytesLocked(CfUnicodeText, bytes)) return false;
            AttachSelfWriteMarkerLocked();
            return true;
        }
        finally
        {
            PInvoke.CloseClipboard();
        }
    }

    private bool WriteImageOnWriterSta(byte[] pngBytes, byte[]? dibBytes, bool suppressHistoryRecord)
    {
        if (pngBytes.Length == 0) return false;

        if (!TryOpenClipboardOnSta(HWND.Null)) return false;
        try
        {
            if (!PInvoke.EmptyClipboard()) return false;

            var wroteAny = false;
            if (dibBytes is { Length: > 40 } && SetGlobalBytesLocked(CfDib, dibBytes))
            {
                wroteAny = true;
            }

            if (_fmtPng != 0 && SetGlobalBytesLocked(_fmtPng, pngBytes))
            {
                wroteAny = true;
            }

            if (!wroteAny) return false;

            if (suppressHistoryRecord)
            {
                AttachSelfWriteMarkerLocked();
            }

            return true;
        }
        finally
        {
            PInvoke.CloseClipboard();
        }
    }

    private bool WriteFilesOnWriterSta(IReadOnlyList<string> paths)
    {
        if (!TryOpenClipboardOnSta(HWND.Null)) return false;
        try
        {
            if (!PInvoke.EmptyClipboard()) return false;

            // Build Win32 DROPFILES (20 bytes header + double-null-terminated UTF-16 path list)
            var joined = string.Join('\0', paths) + "\0\0";
            var pathBytes = Encoding.Unicode.GetBytes(joined);
            var buffer = new byte[20 + pathBytes.Length];
            // pFiles = 20
            BitConverter.TryWriteBytes(buffer.AsSpan(0, 4), 20);
            // fWide = 1 (Unicode)
            BitConverter.TryWriteBytes(buffer.AsSpan(16, 4), 1);
            Buffer.BlockCopy(pathBytes, 0, buffer, 20, pathBytes.Length);

            if (!SetGlobalBytesLocked(CfHDrop, buffer)) return false;
            AttachSelfWriteMarkerLocked();
            return true;
        }
        finally
        {
            PInvoke.CloseClipboard();
        }
    }

    private void AttachSelfWriteMarkerLocked()
    {
        if (_fmtSelfWrite != 0)
        {
            SetGlobalBytesLocked(_fmtSelfWrite, [1]);
        }
    }

    private static unsafe bool SetGlobalBytesLocked(uint format, byte[] data)
    {
        var hGlobal = PInvoke.GlobalAlloc(GLOBAL_ALLOC_FLAGS.GMEM_MOVEABLE, (nuint)data.Length);
        if (hGlobal.IsNull) return false;

        var ptr = PInvoke.GlobalLock(hGlobal);
        if (ptr is null)
        {
            PInvoke.GlobalFree(hGlobal);
            return false;
        }

        try
        {
            Marshal.Copy(data, 0, (nint)ptr, data.Length);
        }
        finally
        {
            PInvoke.GlobalUnlock(hGlobal);
        }

        var res = PInvoke.SetClipboardData(format, new HANDLE(hGlobal.Value));
        if (res.IsNull)
        {
            PInvoke.GlobalFree(hGlobal);
            return false;
        }

        return true;
    }

    private static bool TryOpenClipboardOnSta(HWND owner)
    {
        // Synchronous short sleep on dedicated STA thread — NEVER await Task.Delay.
        for (var i = 0; i < 6; i++)
        {
            if (PInvoke.OpenClipboard(owner))
            {
                return true;
            }

            Thread.Sleep(20);
        }

        return false;
    }

    private static unsafe bool TryReadDwordFormat(uint format, out uint value)
    {
        value = 0;
        var handle = PInvoke.GetClipboardData(format);
        if (handle.IsNull) return false;

        var hGlobal = new HGLOBAL(handle.Value);
        var size = PInvoke.GlobalSize(hGlobal);
        if (size < 4) return false;

        var ptr = PInvoke.GlobalLock(hGlobal);
        if (ptr is null) return false;
        try
        {
            value = *(uint*)ptr;
            return true;
        }
        finally
        {
            PInvoke.GlobalUnlock(hGlobal);
        }
    }

    private static unsafe string? ReadUnicodeTextLocked()
    {
        var handle = PInvoke.GetClipboardData(CfUnicodeText);
        if (handle.IsNull) return null;

        var hGlobal = new HGLOBAL(handle.Value);
        var ptr = PInvoke.GlobalLock(hGlobal);
        if (ptr is null) return null;
        try
        {
            return Marshal.PtrToStringUni((nint)ptr);
        }
        finally
        {
            PInvoke.GlobalUnlock(hGlobal);
        }
    }

    private static unsafe byte[]? ReadRawBytesLocked(uint format)
    {
        var handle = PInvoke.GetClipboardData(format);
        if (handle.IsNull) return null;

        var hGlobal = new HGLOBAL(handle.Value);
        var size = PInvoke.GlobalSize(hGlobal);
        // Allow up to 64 MB raw uncompressed DIB (e.g. 4K 32bpp = 33 MB); final PNG is capped at MaxImageBytes (20 MB).
        var maxRawBytes = format == CfDib
            ? 64UL * 1024 * 1024
            : (ulong)ClipboardCapturePayload.MaxImageBytes + 1024 * 1024;
        if (size == 0 || size > maxRawBytes)
        {
            return null;
        }

        var ptr = PInvoke.GlobalLock(hGlobal);
        if (ptr is null) return null;
        try
        {
            var bytes = new byte[(int)size];
            Marshal.Copy((nint)ptr, bytes, 0, bytes.Length);
            return bytes;
        }
        finally
        {
            PInvoke.GlobalUnlock(hGlobal);
        }
    }

    private static unsafe List<string> ReadFileListLocked()
    {
        var files = new List<string>();
        var handle = PInvoke.GetClipboardData(CfHDrop);
        if (handle.IsNull) return files;

        var hDrop = new HDROP(handle.Value);
        var count = PInvoke.DragQueryFile(hDrop, 0xFFFFFFFF, default, 0);
        var max = Math.Min(count, 256u);

        for (uint i = 0; i < max; i++)
        {
            var len = PInvoke.DragQueryFile(hDrop, i, default, 0);
            if (len == 0) continue;

            var buf = new char[len + 1];
            fixed (char* ptr = buf)
            {
                var written = PInvoke.DragQueryFile(hDrop, i, new PWSTR(ptr), len + 1);
                if (written > 0)
                {
                    files.Add(new string(buf, 0, (int)written));
                }
            }
        }

        return files;
    }

    private static unsafe string ResolveClipboardSourceProcessName()
    {
        var hwnd = PInvoke.GetClipboardOwner();
        if (hwnd.IsNull)
        {
            hwnd = PInvoke.GetForegroundWindow();
        }

        if (hwnd.IsNull) return string.Empty;

        uint pid = 0;
        _ = PInvoke.GetWindowThreadProcessId(hwnd, &pid);
        if (pid == 0) return string.Empty;

        var hProc = PInvoke.OpenProcess(PROCESS_ACCESS_RIGHTS.PROCESS_QUERY_LIMITED_INFORMATION, false, pid);
        if (hProc.IsNull) return string.Empty;

        try
        {
            var buf = new char[512];
            uint len = (uint)buf.Length;
            fixed (char* ptr = buf)
            {
                if (PInvoke.QueryFullProcessImageName(hProc, 0, new PWSTR(ptr), &len) && len > 0)
                {
                    var fullPath = new string(buf, 0, (int)len);
                    return Path.GetFileName(fullPath);
                }
            }
        }
        finally
        {
            PInvoke.CloseHandle(hProc);
        }

        return string.Empty;
    }

    private static unsafe uint RegisterFormat(string name)
    {
        fixed (char* ptr = name)
        {
            return PInvoke.RegisterClipboardFormat(new PCWSTR(ptr));
        }
    }

    private static bool FileOrDirExists(string path) => File.Exists(path) || Directory.Exists(path);

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;

        try
        {
            _writerQueue.CompleteAdding();
            _writerThread?.Join(1000);
        }
        catch
        {
        }

        if (!_readerHwnd.IsNull)
        {
            PInvoke.PostMessage(_readerHwnd, WmQuitReader, default, default);
            _readerThread?.Join(1000);
        }

        _writerQueue.Dispose();
        _readerReady.Dispose();
    }
}
