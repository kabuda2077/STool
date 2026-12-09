using System.Collections.Concurrent;
using System.Runtime.InteropServices;
using STool.Core.Diagnostics;
using Windows.Win32;
using Windows.Win32.Foundation;
using Windows.Win32.UI.Shell;
using Windows.Win32.UI.WindowsAndMessaging;

namespace STool.Platform.Windows;

/// <summary>
/// Native Win32 Shell_NotifyIcon host that supports custom-styled Avalonia right-click menus,
/// Explorer restart recovery (TaskbarCreated), and taskbar theme change notifications.
/// </summary>
public sealed class WindowsTrayIconService : IDisposable
{
    private const uint TrayIconId = 1;
    private const uint WmEndSession = 0x0016;
    private const uint WmTrayCallback = PInvoke.WM_APP + 20;
    private const uint WmExecuteWork = PInvoke.WM_APP + 21;

    private readonly DiagnosticLogger _logger;
    private readonly ConcurrentQueue<Action> _workQueue = new();
    private readonly ManualResetEventSlim _ready = new(false);
    private readonly object _readyLock = new();
    private volatile bool _disposed;

    private Thread? _messageThread;
    private HWND _hwnd;
    private HICON _hIcon;
    private string? _windowClassName;
    private WNDPROC? _wndProcDelegate;
    private uint _wmTaskbarCreated;
    private string _tooltip = "STool";
    private bool _visible;
    private bool _addedToTray;

    public WindowsTrayIconService(DiagnosticLogger logger)
    {
        _logger = logger;
    }

    public event Action? LeftClicked;
    public event Action<int, int>? RightClicked;
    public event Action? SystemThemeChanged;
    public event Action? OsShutdownRequested;

    public void Start(byte[] iconPngBytes, string tooltip, bool isVisible)
    {
        if (_messageThread is not null || _disposed) return;

        _tooltip = string.IsNullOrWhiteSpace(tooltip) ? "STool" : tooltip;
        _visible = isVisible;

        var initialIconCopy = iconPngBytes.ToArray();
        _messageThread = new Thread(() => MessageLoop(initialIconCopy))
        {
            Name = "STool.TrayIcon",
            IsBackground = true
        };
        _messageThread.SetApartmentState(ApartmentState.STA);
        _messageThread.Start();
        _ready.Wait(TimeSpan.FromSeconds(5));
    }

    public void SetVisible(bool visible)
    {
        if (_disposed || _hwnd.IsNull) return;
        PostWork(() =>
        {
            _visible = visible;
            SyncTrayIconLocked();
        });
    }

    public void UpdateIcon(byte[] iconPngBytes)
    {
        if (_disposed || _hwnd.IsNull || iconPngBytes.Length == 0) return;
        var copy = iconPngBytes.ToArray();
        PostWork(() =>
        {
            ReplaceIconHandleLocked(copy);
            if (_visible)
            {
                SyncTrayIconLocked();
            }
        });
    }

    private void PostWork(Action work)
    {
        if (_disposed || _hwnd.IsNull) return;
        _workQueue.Enqueue(work);
        PInvoke.PostMessage(_hwnd, WmExecuteWork, default, default);
    }

    private unsafe void MessageLoop(byte[] initialIconPng)
    {
        _windowClassName = $"STool_TrayHost_{Guid.NewGuid():N}";
        _wndProcDelegate = WndProc;
        var hInstance = new HINSTANCE(PInvoke.GetModuleHandle((PCWSTR)null).Value);

        fixed (char* taskCreatedName = "TaskbarCreated")
        {
            _wmTaskbarCreated = PInvoke.RegisterWindowMessage(taskCreatedName);
        }

        ushort registeredAtom = 0;
        fixed (char* classNamePtr = _windowClassName)
        {
            var wc = new WNDCLASSEXW
            {
                cbSize = (uint)Marshal.SizeOf<WNDCLASSEXW>(),
                lpfnWndProc = _wndProcDelegate,
                hInstance = hInstance,
                lpszClassName = classNamePtr
            };

            registeredAtom = PInvoke.RegisterClassEx(wc);
            if (registeredAtom != 0)
            {
                // Hidden top-level window (NOT HWND_MESSAGE) so it receives TaskbarCreated & WM_SETTINGCHANGE broadcasts.
                _hwnd = PInvoke.CreateWindowEx(
                    0,
                    classNamePtr,
                    classNamePtr,
                    0,
                    0, 0, 0, 0,
                    HWND.Null,
                    default,
                    hInstance,
                    null);
            }
        }

        if (!_hwnd.IsNull)
        {
            ReplaceIconHandleLocked(initialIconPng);
            SyncTrayIconLocked();
        }
        else
        {
            if (registeredAtom != 0 && _windowClassName is not null)
            {
                fixed (char* classNamePtr = _windowClassName)
                {
                    PInvoke.UnregisterClass(classNamePtr, hInstance);
                }
            }

            _logger.Error("TrayIcon", $"CreateWindowEx failed: Win32={Marshal.GetLastWin32Error()}");
        }

        lock (_readyLock)
        {
            if (!_disposed) _ready.Set();
        }

        if (_hwnd.IsNull)
        {
            return;
        }

        while (PInvoke.GetMessage(out var msg, HWND.Null, 0, 0) > 0)
        {
            PInvoke.TranslateMessage(msg);
            PInvoke.DispatchMessage(msg);
        }

        RemoveTrayIconLocked();
        DestroyIconHandleLocked();
        PInvoke.DestroyWindow(_hwnd);
        _hwnd = HWND.Null;

        if (_windowClassName is not null)
        {
            fixed (char* classNamePtr = _windowClassName)
            {
                PInvoke.UnregisterClass(classNamePtr, hInstance);
            }
        }
    }

