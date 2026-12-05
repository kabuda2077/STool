using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;

namespace STool.Overlay;

/// <summary>
/// Lightweight 24x24 Lucide vector stroke renderer for STool.Overlay floating toolbars (16px / 1.75 stroke).
/// </summary>
public sealed class OverlayIcon : Control
{
    public static readonly StyledProperty<string?> PathDataProperty =
        AvaloniaProperty.Register<OverlayIcon, string?>(nameof(PathData));

    public static readonly StyledProperty<IBrush?> StrokeBrushProperty =
        AvaloniaProperty.Register<OverlayIcon, IBrush?>(nameof(StrokeBrush), new SolidColorBrush(Color.Parse("#18181D")));

    public static readonly StyledProperty<double> SizeProperty =
        AvaloniaProperty.Register<OverlayIcon, double>(nameof(Size), 16.0);

    public static readonly StyledProperty<double> StrokeWidthProperty =
        AvaloniaProperty.Register<OverlayIcon, double>(nameof(StrokeWidth), 1.75);

    private Geometry? _parsed;

    static OverlayIcon()
    {
        AffectsRender<OverlayIcon>(PathDataProperty, StrokeBrushProperty, SizeProperty, StrokeWidthProperty);
        AffectsMeasure<OverlayIcon>(SizeProperty);
    }

    public string? PathData
    {
        get => GetValue(PathDataProperty);
        set => SetValue(PathDataProperty, value);
    }

    public IBrush? StrokeBrush
    {
        get => GetValue(StrokeBrushProperty);
        set => SetValue(StrokeBrushProperty, value);
    }

    public double Size
    {
        get => GetValue(SizeProperty);
        set => SetValue(SizeProperty, value);
    }

    public double StrokeWidth
    {
        get => GetValue(StrokeWidthProperty);
        set => SetValue(StrokeWidthProperty, value);
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == PathDataProperty)
        {
            _parsed = string.IsNullOrWhiteSpace(PathData) ? null : Geometry.Parse(PathData);
        }
    }

    protected override Size MeasureOverride(Size availableSize) => new(Size, Size);

    public override void Render(DrawingContext context)
    {
        base.Render(context);
        if (_parsed is null || StrokeBrush is null) return;

        var scale = Size / 24.0;
        var pen = new Pen(StrokeBrush, StrokeWidth, lineCap: PenLineCap.Round, lineJoin: PenLineJoin.Round);
        using (context.PushTransform(Matrix.CreateScale(scale, scale)))
        {
            context.DrawGeometry(null, pen, _parsed);
        }
    }
}
