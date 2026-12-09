using System.Globalization;
using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using STool.Core.Ocr;
using STool.Platform.Windows.Capture;

namespace STool.Overlay;

public enum AnnotationTool
{
    None,
    Rectangle,
    Ellipse,
    Arrow,
    Pen,
    Text,
    Mosaic
}

public enum AnnotationSize
{
    Thin = 0,
    Medium = 1,
    Thick = 2
}

public sealed class AnnotationItem
{
    public AnnotationTool Tool { get; init; }
    public Color Color { get; init; }
    public double StrokeWidth { get; init; }
    public int MosaicBlockSize { get; init; } = 16;
    public Point Start { get; set; }
    public Point End { get; set; }
    public List<Point> Points { get; } = [];
    public string Text { get; set; } = string.Empty;
    public double FontSize { get; init; } = 18;

    internal WriteableBitmap? CachedMosaicBitmap { get; set; }
    internal int CachedMosaicX0 { get; set; }
    internal int CachedMosaicY0 { get; set; }
    internal int CachedMosaicX1 { get; set; }
    internal int CachedMosaicY1 { get; set; }
    internal int CachedMosaicBlock { get; set; }

    public void DisposeCachedResources()
    {
        CachedMosaicBitmap?.Dispose();
        CachedMosaicBitmap = null;
        CachedMosaicX0 = CachedMosaicY0 = CachedMosaicX1 = CachedMosaicY1 = CachedMosaicBlock = 0;
    }
}

public static class AnnotationPalette
{
    public static readonly Color[] Colors =
    [
        Color.Parse("#E11D48"), // Red
        Color.Parse("#EA580C"), // Orange
        Color.Parse("#EAB308"), // Yellow
        Color.Parse("#16A34A"), // Green
        Color.Parse("#0066CC"), // Apple System Blue
        Color.Parse("#18181D"), // Ink Black
        Color.Parse("#FFFFFF")  // White (drawn with dark ring in subbar)
    ];

    public static double GetStrokeWidth(AnnotationSize size) => size switch
    {
        AnnotationSize.Thin => 2.5,
        AnnotationSize.Medium => 4.5,
        AnnotationSize.Thick => 8.0,
        _ => 4.5
    };

    public static double GetFontSize(AnnotationSize size) => size switch
    {
        AnnotationSize.Thin => 16,
        AnnotationSize.Medium => 22,
        AnnotationSize.Thick => 30,
        _ => 22
    };

    public static int GetMosaicBlockSize(AnnotationSize size) => size switch
    {
        AnnotationSize.Thin => 10,
        AnnotationSize.Medium => 16,
        AnnotationSize.Thick => 24,
        _ => 16
    };
}

public sealed class AnnotationHistory
{
    private readonly List<AnnotationItem> _committed = [];
    private readonly Stack<AnnotationItem> _redoStack = new();

    public IReadOnlyList<AnnotationItem> Items => _committed;
    public bool CanUndo => _committed.Count > 0;
    public bool CanRedo => _redoStack.Count > 0;

    public void Commit(AnnotationItem item)
    {
        _committed.Add(item);
        while (_redoStack.Count > 0)
        {
            _redoStack.Pop().DisposeCachedResources();
        }
    }

    public bool Undo()
    {
        if (_committed.Count == 0) return false;
        var last = _committed[^1];
        _committed.RemoveAt(_committed.Count - 1);
        _redoStack.Push(last);
        return true;
    }

    public bool Redo()
    {
        if (_redoStack.Count == 0) return false;
        _committed.Add(_redoStack.Pop());
        return true;
    }

    public void Clear()
    {
        foreach (var item in _committed) item.DisposeCachedResources();
        while (_redoStack.Count > 0) _redoStack.Pop().DisposeCachedResources();
        _committed.Clear();
    }
}