    private unsafe void ReplaceIconHandleLocked(byte[] pngBytes)
    {
        if (pngBytes.Length == 0) return;

        HICON nextIcon;
        fixed (byte* ptr = pngBytes)
        {
            nextIcon = PInvoke.CreateIconFromResourceEx(
                ptr,
                (uint)pngBytes.Length,
                true,
                0x00030000,
                32,
                32,
                IMAGE_FLAGS.LR_DEFAULTCOLOR);
        }

        if (nextIcon.IsNull)
        {
            _logger.Warn("TrayIcon", $"CreateIconFromResourceEx failed: Win32={Marshal.GetLastWin32Error()}");
            return;
        }

        DestroyIconHandleLocked();
        _hIcon = nextIcon;
    }

    private void DestroyIconHandleLocked()
    {
        if (!_hIcon.IsNull)
        {
            PInvoke.DestroyIcon(_hIcon);
            _hIcon = default;
        }
    }

    private unsafe void SyncTrayIconLocked()
    {
        if (_hwnd.IsNull) return;

        if (!_visible)
        {
            RemoveTrayIconLocked();
            return;
        }

        var nid = BuildNotifyIconData();
        if (_addedToTray)
        {
            if (!PInvoke.Shell_NotifyIcon(NOTIFY_ICON_MESSAGE.NIM_MODIFY, &nid))
            {
                _addedToTray = PInvoke.Shell_NotifyIcon(NOTIFY_ICON_MESSAGE.NIM_ADD, &nid);
            }
        }
        else
        {
            _addedToTray = PInvoke.Shell_NotifyIcon(NOTIFY_ICON_MESSAGE.NIM_ADD, &nid);
        }
    }

    private unsafe void RemoveTrayIconLocked()
    {
        if (!_addedToTray || _hwnd.IsNull) return;
        var nid = new NOTIFYICONDATAW
        {
            cbSize = (uint)Marshal.SizeOf<NOTIFYICONDATAW>(),
            hWnd = _hwnd,
            uID = TrayIconId
        };
        _ = PInvoke.Shell_NotifyIcon(NOTIFY_ICON_MESSAGE.NIM_DELETE, &nid);
        _addedToTray = false;
    }

    private unsafe NOTIFYICONDATAW BuildNotifyIconData()
    {
        var nid = new NOTIFYICONDATAW
        {
            cbSize = (uint)Marshal.SizeOf<NOTIFYICONDATAW>(),
            hWnd = _hwnd,
            uID = TrayIconId,
            uFlags = NOTIFY_ICON_DATA_FLAGS.NIF_MESSAGE | NOTIFY_ICON_DATA_FLAGS.NIF_ICON | NOTIFY_ICON_DATA_FLAGS.NIF_TIP,
            uCallbackMessage = WmTrayCallback,
            hIcon = _hIcon
        };

        var tipSpan = nid.szTip.AsSpan();
        var maxLen = Math.Min(_tooltip.Length, tipSpan.Length - 1);
        _tooltip.AsSpan(0, maxLen).CopyTo(tipSpan);
        tipSpan[maxLen] = '\0';

        return nid;
    }

    private LRESULT WndProc(HWND hwnd, uint msg, WPARAM wParam, LPARAM lParam)
    {
        if (msg == WmTrayCallback)
        {
            var trayEvent = (uint)(lParam.Value & 0xFFFF);
            try
            {
                if (trayEvent == PInvoke.WM_LBUTTONUP)
                {
                    LeftClicked?.Invoke();
                }
                else if (trayEvent == PInvoke.WM_RBUTTONUP || trayEvent == PInvoke.WM_CONTEXTMENU)
                {
                    if (PInvoke.GetCursorPos(out var pt))
                    {
                        RightClicked?.Invoke(pt.X, pt.Y);
                    }
                }
            }
            catch (Exception ex)
            {
                _logger.Error("TrayIcon", "Tray click callback failed", ex);
            }

            return new LRESULT(0);
        }

        if (msg == WmExecuteWork)
        {
            while (_workQueue.TryDequeue(out var work))
            {
                try
                {
                    work();
                }
                catch (Exception ex)
                {
                    _logger.Error("TrayIcon", "Tray work item failed", ex);
                }
            }

            return new LRESULT(0);
        }

        if (_wmTaskbarCreated != 0 && msg == _wmTaskbarCreated)
        {
            _addedToTray = false;
            if (_visible)
            {
                SyncTrayIconLocked();
            }

            return new LRESULT(0);
        }

        if (msg == PInvoke.WM_SETTINGCHANGE)
        {
            var section = lParam.Value != 0 ? Marshal.PtrToStringUni(lParam.Value) : null;
            if (string.Equals(section, "ImmersiveColorSet", StringComparison.OrdinalIgnoreCase))
            {
                try
                {
                    SystemThemeChanged?.Invoke();
                }
                catch (Exception ex)
                {
                    _logger.Error("TrayIcon", "SystemThemeChanged callback failed", ex);
                }
            }
        }
        else if (msg == WmEndSession && wParam.Value != 0)
        {
            RemoveTrayIconLocked();
            DestroyIconHandleLocked();
            try
            {
                OsShutdownRequested?.Invoke();
            }
            catch
            {
            }

            PInvoke.PostQuitMessage(0);
            return new LRESULT(0);
        }

        return PInvoke.DefWindowProc(hwnd, msg, wParam, lParam);
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;

        var hwnd = _hwnd;
        if (!hwnd.IsNull)
        {
            _workQueue.Enqueue(() => PInvoke.PostQuitMessage(0));
            PInvoke.PostMessage(hwnd, WmExecuteWork, default, default);
            _messageThread?.Join(1500);
        }

        lock (_readyLock)
        {
            _ready.Dispose();
        }
    }
}
