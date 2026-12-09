using System.Runtime.InteropServices;
using Windows.Win32;
using Windows.Win32.Foundation;
using Windows.Win32.UI.WindowsAndMessaging;

namespace STool.Platform.Windows.Capture;

/// <summary>
/// Temporary WH_KEYBOARD_LL global Esc fallback installed ONLY while screenshot overlay is active
/// (ARCHITECTURE.md §2.3), guaranteeing Esc exits 100% of the time even if focus was lost.
/// </summary>
public sealed class GlobalEscHook : IDisposable
{
    private const uint VkEscape = 0x1B;
    private readonly Action _onEscape;
    private HOOKPROC? _hookProc;
    private nint _hookHandleRaw;
    private int _disposed;

    public GlobalEscHook(Action onEscape)
    {
        _onEscape = onEscape;
    }

    ~GlobalEscHook()
    {
        UnhookInternal();
    }

    public unsafe bool Install()
    {
        if (Volatile.Read(ref _disposed) != 0 || Volatile.Read(ref _hookHandleRaw) != 0)
        {
            return false;
        }

        _hookProc = HookCallback;
        var hModule = PInvoke.GetModuleHandle((PCWSTR)null);
        var handle = PInvoke.SetWindowsHookEx(
            WINDOWS_HOOK_ID.WH_KEYBOARD_LL,
            _hookProc,
            new HINSTANCE(hModule.Value),
            0);

        if (handle.IsNull)
        {
            _hookProc = null;
            return false;
        }

        Volatile.Write(ref _hookHandleRaw, (nint)handle.Value);
        return true;
    }

    public static bool EnsureForeground(nint hwnd)
    {
        if (hwnd == 0) return false;
        var handle = new HWND(hwnd);
        _ = PInvoke.SetForegroundWindow(handle);
        return PInvoke.GetForegroundWindow() == handle;
    }

    private unsafe LRESULT HookCallback(int nCode, WPARAM wParam, LPARAM lParam)
    {
        var currentHandle = new HHOOK((void*)Volatile.Read(ref _hookHandleRaw));
        if (nCode >= 0)
        {
            // Never call IntPtr.ToInt32(); compare nuint directly.
            var msg = wParam.Value;
            if (msg == PInvoke.WM_KEYDOWN || msg == PInvoke.WM_SYSKEYDOWN)
            {
                var kb = *(KBDLLHOOKSTRUCT*)lParam.Value;
                if (kb.vkCode == VkEscape)
                {
                    try
                    {
                        _onEscape();
                    }
                    catch
                    {
                        // Never allow managed exceptions to cross Win32 hook boundary.
                    }

                    return new LRESULT(1);
                }
            }
        }

        return PInvoke.CallNextHookEx(currentHandle, nCode, wParam, lParam);
    }

    private unsafe void UnhookInternal()
    {
        var raw = Interlocked.Exchange(ref _hookHandleRaw, 0);
        if (raw != 0)
        {
            PInvoke.UnhookWindowsHookEx(new HHOOK((void*)raw));
        }

        _hookProc = null;
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        UnhookInternal();
        GC.SuppressFinalize(this);
    }
}