public static class AnnotationRenderer
{
    private static readonly Typeface UiTypeface = new("Segoe UI, Microsoft YaHei UI", FontStyle.Normal, FontWeight.Normal);
    private static readonly Pen DarkBlockBorderPen = new(new SolidColorBrush(Color.FromArgb(40, 24, 24, 29)), 1);
    private static readonly Pen LightBlockBorderPen = new(new SolidColorBrush(Color.FromArgb(45, 255, 255, 255)), 1);
    private static readonly IBrush DarkTextBrush = new SolidColorBrush(Color.Parse("#18181D"));

    public sealed record CachedInPlaceBlockRender(
        Rect PhysicalBounds,
        IBrush BackgroundBrush,
        Pen BorderPen,
        FormattedText TextLayout);

    public static List<CachedInPlaceBlockRender> PrepareInPlaceBlockCache(
        IReadOnlyList<TranslatedTextBlock> blocks,
        CapturedDesktopFrame frame,
        PhysicalRect selection)
    {
        var list = new List<CachedInPlaceBlockRender>(blocks.Count);
        foreach (var blk in blocks)
        {
            const double pad = 3.0;
            var bx = selection.X + blk.Bounds.X - pad;
            var by = selection.Y + blk.Bounds.Y - pad;
            var bw = Math.Max(20, blk.Bounds.Width + pad * 2);
            var bh = Math.Max(16, blk.Bounds.Height + pad * 2);

            var bg = SamplePerimeterBackgroundColor(frame, (int)bx, (int)by, (int)bw, (int)bh);
            var luminance = 0.299 * bg.R + 0.587 * bg.G + 0.114 * bg.B;
            var isLight = luminance > 140;

            var bgBrush = new SolidColorBrush(Color.FromArgb(242, bg.R, bg.G, bg.B));
            var borderPen = isLight ? DarkBlockBorderPen : LightBlockBorderPen;
            var textBrush = isLight ? DarkTextBrush : Brushes.White;

            var availW = Math.Max(12, bw - 6);
            var availH = Math.Max(12, bh - 4);
            var fontSize = FitFontSize(blk.TranslatedText, availW, availH, Math.Clamp(bh * 0.65, 11, 28));

            var ft = new FormattedText(
                blk.TranslatedText,
                CultureInfo.CurrentUICulture,
                FlowDirection.LeftToRight,
                UiTypeface,
                fontSize,
                textBrush)
            {
                MaxTextWidth = availW,
                MaxTextHeight = availH + 20
            };

            list.Add(new CachedInPlaceBlockRender(new Rect(bx, by, bw, bh), bgBrush, borderPen, ft));
        }

        return list;
    }

    public static void DrawCachedInPlaceBlocks(
        DrawingContext ctx,
        IReadOnlyList<CachedInPlaceBlockRender> cachedBlocks,
        double offsetX,
        double offsetY)
    {
        foreach (var item in cachedBlocks)
        {
            var drawRect = new Rect(
                item.PhysicalBounds.X - offsetX,
                item.PhysicalBounds.Y - offsetY,
                item.PhysicalBounds.Width,
                item.PhysicalBounds.Height);
            ctx.DrawRectangle(item.BackgroundBrush, item.BorderPen, new RoundedRect(drawRect, 4));

            var tx = drawRect.X + 3;
            var ty = drawRect.Y + Math.Max(1, (drawRect.Height - item.TextLayout.Height) * 0.5);
            using (ctx.PushClip(drawRect))
            {
                ctx.DrawText(item.TextLayout, new Point(tx, ty));
            }
        }
    }

