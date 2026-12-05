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
    private HHOOK _hookHandle;
    private bool _disposed;

    public GlobalEscHook(Action onEscape)
    {
        _onEscape = onEscape;
    }

    public unsafe void Install()
    {
        if (!_hookHandle.IsNull || _disposed) return;

        _hookProc = HookCallback;
        var hModule = PInvoke.GetModuleHandle((PCWSTR)null);
        _hookHandle = PInvoke.SetWindowsHookEx(
            WINDOWS_HOOK_ID.WH_KEYBOARD_LL,
            _hookProc,
            new HINSTANCE(hModule.Value),
            0);
    }

    public static bool EnsureForeground(nint hwnd)
    {
        if (hwnd == 0) return false;
        var handle = new HWND(hwnd);
        _ = PInvoke.AllowSetForegroundWindow(unchecked((uint)-1));
        _ = PInvoke.SetForegroundWindow(handle);
        return PInvoke.GetForegroundWindow() == handle;
    }

    private unsafe LRESULT HookCallback(int nCode, WPARAM wParam, LPARAM lParam)
    {
        if (nCode >= 0)
        {
            // Never call IntPtr.ToInt32(); compare nuint directly.
            var msg = wParam.Value;
            if (msg == PInvoke.WM_KEYDOWN || msg == PInvoke.WM_SYSKEYDOWN)
            {
                var kb = *(KBDLLHOOKSTRUCT*)lParam.Value;
                if (kb.vkCode == VkEscape)
                {
                    _onEscape();
                    return new LRESULT(1);
                }
            }
        }

        return PInvoke.CallNextHookEx(_hookHandle, nCode, wParam, lParam);
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;

        if (!_hookHandle.IsNull)
        {
            PInvoke.UnhookWindowsHookEx(_hookHandle);
            _hookHandle = default;
        }

        _hookProc = null;
    }
}
