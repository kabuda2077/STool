using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.VisualTree;

namespace STool.App.DesignSystem.Controls;

public partial class AppWindowChrome : UserControl
{
    public static readonly StyledProperty<double> BarHeightProperty =
        AvaloniaProperty.Register<AppWindowChrome, double>(nameof(BarHeight), 44.0);

    public static readonly StyledProperty<Thickness> LeftPaddingProperty =
        AvaloniaProperty.Register<AppWindowChrome, Thickness>(nameof(LeftPadding), new Thickness(14, 0, 0, 0));

    public static readonly StyledProperty<bool> ShowPinButtonProperty =
        AvaloniaProperty.Register<AppWindowChrome, bool>(nameof(ShowPinButton), false);

    public static readonly StyledProperty<bool> ShowMaximizeButtonProperty =
        AvaloniaProperty.Register<AppWindowChrome, bool>(nameof(ShowMaximizeButton), true);

    public static readonly StyledProperty<bool> IsPinnedProperty =
        AvaloniaProperty.Register<AppWindowChrome, bool>(nameof(IsPinned), false);

    public static readonly StyledProperty<object?> StatusBadgeContentProperty =
        AvaloniaProperty.Register<AppWindowChrome, object?>(nameof(StatusBadgeContent));

    public static readonly StyledProperty<object?> CenterContentProperty =
        AvaloniaProperty.Register<AppWindowChrome, object?>(nameof(CenterContent));

    public static readonly DirectProperty<AppWindowChrome, double> PinRotationProperty =
        AvaloniaProperty.RegisterDirect<AppWindowChrome, double>(
            nameof(PinRotation),
            o => o.IsPinned ? 45.0 : 0.0);

    public static readonly DirectProperty<AppWindowChrome, string> PinTooltipProperty =
        AvaloniaProperty.RegisterDirect<AppWindowChrome, string>(
            nameof(PinTooltip),
            o => o.IsPinned ? "取消置顶" : "窗口置顶");

    public static readonly DirectProperty<AppWindowChrome, IBrush> PinForegroundProperty =
        AvaloniaProperty.RegisterDirect<AppWindowChrome, IBrush>(
            nameof(PinForeground),
            o => o.PinForeground);

    private static readonly IBrush PinnedBrush = new SolidColorBrush(Color.Parse("#18181D"));
    private static readonly IBrush UnpinnedBrush = new SolidColorBrush(Color.Parse("#484852"));

    public event Action<bool>? PinToggled;
    public event Action? CloseRequested;

    public AppWindowChrome()
    {
        InitializeComponent();
        TitleBarHost.PointerPressed += OnTitleBarPointerPressed;
        TitleBarHost.DoubleTapped += OnTitleBarDoubleTapped;
    }

    public double BarHeight
    {
        get => GetValue(BarHeightProperty);
        set => SetValue(BarHeightProperty, value);
    }

    public Thickness LeftPadding
    {
        get => GetValue(LeftPaddingProperty);
        set => SetValue(LeftPaddingProperty, value);
    }

    public bool ShowPinButton
    {
        get => GetValue(ShowPinButtonProperty);
        set => SetValue(ShowPinButtonProperty, value);
    }

    public bool ShowMaximizeButton
    {
        get => GetValue(ShowMaximizeButtonProperty);
        set => SetValue(ShowMaximizeButtonProperty, value);
    }

    public bool IsPinned
    {
        get => GetValue(IsPinnedProperty);
        set => SetValue(IsPinnedProperty, value);
    }

    public object? StatusBadgeContent
    {
        get => GetValue(StatusBadgeContentProperty);
        set => SetValue(StatusBadgeContentProperty, value);
    }

    public object? CenterContent
    {
        get => GetValue(CenterContentProperty);
        set => SetValue(CenterContentProperty, value);
    }

    public double PinRotation => IsPinned ? 45.0 : 0.0;
    public string PinTooltip => IsPinned ? "取消置顶" : "窗口置顶";
    public IBrush PinForeground => IsPinned ? PinnedBrush : UnpinnedBrush;

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == IsPinnedProperty)
        {
            var oldVal = change.GetOldValue<bool>();
            var newVal = change.GetNewValue<bool>();
            RaisePropertyChanged(PinRotationProperty, oldVal ? 45.0 : 0.0, newVal ? 45.0 : 0.0);
            RaisePropertyChanged(PinTooltipProperty, oldVal ? "取消置顶" : "窗口置顶", newVal ? "取消置顶" : "窗口置顶");
            RaisePropertyChanged(PinForegroundProperty, oldVal ? PinnedBrush : UnpinnedBrush, newVal ? PinnedBrush : UnpinnedBrush);

            if (newVal)
            {
                PinButton.Foreground = PinnedBrush;
            }
            else
            {
                PinButton.ClearValue(Button.ForegroundProperty);
            }

            if (TopLevel.GetTopLevel(this) is Window win)
            {
                win.Topmost = newVal;
            }
        }
    }

    private void OnTitleBarPointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (!e.GetCurrentPoint(this).Properties.IsLeftButtonPressed) return;

        // Only drag when pressing directly on empty title bar space (not interactive child buttons/controls).
        if (e.Source is Visual v && IsInsideInteractiveChild(v))
        {
            return;
        }

        if (TopLevel.GetTopLevel(this) is Window win)
        {
            win.BeginMoveDrag(e);
        }
    }

    private void OnTitleBarDoubleTapped(object? sender, TappedEventArgs e)
    {
        if (!ShowMaximizeButton) return;
        if (e.Source is Visual v && IsInsideInteractiveChild(v))
        {
            return;
        }

        ToggleMaximize();
    }

    private bool IsInsideInteractiveChild(Visual? visual)
    {
        var current = visual;
        while (current is not null && current != TitleBarHost)
        {
            if (current is Button or RadioButton or TextBox or ComboBox)
            {
                return true;
            }

            current = current.GetVisualParent();
        }

        return false;
    }

    private void OnPinClick(object? sender, RoutedEventArgs e)
    {
        IsPinned = !IsPinned;
        PinToggled?.Invoke(IsPinned);
    }

    private void OnMinimizeClick(object? sender, RoutedEventArgs e)
    {
        if (TopLevel.GetTopLevel(this) is Window win)
        {
            win.WindowState = WindowState.Minimized;
        }
    }

    private void OnMaximizeClick(object? sender, RoutedEventArgs e)
    {
        ToggleMaximize();
    }

    private void ToggleMaximize()
    {
        if (TopLevel.GetTopLevel(this) is not Window win) return;
        win.WindowState = win.WindowState == WindowState.Maximized
            ? WindowState.Normal
            : WindowState.Maximized;
        UpdateMaximizeIcon(win.WindowState);
    }

    private void UpdateMaximizeIcon(WindowState state)
    {
        var key = state == WindowState.Maximized ? "IconRestore" : "IconMaximize";
        if (this.TryFindResource(key, out var res) && res is Geometry geom)
        {
            MaxIcon.Data = geom;
        }
    }

    private void OnCloseClick(object? sender, RoutedEventArgs e)
    {
        if (CloseRequested is not null)
        {
            CloseRequested.Invoke();
            return;
        }

        if (TopLevel.GetTopLevel(this) is Window win)
        {
            win.Close();
        }
    }
}
