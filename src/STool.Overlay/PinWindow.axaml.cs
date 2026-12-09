using System.Diagnostics.CodeAnalysis;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media.Imaging;
using STool.Platform.Windows;

namespace STool.Overlay;

/// <summary>
/// Borderless shadow floating pinned screenshot (DESIGN.md §5.5):
/// Drag to move, Ctrl + Scroll to zoom (0.3x - 4.0x), hover top-right Pin/Close, double-click or Esc to close.
/// </summary>
[SuppressMessage("Design", "CA1001", Justification = "Bitmap is disposed when the pin window closes.")]
public partial class PinWindow : Window
{
    private readonly Bitmap? _bitmap;
    private readonly double _baseLogicalWidth;
    private readonly double _baseLogicalHeight;
    private double _zoom = 1.0;

    public PinWindow()
    {
        InitializeComponent();
    }

    public PinWindow(Bitmap bitmap, PixelPoint initialPosition, double pixelScale) : this()
    {
        _bitmap = bitmap;
        var inv = 1.0 / Math.Max(0.25, pixelScale);
        _baseLogicalWidth = Math.Max(24, bitmap.PixelSize.Width * inv);
        _baseLogicalHeight = Math.Max(24, bitmap.PixelSize.Height * inv);

        PinImage.Source = _bitmap;
        ApplyZoom();

        Position = new PixelPoint(
            initialPosition.X - (int)Math.Round(18 * pixelScale),
            initialPosition.Y - (int)Math.Round(12 * pixelScale));

        RootHost.PointerEntered += (_, _) => SetHoverBarVisible(true);
        RootHost.PointerExited += (_, _) => SetHoverBarVisible(false);
        RootHost.PointerPressed += OnHostPointerPressed;
        RootHost.DoubleTapped += OnHostDoubleTapped;
        PointerWheelChanged += OnWheelChanged;
        KeyDown += (_, e) =>
        {
            if (e.Key == Key.Escape)
            {
                e.Handled = true;
                Close();
            }
        };
        Opened += (_, _) =>
        {
            if (TryGetPlatformHandle()?.Handle is { } hwnd and not 0)
            {
                WindowsDwmHelper.DisableNativeFrame(hwnd);
            }
        };
        Closed += (_, _) =>
        {
            PinImage.Source = null;
            _bitmap?.Dispose();
        };
    }

    private void SetHoverBarVisible(bool visible)
    {
        HoverBar.Opacity = visible ? 1 : 0;
        HoverBar.IsHitTestVisible = visible;
    }

    private void OnHostDoubleTapped(object? sender, TappedEventArgs e)
    {
        // Ignore double-taps originating from top-right control buttons.
        if (IsInsideHoverBar(e.Source as Visual)) return;
        Close();
    }

    private void OnHostPointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (IsInsideHoverBar(e.Source as Visual)) return;
        if (e.GetCurrentPoint(this).Properties.IsLeftButtonPressed)
        {
            BeginMoveDrag(e);
            if (!RootHost.IsPointerOver)
            {
                SetHoverBarVisible(false);
            }
        }
    }

    private bool IsInsideHoverBar(Visual? source)
    {
        var cur = source;
        while (cur is not null)
        {
            if (ReferenceEquals(cur, HoverBar)) return true;
            cur = Avalonia.VisualTree.VisualExtensions.GetVisualParent(cur);
        }

        return false;
    }

    private void OnWheelChanged(object? sender, PointerWheelEventArgs e)
    {
        if (!e.KeyModifiers.HasFlag(KeyModifiers.Control)) return;
        e.Handled = true;

        var factor = e.Delta.Y > 0 ? 1.12 : 1.0 / 1.12;
        var maxLogical = 2400.0;
        var maxZoomBySize = Math.Max(1.0, Math.Min(maxLogical / _baseLogicalWidth, maxLogical / _baseLogicalHeight));
        var maxZoom = Math.Min(4.0, maxZoomBySize);
        _zoom = Math.Clamp(_zoom * factor, 0.3, maxZoom);
        ApplyZoom();
    }

    private void ApplyZoom()
    {
        PinImage.Width = Math.Round(_baseLogicalWidth * _zoom);
        PinImage.Height = Math.Round(_baseLogicalHeight * _zoom);
    }

    private void OnToggleTopmostClick(object? sender, RoutedEventArgs e)
    {
        Topmost = !Topmost;
        PinIcon.IsFilled = Topmost;
        PinIcon.RotationAngle = Topmost ? 45.0 : 0.0;
        PinToggleBtn.Opacity = Topmost ? 1.0 : 0.62;
        ToolTip.SetTip(PinToggleBtn, Topmost ? "取消置顶" : "保持置顶");
    }

    private void OnCloseClick(object? sender, RoutedEventArgs e) => Close();
}
