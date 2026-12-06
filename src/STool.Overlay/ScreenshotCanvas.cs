using System.Globalization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using STool.Core.Ocr;
using STool.Platform.Windows.Capture;

namespace STool.Overlay;

/// <summary>
/// High-performance single-pass GPU canvas for the frozen desktop screenshot,
/// dimmed scrim, window snap highlight, selection handles, annotations, in-place translation,
/// and 11x11 pixel magnifier loupe.
/// </summary>
public sealed class ScreenshotCanvas : Control
{
    private static readonly IBrush ScrimBrush = new SolidColorBrush(Color.FromArgb(118, 12, 12, 16));
    private static readonly IBrush AccentBrush = new SolidColorBrush(Color.Parse("#0066CC"));
    private static readonly Pen AccentPen = new(AccentBrush, 1.5);
    private static readonly Pen SnapPen = new(new SolidColorBrush(Color.FromArgb(220, 0, 102, 204)), 2.0);
    private static readonly IBrush BadgeBg = new SolidColorBrush(Color.FromArgb(220, 24, 24, 29));
    private static readonly Typeface UiTypeface = new("Segoe UI, Microsoft YaHei UI", FontStyle.Normal, FontWeight.Normal);

    public CapturedDesktopFrame? DesktopFrame { get; set; }
    public WriteableBitmap? DesktopBitmap { get; set; }
    public double PixelScale { get; set; } = 1.0;

    public PhysicalRect? HoverSnapRect { get; set; }
    public PhysicalRect? Selection { get; set; }
    public IReadOnlyList<AnnotationItem>? CommittedAnnotations { get; set; }
    public AnnotationItem? ActiveAnnotation { get; set; }
    public IReadOnlyList<TranslatedTextBlock>? InPlaceBlocks { get; set; }
    public bool ShowInPlaceBlocks { get; set; }
    public bool IsPeekingOriginal { get; set; }

    public Point? PointerPhysical { get; set; }
    public bool ShowMagnifier { get; set; }

    private bool _firstFrameNotified;
    public event Action? FirstFrameRendered;

    public override void Render(DrawingContext context)
    {
        base.Render(context);
        var ctx = context;
        if (DesktopFrame is null || DesktopBitmap is null) return;

        var scale = Math.Max(0.25, PixelScale);
        var invScale = 1.0 / scale;
        var logicalW = DesktopFrame.Width * invScale;
        var logicalH = DesktopFrame.Height * invScale;

        // 1. Frozen desktop background
        ctx.DrawImage(DesktopBitmap, new Rect(0, 0, logicalW, logicalH));

        // 2. Scrim + cutout
        var activeRect = Selection ?? HoverSnapRect;
        if (activeRect is null)
        {
            ctx.DrawRectangle(ScrimBrush, null, new Rect(0, 0, logicalW, logicalH));
        }
        else
        {
            var sel = ToLogical(activeRect, invScale);
            // 4 scrim bands around the cutout (zero path allocation)
            ctx.DrawRectangle(ScrimBrush, null, new Rect(0, 0, logicalW, Math.Max(0, sel.Y)));
            ctx.DrawRectangle(ScrimBrush, null, new Rect(0, sel.Bottom, logicalW, Math.Max(0, logicalH - sel.Bottom)));
            ctx.DrawRectangle(ScrimBrush, null, new Rect(0, sel.Y, Math.Max(0, sel.X), sel.Height));
            ctx.DrawRectangle(ScrimBrush, null, new Rect(sel.Right, sel.Y, Math.Max(0, logicalW - sel.Right), sel.Height));
        }

        // 3. Window snap preview (before selection committed)
        if (Selection is null && HoverSnapRect is not null)
        {
            var snap = ToLogical(HoverSnapRect, invScale);
            ctx.DrawRectangle(null, SnapPen, snap);
            DrawSizeBadge(ctx, HoverSnapRect, snap, logicalH);
        }

        // 4. Active selection + annotations + in-place translation + 8 handles
        if (Selection is not null)
        {
            var sel = ToLogical(Selection, invScale);

            using (ctx.PushClip(sel))
            using (ctx.PushTransform(Matrix.CreateScale(invScale, invScale)))
            {
                if (CommittedAnnotations is not null)
                {
                    foreach (var item in CommittedAnnotations)
                    {
                        AnnotationRenderer.DrawAnnotation(ctx, item, DesktopFrame, 0, 0);
                    }
                }

                if (ActiveAnnotation is not null)
                {
                    AnnotationRenderer.DrawAnnotation(ctx, ActiveAnnotation, DesktopFrame, 0, 0);
                }

                if (ShowInPlaceBlocks && !IsPeekingOriginal && InPlaceBlocks is { Count: > 0 })
                {
                    AnnotationRenderer.DrawInPlaceTranslationBlocks(ctx, InPlaceBlocks, DesktopFrame, Selection, 0, 0);
                }
            }

            ctx.DrawRectangle(null, AccentPen, sel);
            DrawResizeHandles(ctx, sel);
            DrawSizeBadge(ctx, Selection, sel, logicalH);
        }

        // 5. Magnifier + Color Picker (before selection or while dragging selection)
        if (ShowMagnifier && PointerPhysical is { } pt)
        {
            DrawMagnifier(ctx, DesktopFrame, pt, invScale, logicalW, logicalH);
        }

        if (!_firstFrameNotified)
        {
            _firstFrameNotified = true;
            FirstFrameRendered?.Invoke();
        }
    }