    public static void DrawAnnotation(
        DrawingContext ctx,
        AnnotationItem item,
        CapturedDesktopFrame frame,
        double offsetX,
        double offsetY)
    {
        var brush = new SolidColorBrush(item.Color);
        var pen = new Pen(brush, item.StrokeWidth, lineCap: PenLineCap.Round, lineJoin: PenLineJoin.Round);

        var start = new Point(item.Start.X - offsetX, item.Start.Y - offsetY);
        var end = new Point(item.End.X - offsetX, item.End.Y - offsetY);

        switch (item.Tool)
        {
            case AnnotationTool.Rectangle:
            {
                var rect = NormalizeRect(start, end);
                if (rect.Width > 0.5 && rect.Height > 0.5)
                {
                    ctx.DrawRectangle(null, pen, rect);
                }
                break;
            }
            case AnnotationTool.Ellipse:
            {
                var rect = NormalizeRect(start, end);
                if (rect.Width > 0.5 && rect.Height > 0.5)
                {
                    ctx.DrawEllipse(null, pen, rect.Center, rect.Width / 2.0, rect.Height / 2.0);
                }
                break;
            }
            case AnnotationTool.Arrow:
            {
                DrawArrow(ctx, brush, pen, start, end, item.StrokeWidth);
                break;
            }
            case AnnotationTool.Pen:
            {
                if (item.Points.Count < 2) break;
                var geom = new StreamGeometry();
                using (var gctx = geom.Open())
                {
                    gctx.BeginFigure(new Point(item.Points[0].X - offsetX, item.Points[0].Y - offsetY), false);
                    for (var i = 1; i < item.Points.Count; i++)
                    {
                        gctx.LineTo(new Point(item.Points[i].X - offsetX, item.Points[i].Y - offsetY));
                    }
                    gctx.EndFigure(false);
                }
                ctx.DrawGeometry(null, pen, geom);
                break;
            }
            case AnnotationTool.Text:
            {
                if (string.IsNullOrWhiteSpace(item.Text)) break;
                var ft = new FormattedText(
                    item.Text,
                    CultureInfo.CurrentUICulture,
                    FlowDirection.LeftToRight,
                    UiTypeface,
                    item.FontSize,
                    brush);
                ctx.DrawText(ft, start);
                break;
            }
            case AnnotationTool.Mosaic:
            {
                DrawMosaic(ctx, item, frame, offsetX, offsetY);
                break;
            }
        }
    }

    public static void DrawInPlaceTranslationBlocks(
        DrawingContext ctx,
        IReadOnlyList<TranslatedTextBlock> blocks,
        CapturedDesktopFrame frame,
        PhysicalRect selection,
        double offsetX,
        double offsetY)
    {
        var cached = PrepareInPlaceBlockCache(blocks, frame, selection);
        DrawCachedInPlaceBlocks(ctx, cached, offsetX, offsetY);
    }

    public static RenderTargetBitmap RenderCompositeSelection(
        CapturedDesktopFrame frame,
        PhysicalRect selection,
        IReadOnlyList<AnnotationItem> annotations,
        IReadOnlyList<TranslatedTextBlock>? inPlaceBlocks,
        bool includeInPlaceBlocks)
    {
        var croppedBgra = frame.CropBgra(selection);
        var rtb = new RenderTargetBitmap(new PixelSize(selection.Width, selection.Height), new Vector(96, 96));
        try
        {
            using var baseBmp = CreateBitmapFromBgra(croppedBgra, selection.Width, selection.Height);
            using var ctx = rtb.CreateDrawingContext();

            ctx.DrawImage(baseBmp, new Rect(0, 0, selection.Width, selection.Height));

            foreach (var item in annotations)
            {
                DrawAnnotation(ctx, item, frame, selection.X, selection.Y);
            }

            if (includeInPlaceBlocks && inPlaceBlocks is { Count: > 0 })
            {
                DrawInPlaceTranslationBlocks(ctx, inPlaceBlocks, frame, selection, selection.X, selection.Y);
            }

            return rtb;
        }
        catch
        {
            rtb.Dispose();
            throw;
        }
    }

