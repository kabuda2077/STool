using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Microsoft.Win32;

namespace STool.App.Services;

/// <summary>
/// Renders STool v2's geometric "S." app icon (white ceramic tile matching STool.ico)
/// and borderless Windows taskbar theme-adaptive system tray icon.
/// </summary>
public static class AppIconFactory
{
    private const string AppSGeometryPath =
        "M38.5 21.5C38.5 17.5 34.8 15 29.5 15C23.8 15 20 18.2 20 22.8" +
        "C20 27.6 24.1 29.6 30.2 31C36.4 32.4 40 34.6 40 39.8" +
        "C40 44.8 35.6 48.5 29.2 48.5C23.4 48.5 19.5 45.6 19 41.5";

    private const string TraySGeometryPath =
        "M15.2 7.2C15.2 5.4 13.5 4.2 10.9 4.2C8.2 4.2 6.4 5.7 6.4 7.8" +
        "C6.4 10.1 8.4 11 11.3 11.7C14.2 12.4 16 13.5 16 16" +
        "C16 18.4 13.9 20 10.8 20C8.1 20 6.2 18.7 5.9 16.8";

    private static readonly Geometry AppSGeometry = Geometry.Parse(AppSGeometryPath);
    private static readonly Geometry TraySGeometry = Geometry.Parse(TraySGeometryPath);

    private static WindowIcon? _cachedAppIcon;

    /// <summary>
    /// Returns a cached white-ceramic tile "S." icon used by STool windows and Alt+Tab.
    /// </summary>
    public static WindowIcon CreateAppIcon()
    {
        if (_cachedAppIcon is not null)
        {
            return _cachedAppIcon;
        }

        using var bitmap = RenderAppIconBitmap(64);
        using var ms = new MemoryStream();
        bitmap.Save(ms);
        ms.Position = 0;
        _cachedAppIcon = new WindowIcon(ms);
        return _cachedAppIcon;
    }

    /// <summary>
    /// Creates a borderless high-contrast "S." tray icon PNG byte array that adapts automatically to
    /// Windows light/dark taskbar theme (dark ink on light taskbar, pure white on dark taskbar).
    /// </summary>
    public static byte[] CreateTrayIconPngBytes()
    {
        var isLightTaskbar = IsWindowsTaskbarLight();
        using var bitmap = RenderTrayIconBitmap(32, isLightTaskbar);
        using var ms = new MemoryStream();
        bitmap.Save(ms);
        return ms.ToArray();
    }

    public static WindowIcon CreateTrayIcon()
    {
        using var ms = new MemoryStream(CreateTrayIconPngBytes());
        return new WindowIcon(ms);
    }

    private static bool IsWindowsTaskbarLight()
    {
        try
        {
            var value = Registry.GetValue(
                @"HKEY_CURRENT_USER\Software\Microsoft\Windows\CurrentVersion\Themes\Personalize",
                "SystemUsesLightTheme",
                1);
            return value is int i && i != 0;
        }
        catch
        {
            return true;
        }
    }

    private static RenderTargetBitmap RenderAppIconBitmap(int size)
    {
        var rtb = new RenderTargetBitmap(new PixelSize(size, size), new Vector(96, 96));
        using var ctx = rtb.CreateDrawingContext();
        var scale = size / 64.0;

        using (ctx.PushTransform(Matrix.CreateScale(scale, scale)))
        {
            // Subtle bottom ceramic lift shadow
            ctx.DrawRectangle(
                new SolidColorBrush(Color.FromArgb(14, 24, 24, 29)),
                null,
                new RoundedRect(new Rect(2.6, 3.4, 58.8, 58.8), 14.0, 14.0));
            ctx.DrawRectangle(
                new SolidColorBrush(Color.FromArgb(20, 24, 24, 29)),
                null,
                new RoundedRect(new Rect(3.0, 2.7, 58.0, 58.0), 13.6, 13.6));

            // White ceramic tile with whisper-thin 1px hairline border
            var tileBg = new LinearGradientBrush
            {
                StartPoint = new RelativePoint(0, 0, RelativeUnit.Relative),
                EndPoint = new RelativePoint(0, 1, RelativeUnit.Relative),
                GradientStops =
                [
                    new GradientStop(Color.Parse("#FFFFFF"), 0),
                    new GradientStop(Color.Parse("#F0F1F5"), 1)
                ]
            };
            var borderPen = new Pen(new SolidColorBrush(Color.FromArgb(36, 24, 24, 29)), 1.0);
            ctx.DrawRectangle(tileBg, borderPen, new RoundedRect(new Rect(3.0, 2.0, 58.0, 58.0), 13.5, 13.5));

            // Optical center-of-mass balance (-0.5, -0.8) + hanging baseline-grounded Apple Blue dot
            using (ctx.PushTransform(Matrix.CreateTranslation(-0.5, -0.8)))
            {
                var sPen = new Pen(
                    new SolidColorBrush(Color.Parse("#18181D")),
                    6.5,
                    lineCap: PenLineCap.Round,
                    lineJoin: PenLineJoin.Round);
                ctx.DrawGeometry(null, sPen, AppSGeometry);
            }

            var blueDot = new SolidColorBrush(Color.Parse("#0066CC"));
            ctx.DrawEllipse(blueDot, null, new Point(49.3, 45.7), 4.0, 4.0);
        }

        return rtb;
    }

    private static RenderTargetBitmap RenderTrayIconBitmap(int size, bool isLightTaskbar)
    {
        var rtb = new RenderTargetBitmap(new PixelSize(size, size), new Vector(96, 96));
        using var ctx = rtb.CreateDrawingContext();
        var scale = size / 24.0;

        using (ctx.PushTransform(Matrix.CreateScale(scale, scale)))
        {
            var inkColor = isLightTaskbar ? Color.Parse("#18181D") : Colors.White;
            var dotColor = isLightTaskbar ? Color.Parse("#0066CC") : Color.Parse("#2E90FA");

            using (ctx.PushTransform(Matrix.CreateTranslation(-0.2, 0)))
            {
                var sPen = new Pen(
                    new SolidColorBrush(inkColor),
                    2.8,
                    lineCap: PenLineCap.Round,
                    lineJoin: PenLineJoin.Round);
                ctx.DrawGeometry(null, sPen, TraySGeometry);
            }

            ctx.DrawEllipse(new SolidColorBrush(dotColor), null, new Point(20.1, 18.6), 1.85, 1.85);
        }

        return rtb;
    }
}
