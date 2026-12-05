using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Documents;
using Avalonia.Media;

namespace STool.App.DesignSystem.Controls;

/// <summary>
/// Renders a crisp 24x24 Lucide optical-grid vector stroke icon with exact stroke width,
/// optional fill (for starred / pinned states), and optional rotation.
/// Shares TextElement.ForegroundProperty so Button hover/pressed foreground transitions propagate natively.
/// </summary>
public sealed class LucideIcon : Control
{
    public static readonly StyledProperty<Geometry?> DataProperty =
        AvaloniaProperty.Register<LucideIcon, Geometry?>(nameof(Data));

    public static readonly StyledProperty<Geometry?> SecondaryDataProperty =
        AvaloniaProperty.Register<LucideIcon, Geometry?>(nameof(SecondaryData));

    public static readonly StyledProperty<IBrush?> ForegroundProperty =
        TextElement.ForegroundProperty.AddOwner<LucideIcon>();

    public static readonly StyledProperty<double> IconSizeProperty =
        AvaloniaProperty.Register<LucideIcon, double>(nameof(IconSize), 15.0);

    public static readonly StyledProperty<double> StrokeWidthProperty =
        AvaloniaProperty.Register<LucideIcon, double>(nameof(StrokeWidth), 1.65);

    public static readonly StyledProperty<bool> IsFilledProperty =
        AvaloniaProperty.Register<LucideIcon, bool>(nameof(IsFilled), false);

    public static readonly StyledProperty<double> RotationAngleProperty =
        AvaloniaProperty.Register<LucideIcon, double>(nameof(RotationAngle), 0.0);

    static LucideIcon()
    {
        AffectsRender<LucideIcon>(
            DataProperty,
            SecondaryDataProperty,
            ForegroundProperty,
            IconSizeProperty,
            StrokeWidthProperty,
            IsFilledProperty,
            RotationAngleProperty);
        AffectsMeasure<LucideIcon>(IconSizeProperty);
    }

    public Geometry? Data
    {
        get => GetValue(DataProperty);
        set => SetValue(DataProperty, value);
    }

    public Geometry? SecondaryData
    {
        get => GetValue(SecondaryDataProperty);
        set => SetValue(SecondaryDataProperty, value);
    }

    public IBrush? Foreground
    {
        get => GetValue(ForegroundProperty);
        set => SetValue(ForegroundProperty, value);
    }

    public double IconSize
    {
        get => GetValue(IconSizeProperty);
        set => SetValue(IconSizeProperty, value);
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

    protected override Size MeasureOverride(Size availableSize) => new(IconSize, IconSize);

    public override void Render(DrawingContext context)
    {
        base.Render(context);
        var brush = Foreground;
        if (brush is null || (Data is null && SecondaryData is null))
        {
            return;
        }

        var size = IconSize;
        var scale = size / 24.0;
        var pen = new Pen(brush, StrokeWidth, lineCap: PenLineCap.Round, lineJoin: PenLineJoin.Round);
        var fill = IsFilled ? brush : null;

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
                if (SecondaryData is not null)
                {
                    context.DrawGeometry(null, pen, SecondaryData);
                }

                if (Data is not null)
                {
                    context.DrawGeometry(fill, pen, Data);
                }
            }
            finally
            {
                rotState?.Dispose();
            }
        }
    }
}