    private static Rect ToLogical(PhysicalRect r, double invScale) =>
        new(r.X * invScale, r.Y * invScale, r.Width * invScale, r.Height * invScale);

    private static void DrawResizeHandles(DrawingContext ctx, Rect sel)
    {
        const double hs = 7.0;
        const double half = hs / 2.0;
        var handlePen = new Pen(AccentBrush, 1.4);

        Point[] pts =
        [
            new(sel.Left, sel.Top),
            new(sel.Center.X, sel.Top),
            new(sel.Right, sel.Top),
            new(sel.Right, sel.Center.Y),
            new(sel.Right, sel.Bottom),
            new(sel.Center.X, sel.Bottom),
            new(sel.Left, sel.Bottom),
            new(sel.Left, sel.Center.Y)
        ];

        foreach (var p in pts)
        {
            ctx.DrawRectangle(Brushes.White, handlePen, new RoundedRect(new Rect(p.X - half, p.Y - half, hs, hs), 2));
        }
    }

    private static void DrawSizeBadge(DrawingContext ctx, PhysicalRect phys, Rect sel, double logicalH)
    {
        var label = $"{phys.Width} × {phys.Height}";
        var ft = new FormattedText(label, CultureInfo.InvariantCulture, FlowDirection.LeftToRight, UiTypeface, 11.5, Brushes.White);
        var w = ft.Width + 14;
        var h = 22.0;

        var bx = sel.X;
        var by = sel.Y >= h + 12 ? sel.Y - h - 10 : Math.Min(logicalH - h - 6, sel.Y + 6);

        ctx.DrawRectangle(BadgeBg, null, new RoundedRect(new Rect(bx, by, w, h), 6));
        ctx.DrawText(ft, new Point(bx + 7, by + (h - ft.Height) / 2.0));
    }

    private static void DrawMagnifier(
        DrawingContext ctx,
        CapturedDesktopFrame frame,
        Point pointerPhys,
        double invScale,
        double logicalW,
        double logicalH)
    {
        const int grid = 11;
        const int half = grid / 2;
        const double cell = 10.0;
        const double boxW = grid * cell;
        const double infoH = 42.0;
        const double totalH = boxW + infoH;

        var px = Math.Clamp((int)Math.Round(pointerPhys.X), 0, frame.Width - 1);
        var py = Math.Clamp((int)Math.Round(pointerPhys.Y), 0, frame.Height - 1);
        var lx = pointerPhys.X * invScale;
        var ly = pointerPhys.Y * invScale;

        var ox = lx + 18 + boxW > logicalW ? lx - boxW - 18 : lx + 18;
        var oy = ly + 18 + totalH > logicalH ? ly - totalH - 18 : ly + 18;
        ox = Math.Clamp(ox, 8, Math.Max(8, logicalW - boxW - 8));
        oy = Math.Clamp(oy, 8, Math.Max(8, logicalH - totalH - 8));

        var outer = new Rect(ox, oy, boxW, totalH);
        ctx.DrawRectangle(new SolidColorBrush(Color.FromArgb(238, 24, 24, 29)), new Pen(Brushes.White, 1), new RoundedRect(outer, 10));

        using (ctx.PushClip(new RoundedRect(new Rect(ox, oy, boxW, boxW), 9, 9, 0, 0)))
        {
            for (var dy = -half; dy <= half; dy++)
            {
                for (var dx = -half; dx <= half; dx++)
                {
                    var (r, g, b) = frame.SampleRgb(px + dx, py + dy);
                    var rx = ox + (dx + half) * cell;
                    var ry = oy + (dy + half) * cell;
                    ctx.DrawRectangle(new SolidColorBrush(Color.FromRgb(r, g, b)), null, new Rect(rx, ry, cell, cell));
                }
            }

            // Center pixel reticle
            var cx = ox + half * cell;
            var cy = oy + half * cell;
            ctx.DrawRectangle(null, new Pen(AccentBrush, 1.6), new Rect(cx, cy, cell, cell));
        }

        var (cr, cg, cb) = frame.SampleRgb(px, py);
        var hex = $"#{cr:X2}{cg:X2}{cb:X2}";
        var line1 = new FormattedText($"{hex}  ({px}, {py})", CultureInfo.InvariantCulture, FlowDirection.LeftToRight, UiTypeface, 11, Brushes.White);
        var line2 = new FormattedText("按 C 复制色值", CultureInfo.CurrentUICulture, FlowDirection.LeftToRight, UiTypeface, 10.5, new SolidColorBrush(Color.FromArgb(190, 255, 255, 255)));

        ctx.DrawText(line1, new Point(ox + 8, oy + boxW + 6));
        ctx.DrawText(line2, new Point(ox + 8, oy + boxW + 22));
    }
}
