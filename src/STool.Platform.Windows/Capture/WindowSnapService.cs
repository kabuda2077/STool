using System.Runtime.InteropServices;
using Windows.Win32;
using Windows.Win32.Foundation;
using Windows.Win32.Graphics.Dwm;
using Windows.Win32.UI.WindowsAndMessaging;

namespace STool.Platform.Windows.Capture;

public static class WindowSnapService
{
    public static (int X, int Y)? TryGetCursorPosition() =>
        PInvoke.GetCursorPos(out var pt) ? (pt.X, pt.Y) : null;

    public static unsafe IReadOnlyList<PhysicalRect> CaptureVisibleWindowRects(int virtualLeft, int virtualTop, int virtualWidth, int virtualHeight)
    {
        var results = new List<PhysicalRect>();
        var currentPid = (uint)Environment.ProcessId;

        PInvoke.EnumWindows((hwnd, lParam) =>
        {
            if (!PInvoke.IsWindowVisible(hwnd) || PInvoke.IsIconic(hwnd))
            {
                return true;
            }

            uint pid = 0;
            _ = PInvoke.GetWindowThreadProcessId(hwnd, &pid);
            if (pid == currentPid)
            {
                return true;
            }

            var exStyle = (WINDOW_EX_STYLE)PInvoke.GetWindowLong(hwnd, WINDOW_LONG_PTR_INDEX.GWL_EXSTYLE);
            if (exStyle.HasFlag(WINDOW_EX_STYLE.WS_EX_TOOLWINDOW))
            {
                return true;
            }

            int cloaked = 0;
            var hrCloak = PInvoke.DwmGetWindowAttribute(hwnd, DWMWINDOWATTRIBUTE.DWMWA_CLOAKED, &cloaked, sizeof(int));
            if (hrCloak.Succeeded && cloaked != 0)
            {
                return true;
            }

            RECT rawRect;
            var hrBounds = PInvoke.DwmGetWindowAttribute(
                hwnd,
                DWMWINDOWATTRIBUTE.DWMWA_EXTENDED_FRAME_BOUNDS,
                &rawRect,
                (uint)Marshal.SizeOf<RECT>());

            if (!hrBounds.Succeeded && !PInvoke.GetWindowRect(hwnd, out rawRect))
            {
                return true;
            }

            var x = Math.Max(0, rawRect.left - virtualLeft);
            var y = Math.Max(0, rawRect.top - virtualTop);
            var right = Math.Min(virtualWidth, rawRect.right - virtualLeft);
            var bottom = Math.Min(virtualHeight, rawRect.bottom - virtualTop);
            var w = right - x;
            var h = bottom - y;

            if (w >= 40 && h >= 40 && !(w >= virtualWidth && h >= virtualHeight))
            {
                results.Add(new PhysicalRect(x, y, w, h));
            }

            return true;
        }, default);

        return results;
    }
}
