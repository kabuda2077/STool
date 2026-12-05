using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform;

namespace STool.App.Services;

/// <summary>
/// Generates crisp runtime window &amp; tray icons so STool v2 stays portable with zero missing icon assets.
/// </summary>
public static class AppIconFactory
{
    public static WindowIcon CreateAppIcon()
    {
        using var bitmap = RenderIconBitmap(64);
        using var ms = new MemoryStream();
        bitmap.Save(ms);
        ms.Position = 0;
        return new WindowIcon(ms);
    }

    private static RenderTargetBitmap RenderIconBitmap(int size)
    {
        var rtb = new RenderTargetBitmap(new PixelSize(size, size), new Vector(96, 96));
        using var ctx = rtb.CreateDrawingContext();

        var bgBrush = new SolidColorBrush(Color.Parse("#18181D"));
        var accentBrush = new SolidColorBrush(Color.Parse("#0066CC"));
        var whiteBrush = Brushes.White;

        // Rounded dark ink square
        ctx.DrawRectangle(bgBrush, null, new RoundedRect(new Rect(2, 2, size - 4, size - 4), 14, 14));

        // Crisp "S" letter
        var sText = new FormattedText(
            "S",
            System.Globalization.CultureInfo.InvariantCulture,
            FlowDirection.LeftToRight,
            new Typeface("Segoe UI", FontStyle.Normal, FontWeight.Bold),
            36,
            whiteBrush);
        ctx.DrawText(sText, new Point(15, 7));

        // Signature Apple System Blue dot
        ctx.DrawEllipse(accentBrush, null, new Point(46, 44), 5.5, 5.5);

        return rtb;
    }
}
