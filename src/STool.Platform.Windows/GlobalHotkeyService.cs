using System.Collections.Concurrent;
using System.Runtime.InteropServices;
using STool.Core.Configuration;
using STool.Core.Diagnostics;
using Windows.Win32;
using Windows.Win32.Foundation;
using Windows.Win32.UI.Input.KeyboardAndMouse;
using Windows.Win32.UI.WindowsAndMessaging;

namespace STool.Platform.Windows;

public sealed record HotkeyRegistrationResult(
    HotkeyAction Action,
    bool Success,
    string? ErrorMessage = null);

public sealed class GlobalHotkeyService : IDisposable
{
    private const uint WmExecuteWork = PInvoke.WM_APP + 1;

    private readonly DiagnosticLogger _logger;
    private readonly ConcurrentQueue<Action> _workQueue = new();
    private readonly ManualResetEventSlim _ready = new(false);
    private readonly Dictionary<HotkeyAction, HotkeyBinding> _activeBindings = [];

    private Thread? _messageThread;
    private HWND _hwnd;
    private string? _windowClassName;
    private WNDPROC? _wndProcDelegate;
    private bool _paused;
    private volatile bool _disposed;
    private readonly object _readyLock = new();

    public GlobalHotkeyService(DiagnosticLogger logger)
    {
        _logger = logger;
    }

    public event Action<HotkeyAction>? HotkeyPressed;

    public void Start()
    {
        if (_messageThread is not null) return;

        _messageThread = new Thread(MessageLoop)
        {
            Name = "STool.GlobalHotkeys",
            IsBackground = true
        };
        _messageThread.SetApartmentState(ApartmentState.STA);
        _messageThread.Start();
        _ready.Wait(TimeSpan.FromSeconds(5));
    }

    public IReadOnlyDictionary<HotkeyAction, HotkeyRegistrationResult> ApplyBindings(HotkeySettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        Start();

        var snapshot = settings.Clone();
        return InvokeOnMessageThread(() =>
        {
            UnregisterAllInternal();
            _activeBindings.Clear();

            var results = new Dictionary<HotkeyAction, HotkeyRegistrationResult>();
            foreach (var action in Enum.GetValues<HotkeyAction>())
            {
                var binding = snapshot.Get(action);
                _activeBindings[action] = binding;

                if (_paused || binding.IsEmpty)
                {
                    results[action] = new HotkeyRegistrationResult(action, true);
                    continue;
                }

                results[action] = RegisterSingleInternal(action, binding);
            }

            return (IReadOnlyDictionary<HotkeyAction, HotkeyRegistrationResult>)results;
        });
    }

    public void SetPaused(bool paused)
    {
        if (_messageThread is null) return;

        InvokeOnMessageThread(() =>
        {
            if (_paused == paused) return true;
            _paused = paused;

            if (_paused)
            {
                UnregisterAllInternal();
            }
            else
            {
                foreach (var (action, binding) in _activeBindings)
                {
                    if (!binding.IsEmpty)
                    {
                        RegisterSingleInternal(action, binding);
                    }
                }
            }

            return true;
        });
    }

    private HotkeyRegistrationResult RegisterSingleInternal(HotkeyAction action, HotkeyBinding binding)
    {
        var mods = ConvertModifiers(binding.Modifiers) | HOT_KEY_MODIFIERS.MOD_NOREPEAT;
        var ok = PInvoke.RegisterHotKey(_hwnd, (int)action, mods, binding.VirtualKey);
        if (!ok)
        {
            var err = Marshal.GetLastWin32Error();
            var userMessage = $"{binding.ToDisplayString()} 已被占用";
            _logger.Warn("Hotkeys", $"RegisterHotKey failed for {action}: {userMessage} (Win32={err})");
            return new HotkeyRegistrationResult(action, false, userMessage);
        }

        return new HotkeyRegistrationResult(action, true);
    }

    private void UnregisterAllInternal()
    {
        if (_hwnd.IsNull) return;
        foreach (var action in Enum.GetValues<HotkeyAction>())
        {
            PInvoke.UnregisterHotKey(_hwnd, (int)action);
        }
    }