    public static WriteableBitmap CreateBitmapFromBgra(byte[] bgra, int width, int height)
    {
        var bmp = new WriteableBitmap(
            new PixelSize(width, height),
            new Vector(96, 96),
            Avalonia.Platform.PixelFormat.Bgra8888,
            Avalonia.Platform.AlphaFormat.Opaque);

        using var fb = bmp.Lock();
        var srcStride = width * 4;
        if (fb.RowBytes == srcStride)
        {
            System.Runtime.InteropServices.Marshal.Copy(bgra, 0, fb.Address, srcStride * height);
        }
        else
        {
            for (var y = 0; y < height; y++)
            {
                System.Runtime.InteropServices.Marshal.Copy(bgra, y * srcStride, fb.Address + y * fb.RowBytes, srcStride);
            }
        }

        return bmp;
    }

    private static void DrawArrow(DrawingContext ctx, IBrush brush, Pen pen, Point start, Point end, double strokeWidth)
    {
        var dx = end.X - start.X;
        var dy = end.Y - start.Y;
        var len = Math.Sqrt(dx * dx + dy * dy);
        if (len < 2) return;

        var headLen = Math.Max(12, strokeWidth * 3.4);
        var headAngle = Math.PI / 6.5;
        var angle = Math.Atan2(dy, dx);

        var shaftEnd = new Point(
            end.X - Math.Cos(angle) * (headLen * 0.65),
            end.Y - Math.Sin(angle) * (headLen * 0.65));
        ctx.DrawLine(pen, start, shaftEnd);

        var p1 = new Point(
            end.X - headLen * Math.Cos(angle - headAngle),
            end.Y - headLen * Math.Sin(angle - headAngle));
        var p2 = new Point(
            end.X - headLen * Math.Cos(angle + headAngle),
            end.Y - headLen * Math.Sin(angle + headAngle));

        var geom = new StreamGeometry();
        using (var gctx = geom.Open())
        {
            gctx.BeginFigure(end, true);
            gctx.LineTo(p1);
            gctx.LineTo(p2);
            gctx.EndFigure(true);
        }

        ctx.DrawGeometry(brush, null, geom);
    }

    private static void DrawMosaic(
        DrawingContext ctx,
        AnnotationItem item,
        CapturedDesktopFrame frame,
        double offsetX,
        double offsetY)
    {
        var rect = NormalizeRect(item.Start, item.End);
        if (rect.Width < 2 || rect.Height < 2) return;

        var block = Math.Max(8, item.MosaicBlockSize);
        var x0 = Math.Clamp((int)Math.Floor(rect.X), 0, frame.Width - 1);
        var y0 = Math.Clamp((int)Math.Floor(rect.Y), 0, frame.Height - 1);
        var x1 = Math.Clamp((int)Math.Ceiling(rect.Right), 0, frame.Width);
        var y1 = Math.Clamp((int)Math.Ceiling(rect.Bottom), 0, frame.Height);
        if (x1 <= x0 || y1 <= y0) return;

        var cols = (x1 - x0 + block - 1) / block;
        var rows = (y1 - y0 + block - 1) / block;
        if (cols <= 0 || rows <= 0) return;

        if (item.CachedMosaicBitmap is null ||
            item.CachedMosaicX0 != x0 ||
            item.CachedMosaicY0 != y0 ||
            item.CachedMosaicX1 != x1 ||
            item.CachedMosaicY1 != y1 ||
            item.CachedMosaicBlock != block)
        {
            item.CachedMosaicBitmap?.Dispose();
            var bmp = new WriteableBitmap(
                new PixelSize(cols, rows),
                new Vector(96, 96),
                PixelFormat.Bgra8888,
                AlphaFormat.Opaque);

            var rowBuf = new byte[cols * 4];
            using (var fb = bmp.Lock())
            {
                for (var ry = 0; ry < rows; ry++)
                {
                    var by = y0 + ry * block;
                    var bh = Math.Min(block, y1 - by);
                    for (var rx = 0; rx < cols; rx++)
                    {
                        var bx = x0 + rx * block;
                        var bw = Math.Min(block, x1 - bx);
                        var (r, g, b) = SampleAverageRgb(frame, bx, by, bw, bh);
                        var d = rx * 4;
                        rowBuf[d] = b;
                        rowBuf[d + 1] = g;
                        rowBuf[d + 2] = r;
                        rowBuf[d + 3] = 255;
                    }

                    Marshal.Copy(rowBuf, 0, fb.Address + ry * fb.RowBytes, rowBuf.Length);
                }
            }

            item.CachedMosaicBitmap = bmp;
            item.CachedMosaicX0 = x0;
            item.CachedMosaicY0 = y0;
            item.CachedMosaicX1 = x1;
            item.CachedMosaicY1 = y1;
            item.CachedMosaicBlock = block;
        }

        var drawRect = new Rect(x0 - offsetX, y0 - offsetY, x1 - x0, y1 - y0);
        using (ctx.PushRenderOptions(new RenderOptions { BitmapInterpolationMode = BitmapInterpolationMode.None }))
        {
            ctx.DrawImage(item.CachedMosaicBitmap, drawRect);
        }
    }

