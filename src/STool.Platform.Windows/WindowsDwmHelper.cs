using Windows.Win32;
using Windows.Win32.Foundation;
using Windows.Win32.Graphics.Dwm;

namespace STool.Platform.Windows;

/// <summary>
/// Windows 11 DWM frame helpers for transparent borderless floating surfaces
/// (Quick-Look image preview and pinned screenshots).
/// </summary>
public static class WindowsDwmHelper
{
    // Windows 11 DWMWA_COLOR_NONE (0xFFFFFFFE): suppresses the 1px DWM window border.
    private const uint DwmColorNone = 0xFFFFFFFE;

    /// <summary>
    /// Suppresses Windows 11 DWM rounded border and non-client frame rendering on a
    /// transparent borderless window so only the app-drawn surface and drop shadow appear.
    /// Safe no-op on Windows 10.
    /// </summary>
    public static unsafe void DisableNativeFrame(nint hwnd)
    {
        if (hwnd == 0) return;

        var nativeHwnd = new HWND(hwnd);

        var ncPolicy = (int)DWMNCRENDERINGPOLICY.DWMNCRP_DISABLED;
        _ = PInvoke.DwmSetWindowAttribute(
            nativeHwnd,
            DWMWINDOWATTRIBUTE.DWMWA_NCRENDERING_POLICY,
            &ncPolicy,
            sizeof(int));

        var cornerPref = (int)DWM_WINDOW_CORNER_PREFERENCE.DWMWCP_DONOTROUND;
        _ = PInvoke.DwmSetWindowAttribute(
            nativeHwnd,
            DWMWINDOWATTRIBUTE.DWMWA_WINDOW_CORNER_PREFERENCE,
            &cornerPref,
            sizeof(int));

        var borderColor = DwmColorNone;
        _ = PInvoke.DwmSetWindowAttribute(
            nativeHwnd,
            DWMWINDOWATTRIBUTE.DWMWA_BORDER_COLOR,
            &borderColor,
            sizeof(uint));

        var disableTransitions = 1;
        _ = PInvoke.DwmSetWindowAttribute(
            nativeHwnd,
            DWMWINDOWATTRIBUTE.DWMWA_TRANSITIONS_FORCEDISABLED,
            &disableTransitions,
            sizeof(int));
    }

    /// <summary>
    /// Cloaks or uncloaks a top-level window in DWM so the app can finish rendering its first GPU frame
    /// invisibly before revealing it atomically with zero flash.
    /// </summary>
    public static unsafe bool SetCloaked(nint hwnd, bool cloaked)
    {
        if (hwnd == 0) return false;
        var value = cloaked ? 1 : 0;
        var hr = PInvoke.DwmSetWindowAttribute(
            new HWND(hwnd),
            DWMWINDOWATTRIBUTE.DWMWA_CLOAK,
            &value,
            sizeof(int));
        return hr.Succeeded;
    }
}