    private static HOT_KEY_MODIFIERS ConvertModifiers(HotkeyModifiers modifiers)
    {
        var result = (HOT_KEY_MODIFIERS)0;
        if (modifiers.HasFlag(HotkeyModifiers.Alt)) result |= HOT_KEY_MODIFIERS.MOD_ALT;
        if (modifiers.HasFlag(HotkeyModifiers.Control)) result |= HOT_KEY_MODIFIERS.MOD_CONTROL;
        if (modifiers.HasFlag(HotkeyModifiers.Shift)) result |= HOT_KEY_MODIFIERS.MOD_SHIFT;
        if (modifiers.HasFlag(HotkeyModifiers.Win)) result |= HOT_KEY_MODIFIERS.MOD_WIN;
        return result;
    }

    private T InvokeOnMessageThread<T>(Func<T> func)
    {
        ObjectDisposedException.ThrowIf(_disposed || _hwnd.IsNull, this);

        if (Thread.CurrentThread == _messageThread)
        {
            return func();
        }

        var tcs = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
        _workQueue.Enqueue(() =>
        {
            try
            {
                tcs.TrySetResult(func());
            }
            catch (Exception ex)
            {
                tcs.TrySetException(ex);
            }
        });

        if (_disposed || !PInvoke.PostMessage(_hwnd, WmExecuteWork, default, default))
        {
            throw new InvalidOperationException("Failed to post work to global hotkey message thread.");
        }

        if (!tcs.Task.Wait(TimeSpan.FromSeconds(3)))
        {
            throw new TimeoutException("Timed out waiting for global hotkey message thread.");
        }

        return tcs.Task.GetAwaiter().GetResult();
    }

    private unsafe void MessageLoop()
    {
        _windowClassName = $"STool_HotkeyHost_{Guid.NewGuid():N}";
        _wndProcDelegate = WndProc;
        var hInstance = PInvoke.GetModuleHandle((PCWSTR)null);
        var instanceHandle = new HINSTANCE(hInstance.Value);
        var hwndMessage = new HWND((nint)(-3));

        ushort registeredAtom = 0;
        fixed (char* classNamePtr = _windowClassName)
        {
            var wc = new WNDCLASSEXW
            {
                cbSize = (uint)Marshal.SizeOf<WNDCLASSEXW>(),
                lpfnWndProc = _wndProcDelegate,
                hInstance = instanceHandle,
                lpszClassName = classNamePtr
            };

            registeredAtom = PInvoke.RegisterClassEx(wc);
            if (registeredAtom != 0)
            {
                _hwnd = PInvoke.CreateWindowEx(
                    0,
                    classNamePtr,
                    classNamePtr,
                    0,
                    0, 0, 0, 0,
                    hwndMessage,
                    default,
                    instanceHandle,
                    null);
            }
        }

        lock (_readyLock)
        {
            if (!_disposed) _ready.Set();
        }

        if (_hwnd.IsNull)
        {
            if (registeredAtom != 0 && _windowClassName is not null)
            {
                fixed (char* classNamePtr = _windowClassName)
                {
                    PInvoke.UnregisterClass(classNamePtr, instanceHandle);
                }
            }

            _logger.Error("Hotkeys", $"CreateWindowEx(HWND_MESSAGE) failed: Win32={Marshal.GetLastWin32Error()}");
            return;
        }

        while (PInvoke.GetMessage(out var msg, HWND.Null, 0, 0) > 0)
        {
            PInvoke.TranslateMessage(msg);
            PInvoke.DispatchMessage(msg);
        }

        UnregisterAllInternal();
        PInvoke.DestroyWindow(_hwnd);
        _hwnd = HWND.Null;

        if (_windowClassName is not null)
        {
            fixed (char* classNamePtr = _windowClassName)
            {
                PInvoke.UnregisterClass(classNamePtr, instanceHandle);
            }
        }
    }

    private LRESULT WndProc(HWND hwnd, uint msg, WPARAM wParam, LPARAM lParam)
    {
        if (msg == PInvoke.WM_HOTKEY)
        {
            // Never call IntPtr.ToInt32() on 64-bit WPARAM; inspect nuint directly.
            var rawId = wParam.Value;
            if (rawId is >= (nuint)HotkeyAction.Screenshot and <= (nuint)HotkeyAction.Settings)
            {
                var action = (HotkeyAction)(uint)rawId;
                try
                {
                    HotkeyPressed?.Invoke(action);
                }
                catch (Exception ex)
                {
                    _logger.Error("Hotkeys", $"Hotkey handler for {action} failed", ex);
                }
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
                    _logger.Error("Hotkeys", "Hotkey message-thread work item failed", ex);
                }
            }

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
