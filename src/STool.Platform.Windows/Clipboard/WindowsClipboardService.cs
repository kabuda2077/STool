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
    private const ulong MaxUnicodeTextBytes = 4UL * 1024 * 1024; // 2M UTF-16 chars cap

    private readonly DiagnosticLogger _logger;
    private readonly Func<bool> _isRecordingEnabled;
    private readonly Func<string, bool> _isProcessExcluded;

    private readonly BlockingCollection<Action> _writerQueue = [];
    private readonly ManualResetEventSlim _readerReady = new(false);
    private readonly object _readyLock = new();

    private uint _fmtSelfWrite;
    private uint _fmtInternalSource;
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
    private volatile bool _disposed;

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
        if (_started || _disposed) return;
        _started = true;

        _fmtSelfWrite = RegisterFormat("STool.v2.SelfWrite");
        _fmtInternalSource = RegisterFormat("STool.v2.InternalSource");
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
        if (_disposed) return Task.FromResult(false);
        Start();
        return EnqueueWrite(() => WriteTextOnWriterSta(text));
    }

    public async Task<bool> WriteImagePngAsync(byte[] pngBytes, bool suppressHistoryRecord = true)
    {
        if (pngBytes.Length == 0 || _disposed) return false;
        Start();

        // Decode PNG -> universal 32bpp CF_DIB on an MTA ThreadPool thread (never block STA on WinRT async).
        var dibBytes = await Task.Run(() =>
            DibPngCodec.TryConvertPngToDib(pngBytes, out var dib) ? dib : null);

        if (_disposed) return false;
        return await EnqueueWrite(() => WriteImageOnWriterSta(pngBytes, dibBytes, suppressHistoryRecord));
    }

    public Task<bool> WriteFilesAsync(IReadOnlyList<string> filePaths)
    {
        if (_disposed) return Task.FromResult(false);
        Start();

        var snapshot = filePaths.Where(FileOrDirExists).ToList();
        if (snapshot.Count == 0)
        {
            return Task.FromResult(false);
        }

        return EnqueueWrite(() => WriteFilesOnWriterSta(snapshot));
    }

    private Task<bool> EnqueueWrite(Func<bool> writeAction)
    {
        var tcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        if (_disposed || _writerQueue.IsAddingCompleted)
        {
            tcs.TrySetResult(false);
            return tcs.Task;
        }

        try
        {
            _writerQueue.Add(() =>
            {
                try
                {
                    tcs.TrySetResult(writeAction());
                }
                catch (Exception ex)
                {
                    _logger.Error("ClipboardWriter", "Clipboard write failed", ex);
                    tcs.TrySetResult(false);
                }
            });
        }
        catch (Exception ex) when (ex is InvalidOperationException or ObjectDisposedException)
        {
            tcs.TrySetResult(false);
        }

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

        ushort registeredAtom = 0;
        fixed (char* clsPtr = _readerClassName)
        {
            var wc = new WNDCLASSEXW
            {
                cbSize = (uint)Marshal.SizeOf<WNDCLASSEXW>(),
                lpfnWndProc = _readerWndProc,
                hInstance = instanceHandle,
                lpszClassName = clsPtr
            };

            registeredAtom = PInvoke.RegisterClassEx(wc);
            if (registeredAtom != 0)
            {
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
        }

        if (!_readerHwnd.IsNull)
        {
            PInvoke.AddClipboardFormatListener(_readerHwnd);
        }

        lock (_readyLock)
        {
            if (!_disposed) _readerReady.Set();
        }

        if (_readerHwnd.IsNull)
        {
            if (registeredAtom != 0 && _readerClassName is not null)
            {
                fixed (char* clsPtr = _readerClassName)
                {
                    PInvoke.UnregisterClass(clsPtr, instanceHandle);
                }
            }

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
            try
            {
                HandleClipboardUpdateOnReaderSta();
            }
            catch (Exception ex)
            {
                _logger.Error("ClipboardReader", "Unhandled error in clipboard listener", ex);
            }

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

        var isInternalSource = _fmtInternalSource != 0 && PInvoke.IsClipboardFormatAvailable(_fmtInternalSource);
        var sourceApp = isInternalSource ? "STool.exe" : ResolveClipboardSourceProcessName();
        if (!isInternalSource && !string.IsNullOrEmpty(sourceApp) && _isProcessExcluded(sourceApp))
        {
            return;
        }

        if (!TryOpenClipboardOnSta(_readerHwnd))
        {
            _logger.Warn("ClipboardReader", "Failed to open clipboard after retries.");
            return;
        }

        ClipboardCapturePayload? captured = null;
        byte[]? rawDibBytes = null;
        string? fallbackText = null;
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

            if (captured is null && _fmtPng != 0 && PInvoke.IsClipboardFormatAvailable(_fmtPng))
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

            if (captured is null && PInvoke.IsClipboardFormatAvailable(CfDib))
            {
                // Copy raw DIB bytes inside the lock; encode PNG AFTER CloseClipboard so other apps are never blocked.
                rawDibBytes = ReadRawBytesLocked(CfDib);
            }

            if (captured is null && PInvoke.IsClipboardFormatAvailable(CfUnicodeText))
            {
                fallbackText = ReadUnicodeTextLocked();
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

        // Convert raw DIB to PNG outside the global clipboard lock.
        if (captured is null && rawDibBytes is not null)
        {
            try
            {
                if (DibPngCodec.TryConvertDibToPng(rawDibBytes, out var pngBytes, out var w, out var h) &&
                    pngBytes.Length <= ClipboardCapturePayload.MaxImageBytes)
                {
                    captured = ClipboardCapturePayload.FromImage(pngBytes, w, h, sourceApp);
                }
            }
            catch (Exception ex)
            {
                _logger.Warn("ClipboardReader", $"Failed encoding DIB clipboard image: {ex.Message}");
            }
        }

        if (captured is null && !string.IsNullOrWhiteSpace(fallbackText))
        {
            captured = ClipboardCapturePayload.FromText(fallbackText, sourceApp);
        }

        if (captured is not null)
        {
            try
            {
                ClipboardCaptured?.Invoke(captured);
            }
            catch (Exception ex)
            {
                _logger.Error("ClipboardReader", "ClipboardCaptured subscriber failed", ex);
            }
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
            else if (_fmtInternalSource != 0)
            {
                SetGlobalBytesLocked(_fmtInternalSource, [1]);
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
        for (var i = 0; i < 10; i++)
        {
            if (PInvoke.OpenClipboard(owner))
            {
                return true;
            }

            if (i < 9)
            {
                Thread.Sleep(25);
            }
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
        var byteSize = PInvoke.GlobalSize(hGlobal);
        if (byteSize < 2 || byteSize > MaxUnicodeTextBytes)
        {
            return null;
        }

        var ptr = PInvoke.GlobalLock(hGlobal);
        if (ptr is null) return null;
        try
        {
            var maxChars = (int)(byteSize / 2);
            var span = new ReadOnlySpan<char>(ptr, maxChars);
            var nullIndex = span.IndexOf('\0');
            if (nullIndex >= 0)
            {
                span = span[..nullIndex];
            }

            return span.Length == 0 ? null : new string(span);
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
            var buf = new char[1024];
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

        var readerHwnd = _readerHwnd;
        if (!readerHwnd.IsNull)
        {
            PInvoke.PostMessage(readerHwnd, WmQuitReader, default, default);
            _readerThread?.Join(1000);
        }

        _writerQueue.Dispose();
        lock (_readyLock)
        {
            _readerReady.Dispose();
        }
    }
}
