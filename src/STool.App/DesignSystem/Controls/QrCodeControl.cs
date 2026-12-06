using System.Collections;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using QRCoder;

namespace STool.App.DesignSystem.Controls;

/// <summary>
/// Crisp vector-snapped QR code renderer powered by QRCoder module matrix (zero bitmap blur at any DPI).
/// </summary>
public sealed class QrCodeControl : Control
{
    public static readonly StyledProperty<string?> PayloadProperty =
        AvaloniaProperty.Register<QrCodeControl, string?>(nameof(Payload));

    public static readonly StyledProperty<IBrush> ForegroundProperty =
        AvaloniaProperty.Register<QrCodeControl, IBrush>(nameof(Foreground), new SolidColorBrush(Color.Parse("#18181D")));

    private List<BitArray>? _matrix;

    static QrCodeControl()
    {
        AffectsRender<QrCodeControl>(PayloadProperty, ForegroundProperty);
    }

    public QrCodeControl()
    {
        RenderOptions.SetEdgeMode(this, EdgeMode.Aliased);
    }

    public string? Payload
    {
        get => GetValue(PayloadProperty);
        set => SetValue(PayloadProperty, value);
    }

    public IBrush Foreground
    {
        get => GetValue(ForegroundProperty);
        set => SetValue(ForegroundProperty, value);
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == PayloadProperty)
        {
            RebuildMatrix();
        }
    }

    private void RebuildMatrix()
    {
        if (string.IsNullOrWhiteSpace(Payload))
        {
            _matrix = null;
            return;
        }

        using var gen = new QRCodeGenerator();
        using var data = gen.CreateQrCode(Payload, QRCodeGenerator.ECCLevel.M);
        _matrix = data.ModuleMatrix.Select(row => new BitArray(row)).ToList();
    }

    public override void Render(DrawingContext context)
    {
        base.Render(context);
        if (_matrix is null || _matrix.Count == 0) return;

        // Trim standard 4-module quiet zone since the QR sits inside generous white card whitespace,
        // letting integer pixel-snapped modules fill ~110-116dp crisply at 150% DPI.
        var total = _matrix.Count;
        var trim = total > 12 ? 4 : 0;
        var count = total - trim * 2;
        if (count <= 0) return;

        var size = Math.Min(Bounds.Width, Bounds.Height);
        if (size <= 0) return;

        // Snap module boundaries to exact physical device pixels so 125%/150% DPI renders zero gray anti-aliased fringe.
        var scale = TopLevel.GetTopLevel(this)?.RenderScaling ?? 1.0;
        var physSize = Math.Floor(size * scale);
        var physCell = Math.Max(1.0, Math.Floor(physSize / count));
        var snappedSize = (physCell * count) / scale;
        var offsetX = Math.Floor(((Bounds.Width - snappedSize) * 0.5) * scale) / scale;
        var offsetY = Math.Floor(((Bounds.Height - snappedSize) * 0.5) * scale) / scale;
        var cellDip = physCell / scale;

        for (var r = 0; r < count; r++)
        {
            var row = _matrix[r + trim];
            var y0 = offsetY + r * cellDip;
            for (var c = 0; c < count; c++)
            {
                if (row[c + trim])
                {
                    var x0 = offsetX + c * cellDip;
                    context.DrawRectangle(Foreground, null, new Rect(x0, y0, cellDip, cellDip));
                }
            }
        }
    }
}
