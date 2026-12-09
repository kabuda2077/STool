using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using STool.Core.Ocr;
using STool.Platform.Windows.Capture;

namespace STool.Overlay;

/// <summary>
/// High-performance single-pass canvas for the frozen desktop screenshot,
/// dimmed scrim, window snap highlight, selection handles, annotations, in-place translation,
/// and 11x11 pixel magnifier loupe.
/// </summary>
[SuppressMessage("Design", "CA1001", Justification = "Magnifier bitmap is disposed in ReleaseResources() and OnDetachedFromVisualTree().")]
public sealed class ScreenshotCanvas : Control
{
    private const int MagnifierGrid = 11;
    private static readonly IBrush ScrimBrush = new SolidColorBrush(Color.FromArgb(118, 12, 12, 16));
    private static readonly IBrush AccentBrush = new SolidColorBrush(Color.Parse("#0066CC"));
    private static readonly Pen AccentPen = new(AccentBrush, 1.5);
    private static readonly Pen HandlePen = new(AccentBrush, 1.4);
    private static readonly Pen ReticlePen = new(AccentBrush, 1.6);
    private static readonly Pen SnapPen = new(new SolidColorBrush(Color.FromArgb(220, 0, 102, 204)), 2.0);
    private static readonly IBrush BadgeBg = new SolidColorBrush(Color.FromArgb(220, 24, 24, 29));
    private static readonly IBrush MagnifierBg = new SolidColorBrush(Color.FromArgb(238, 24, 24, 29));
    private static readonly Pen WhiteBorderPen = new(Brushes.White, 1);
    private static readonly IBrush MagnifierHintBrush = new SolidColorBrush(Color.FromArgb(190, 255, 255, 255));
    private static readonly Typeface UiTypeface = new("Segoe UI, Microsoft YaHei UI", FontStyle.Normal, FontWeight.Normal);
    private static readonly FormattedText MagnifierHintText = new(
        "按 C 复制色值",
        CultureInfo.CurrentUICulture,
        FlowDirection.LeftToRight,
        UiTypeface,
        10.5,
        MagnifierHintBrush);

    private WriteableBitmap? _magnifierBitmap;
    private readonly byte[] _magnifierRowBuffer = new byte[MagnifierGrid * 4];
    private int _lastMagnifierPx = int.MinValue;
    private int _lastMagnifierPy = int.MinValue;

    private IReadOnlyList<TranslatedTextBlock>? _cachedBlocksSource;
    private PhysicalRect? _cachedBlocksSelection;
    private List<AnnotationRenderer.CachedInPlaceBlockRender>? _cachedBlocksRender;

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

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnDetachedFromVisualTree(e);
        ReleaseResources();
    }

    public void ReleaseResources()
    {
        DesktopBitmap = null;
        DesktopFrame = null;
        CommittedAnnotations = null;
        ActiveAnnotation = null;
        InPlaceBlocks = null;
        _cachedBlocksSource = null;
        _cachedBlocksSelection = null;
        _cachedBlocksRender = null;
        _magnifierBitmap?.Dispose();
        _magnifierBitmap = null;
    }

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
                    if (!ReferenceEquals(_cachedBlocksSource, InPlaceBlocks) || _cachedBlocksSelection != Selection || _cachedBlocksRender is null)
                    {
                        _cachedBlocksSource = InPlaceBlocks;
                        _cachedBlocksSelection = Selection;
                        _cachedBlocksRender = AnnotationRenderer.PrepareInPlaceBlockCache(InPlaceBlocks, DesktopFrame, Selection);
                    }

                    AnnotationRenderer.DrawCachedInPlaceBlocks(ctx, _cachedBlocksRender, 0, 0);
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

        DrawHandle(ctx, sel.Left, sel.Top, hs, half);
        DrawHandle(ctx, sel.Center.X, sel.Top, hs, half);
        DrawHandle(ctx, sel.Right, sel.Top, hs, half);
        DrawHandle(ctx, sel.Right, sel.Center.Y, hs, half);
        DrawHandle(ctx, sel.Right, sel.Bottom, hs, half);
        DrawHandle(ctx, sel.Center.X, sel.Bottom, hs, half);
        DrawHandle(ctx, sel.Left, sel.Bottom, hs, half);
        DrawHandle(ctx, sel.Left, sel.Center.Y, hs, half);
    }

    private static void DrawHandle(DrawingContext ctx, double x, double y, double hs, double half) =>
        ctx.DrawRectangle(Brushes.White, HandlePen, new RoundedRect(new Rect(x - half, y - half, hs, hs), 2));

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

    private void DrawMagnifier(
        DrawingContext ctx,
        CapturedDesktopFrame frame,
        Point pointerPhys,
        double invScale,
        double logicalW,
        double logicalH)
    {
        const int half = MagnifierGrid / 2;
        const double cell = 10.0;
        const double boxW = MagnifierGrid * cell;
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
        ctx.DrawRectangle(MagnifierBg, WhiteBorderPen, new RoundedRect(outer, 10));

        if (_magnifierBitmap is null)
        {
            _magnifierBitmap = new WriteableBitmap(
                new PixelSize(MagnifierGrid, MagnifierGrid),
                new Vector(96, 96),
                PixelFormat.Bgra8888,
                AlphaFormat.Opaque);
        }

        if (px != _lastMagnifierPx || py != _lastMagnifierPy)
        {
            _lastMagnifierPx = px;
            _lastMagnifierPy = py;
            using var fb = _magnifierBitmap.Lock();
            for (var dy = -half; dy <= half; dy++)
            {
                for (var dx = -half; dx <= half; dx++)
                {
                    var (r, g, b) = frame.SampleRgb(px + dx, py + dy);
                    var d = (dx + half) * 4;
                    _magnifierRowBuffer[d] = b;
                    _magnifierRowBuffer[d + 1] = g;
                    _magnifierRowBuffer[d + 2] = r;
                    _magnifierRowBuffer[d + 3] = 255;
                }

                Marshal.Copy(_magnifierRowBuffer, 0, fb.Address + (dy + half) * fb.RowBytes, _magnifierRowBuffer.Length);
            }
        }

        var gridRect = new Rect(ox, oy, boxW, boxW);
        using (ctx.PushClip(new RoundedRect(gridRect, 9, 9, 0, 0)))
        {
            using (ctx.PushRenderOptions(new RenderOptions { BitmapInterpolationMode = BitmapInterpolationMode.None }))
            {
                ctx.DrawImage(_magnifierBitmap, gridRect);
            }

            // Center pixel reticle
            var cx = ox + half * cell;
            var cy = oy + half * cell;
            ctx.DrawRectangle(null, ReticlePen, new Rect(cx, cy, cell, cell));
        }

        var (cr, cg, cb) = frame.SampleRgb(px, py);
        var hex = $"#{cr:X2}{cg:X2}{cb:X2}";
        var line1 = new FormattedText($"{hex}  ({px}, {py})", CultureInfo.InvariantCulture, FlowDirection.LeftToRight, UiTypeface, 11, Brushes.White);

        ctx.DrawText(line1, new Point(ox + 8, oy + boxW + 6));
        ctx.DrawText(MagnifierHintText, new Point(ox + 8, oy + boxW + 22));
    }
}
