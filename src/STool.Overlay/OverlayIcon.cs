using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;

namespace STool.Overlay;

/// <summary>
/// Lightweight 24x24 Lucide vector stroke renderer for STool.Overlay floating toolbars (16px / 1.75 stroke),
/// with optional secondary stroke, solid fill, and rotation (used for pinned state).
/// </summary>
public sealed class OverlayIcon : Control
{
    public static readonly StyledProperty<string?> PathDataProperty =
        AvaloniaProperty.Register<OverlayIcon, string?>(nameof(PathData));

    public static readonly StyledProperty<string?> SecondaryPathDataProperty =
        AvaloniaProperty.Register<OverlayIcon, string?>(nameof(SecondaryPathData));

    public static readonly StyledProperty<IBrush?> StrokeBrushProperty =
        AvaloniaProperty.Register<OverlayIcon, IBrush?>(nameof(StrokeBrush), new SolidColorBrush(Color.Parse("#18181D")));

    public static readonly StyledProperty<double> SizeProperty =
        AvaloniaProperty.Register<OverlayIcon, double>(nameof(Size), 16.0);

    public static readonly StyledProperty<double> StrokeWidthProperty =
        AvaloniaProperty.Register<OverlayIcon, double>(nameof(StrokeWidth), 1.75);

    public static readonly StyledProperty<bool> IsFilledProperty =
        AvaloniaProperty.Register<OverlayIcon, bool>(nameof(IsFilled), false);

    public static readonly StyledProperty<double> RotationAngleProperty =
        AvaloniaProperty.Register<OverlayIcon, double>(nameof(RotationAngle), 0.0);

    private Geometry? _parsed;
    private Geometry? _parsedSecondary;
    private Pen? _cachedPen;
    private IBrush? _cachedPenBrush;
    private double _cachedPenWidth;

    static OverlayIcon()
    {
        AffectsRender<OverlayIcon>(
            PathDataProperty,
            SecondaryPathDataProperty,
            StrokeBrushProperty,
            SizeProperty,
            StrokeWidthProperty,
            IsFilledProperty,
            RotationAngleProperty);
        AffectsMeasure<OverlayIcon>(SizeProperty);
    }

    public string? PathData
    {
        get => GetValue(PathDataProperty);
        set => SetValue(PathDataProperty, value);
    }

    public string? SecondaryPathData
    {
        get => GetValue(SecondaryPathDataProperty);
        set => SetValue(SecondaryPathDataProperty, value);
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

    public bool IsFilled
    {
        get => GetValue(IsFilledProperty);
        set => SetValue(IsFilledProperty, value);
    }

    public double RotationAngle
    {
        get => GetValue(RotationAngleProperty);
        set => SetValue(RotationAngleProperty, value);
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == PathDataProperty)
        {
            _parsed = string.IsNullOrWhiteSpace(PathData) ? null : Geometry.Parse(PathData);
        }
        else if (change.Property == SecondaryPathDataProperty)
        {
            _parsedSecondary = string.IsNullOrWhiteSpace(SecondaryPathData) ? null : Geometry.Parse(SecondaryPathData);
        }
    }

    protected override Size MeasureOverride(Size availableSize) => new(Size, Size);

    public override void Render(DrawingContext context)
    {
        base.Render(context);
        if ((_parsed is null && _parsedSecondary is null) || StrokeBrush is null) return;

        var scale = Size / 24.0;
        if (_cachedPen is null || !ReferenceEquals(_cachedPenBrush, StrokeBrush) || Math.Abs(_cachedPenWidth - StrokeWidth) > 0.001)
        {
            _cachedPenBrush = StrokeBrush;
            _cachedPenWidth = StrokeWidth;
            _cachedPen = new Pen(StrokeBrush, StrokeWidth, lineCap: PenLineCap.Round, lineJoin: PenLineJoin.Round);
        }

        var pen = _cachedPen;
        var fill = IsFilled ? StrokeBrush : null;

        using (context.PushTransform(Matrix.CreateScale(scale, scale)))
        {
            DrawingContext.PushedState? rotState = null;
            if (Math.Abs(RotationAngle) > 0.01)
            {
                var rad = RotationAngle * Math.PI / 180.0;
                rotState = context.PushTransform(
                    Matrix.CreateTranslation(-12, -12) *
                    Matrix.CreateRotation(rad) *
                    Matrix.CreateTranslation(12, 12));
            }

            try
            {
                if (_parsedSecondary is not null)
                {
                    context.DrawGeometry(null, pen, _parsedSecondary);
                }

                if (_parsed is not null)
                {
                    context.DrawGeometry(fill, pen, _parsed);
                }
            }
            finally
            {
                rotState?.Dispose();
            }
        }
    }
}
