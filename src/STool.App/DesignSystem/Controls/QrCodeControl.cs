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

        // Trim standard 4-module quiet zone to 1 module so the QR fills its 116x116 optical frame cleanly.
        var total = _matrix.Count;
        var trim = total > 12 ? 3 : 0;
        var count = total - trim * 2;
        if (count <= 0) return;

        var size = Math.Min(Bounds.Width, Bounds.Height);
        if (size <= 0) return;

        var cell = size / count;
        var offsetX = (Bounds.Width - size) * 0.5;
        var offsetY = (Bounds.Height - size) * 0.5;

        for (var r = 0; r < count; r++)
        {
            var row = _matrix[r + trim];
            for (var c = 0; c < count; c++)
            {
                if (row[c + trim])
                {
                    var x = offsetX + c * cell;
                    var y = offsetY + r * cell;
                    // +0.25 overlap prevents hair-thin subpixel seams on fractional DPI (125%/150%).
                    context.DrawRectangle(Foreground, null, new Rect(x, y, cell + 0.25, cell + 0.25));
                }
            }
        }
    }
}