    private static (byte R, byte G, byte B) SampleAverageRgb(CapturedDesktopFrame frame, int x, int y, int w, int h)
    {
        long sr = 0, sg = 0, sb = 0, count = 0;
        var step = Math.Max(1, Math.Min(w, h) / 4);
        for (var py = y; py < y + h; py += step)
        {
            for (var px = x; px < x + w; px += step)
            {
                var (r, g, b) = frame.SampleRgb(px, py);
                sr += r; sg += g; sb += b; count++;
            }
        }

        if (count == 0) return (240, 240, 240);
        return ((byte)(sr / count), (byte)(sg / count), (byte)(sb / count));
    }

    private static Color SamplePerimeterBackgroundColor(CapturedDesktopFrame frame, int x, int y, int w, int h)
    {
        var samples = new List<(byte R, byte G, byte B)>(24);
        var x0 = Math.Clamp(x - 1, 0, frame.Width - 1);
        var y0 = Math.Clamp(y - 1, 0, frame.Height - 1);
        var x1 = Math.Clamp(x + w + 1, 0, frame.Width - 1);
        var y1 = Math.Clamp(y + h + 1, 0, frame.Height - 1);

        var stepX = Math.Max(1, (x1 - x0) / 6);
        for (var px = x0; px <= x1; px += stepX)
        {
            samples.Add(frame.SampleRgb(px, y0));
            samples.Add(frame.SampleRgb(px, y1));
        }

        var stepY = Math.Max(1, (y1 - y0) / 4);
        for (var py = y0; py <= y1; py += stepY)
        {
            samples.Add(frame.SampleRgb(x0, py));
            samples.Add(frame.SampleRgb(x1, py));
        }

        if (samples.Count == 0) return Colors.White;
        // Median-like average works cleanly on solid UI cards & photos.
        var r = (byte)samples.Average(s => s.R);
        var g = (byte)samples.Average(s => s.G);
        var b = (byte)samples.Average(s => s.B);
        return Color.FromRgb(r, g, b);
    }

    private static double FitFontSize(string text, double maxW, double maxH, double startSize)
    {
        for (var size = startSize; size >= 10; size -= 1.5)
        {
            var ft = new FormattedText(
                text,
                CultureInfo.CurrentUICulture,
                FlowDirection.LeftToRight,
                UiTypeface,
                size,
                Brushes.Black)
            {
                MaxTextWidth = maxW
            };

            if (ft.Height <= maxH + 2)
            {
                return size;
            }
        }

        return 10;
    }

    public static Rect NormalizeRect(Point a, Point b) =>
        new(Math.Min(a.X, b.X), Math.Min(a.Y, b.Y), Math.Abs(b.X - a.X), Math.Abs(b.Y - a.Y));
}
