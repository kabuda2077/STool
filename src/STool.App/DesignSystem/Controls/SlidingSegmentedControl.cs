using Avalonia;
using Avalonia.Animation;
using Avalonia.Animation.Easings;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Data;
using Avalonia.Layout;
using Avalonia.Media;

namespace STool.App.DesignSystem.Controls;

public enum SegmentedVariant
{
    CardTrack,
    CanvasTrack,
    TransparentNav
}

/// <summary>
/// Sliding pill segmented control &amp; Settings top-bar navigation (DESIGN.md §4.1 &amp; §5.1).
/// Supports smooth thumb slide animation and optional selection guard (e.g. unsaved changes check).
/// </summary>
public sealed class SlidingSegmentedControl : Border
{
    public static readonly StyledProperty<IReadOnlyList<string>?> ItemsProperty =
        AvaloniaProperty.Register<SlidingSegmentedControl, IReadOnlyList<string>?>(nameof(Items));

    public static readonly StyledProperty<int> SelectedIndexProperty =
        AvaloniaProperty.Register<SlidingSegmentedControl, int>(
            nameof(SelectedIndex),
            0,
            defaultBindingMode: BindingMode.TwoWay);

    public static readonly StyledProperty<SegmentedVariant> VariantProperty =
        AvaloniaProperty.Register<SlidingSegmentedControl, SegmentedVariant>(nameof(Variant), SegmentedVariant.CardTrack);

    public static readonly StyledProperty<bool> IsEqualWidthProperty =
        AvaloniaProperty.Register<SlidingSegmentedControl, bool>(nameof(IsEqualWidth), false);

    private readonly Grid _hostGrid;
    private readonly Border _pill;
    private readonly TranslateTransform _pillTransform;
    private Panel _buttonsPanel;
    private readonly List<Button> _buttons = [];

    public Func<int, bool>? SelectionGuard { get; set; }
    public event Action<int>? SelectedIndexChanged;

    public SlidingSegmentedControl()
    {
        CornerRadius = new CornerRadius(6);
        Padding = new Thickness(2);
        Height = 28;

        _pillTransform = new TranslateTransform();
        _pill = new Border
        {
            CornerRadius = new CornerRadius(6),
            HorizontalAlignment = HorizontalAlignment.Left,
            VerticalAlignment = VerticalAlignment.Stretch,
            IsHitTestVisible = false,
            RenderTransform = _pillTransform,
            Transitions =
            [
                new DoubleTransition
                {
                    Property = WidthProperty,
                    Duration = TimeSpan.FromMilliseconds(180),
                    Easing = new CubicEaseOut()
                }
            ]
        };
        _pillTransform.Transitions =
        [
            new DoubleTransition
            {
                Property = TranslateTransform.XProperty,
                Duration = TimeSpan.FromMilliseconds(180),
                Easing = new CubicEaseOut()
            }
        ];

        _buttonsPanel = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 2
        };

        _hostGrid = new Grid();
        _hostGrid.Children.Add(_pill);
        _hostGrid.Children.Add(_buttonsPanel);
        Child = _hostGrid;

        ApplyVariantVisuals();
        LayoutUpdated += OnHostLayoutUpdated;
    }

    public IReadOnlyList<string>? Items
    {
        get => GetValue(ItemsProperty);
        set => SetValue(ItemsProperty, value);
    }

    public int SelectedIndex
    {
        get => GetValue(SelectedIndexProperty);
        set => SetValue(SelectedIndexProperty, value);
    }

    public SegmentedVariant Variant
    {
        get => GetValue(VariantProperty);
        set => SetValue(VariantProperty, value);
    }

    public bool IsEqualWidth
    {
        get => GetValue(IsEqualWidthProperty);
        set => SetValue(IsEqualWidthProperty, value);
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        ApplyVariantVisuals();
        UpdateActiveStates();
        UpdatePillPosition();
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == ItemsProperty)
        {
            RebuildButtons();
        }
        else if (change.Property == SelectedIndexProperty)
        {
            UpdateActiveStates();
            UpdatePillPosition();
            SelectedIndexChanged?.Invoke(SelectedIndex);
        }
        else if (change.Property == VariantProperty || change.Property == IsEqualWidthProperty)
        {
            ApplyVariantVisuals();
            RebuildButtons();
        }
    }

    private void ApplyVariantVisuals()
    {
        var surfaceBrush = ResolveBrush("BgSurfaceBrush", Colors.White);
        _pill.Background = surfaceBrush;

        switch (Variant)
        {
            case SegmentedVariant.TransparentNav:
                Background = Brushes.Transparent;
                Padding = new Thickness(0);
                Height = 28;
                _pill.CornerRadius = new CornerRadius(6);
                _pill.Classes.Set("seg-nav-pill", true);
                _pill.ClearValue(BorderThicknessProperty);
                _pill.BorderBrush = ResolveBrush("BorderBrushDefault", Color.Parse("#E2E2E8"));
                _pill.BoxShadow = new BoxShadows(new BoxShadow
                {
                    OffsetX = 0,
                    OffsetY = 1,
                    Blur = 3,
                    Spread = 0,
                    Color = Color.Parse("#1418181D")
                });
                if (_buttonsPanel is StackPanel spNav) spNav.Spacing = 4;
                break;
            case SegmentedVariant.CanvasTrack:
                Background = ResolveBrush("BgControlCanvasBrush", Color.Parse("#E6E6ED"));
                Padding = new Thickness(2);
                Height = 28;
                _pill.CornerRadius = new CornerRadius(4);
                _pill.Classes.Set("seg-nav-pill", false);
                _pill.BorderThickness = new Thickness(0);
                _pill.BorderBrush = Brushes.Transparent;
                // Keep blur <= 1.2 so shadow stays cleanly inside the 2px track margin without bleeding onto the canvas.
                _pill.BoxShadow = new BoxShadows(new BoxShadow
                {
                    OffsetX = 0,
                    OffsetY = 0.5,
                    Blur = 1.2,
                    Spread = 0,
                    Color = Color.Parse("#1418181D")
                });
                if (_buttonsPanel is StackPanel spCan) spCan.Spacing = 2;
                break;
            default:
                Background = ResolveBrush("BgControlBrush", Color.Parse("#EFEFF3"));
                Padding = new Thickness(2);
                Height = 28;
                _pill.CornerRadius = new CornerRadius(4);
                _pill.Classes.Set("seg-nav-pill", false);
                _pill.BorderThickness = new Thickness(0);
                _pill.BorderBrush = Brushes.Transparent;
                _pill.BoxShadow = new BoxShadows(new BoxShadow
                {
                    OffsetX = 0,
                    OffsetY = 0.5,
                    Blur = 1.2,
                    Spread = 0,
                    Color = Color.Parse("#1418181D")
                });
                if (_buttonsPanel is StackPanel spCard) spCard.Spacing = 2;
                break;
        }
    }

    private void RebuildButtons()
    {
        _hostGrid.Children.Remove(_buttonsPanel);
        _buttonsPanel = IsEqualWidth
            ? new UniformGrid { Rows = 1, Columns = Math.Max(1, Items?.Count ?? 1) }
            : new StackPanel { Orientation = Orientation.Horizontal, Spacing = Variant == SegmentedVariant.TransparentNav ? 4 : 2 };
        _hostGrid.Children.Add(_buttonsPanel);
        _buttons.Clear();

        if (Items is null) return;

        var isNav = Variant == SegmentedVariant.TransparentNav;
        for (var i = 0; i < Items.Count; i++)
        {
            var idx = i;
            var btn = new Button
            {
                Content = Items[i],
                Classes = { isNav ? "seg-nav-item" : "seg-item" },
                HorizontalAlignment = IsEqualWidth ? HorizontalAlignment.Stretch : HorizontalAlignment.Left,
                VerticalAlignment = VerticalAlignment.Stretch,
                VerticalContentAlignment = VerticalAlignment.Center,
                HorizontalContentAlignment = HorizontalAlignment.Center
            };
            btn.Click += (_, _) => TrySelect(idx);
            _buttons.Add(btn);
            _buttonsPanel.Children.Add(btn);
        }

        UpdateActiveStates();
        UpdatePillPosition();
    }

    private void TrySelect(int targetIndex)
    {
        if (targetIndex == SelectedIndex) return;
        if (SelectionGuard is not null && !SelectionGuard(targetIndex))
        {
            return;
        }

        SelectedIndex = targetIndex;
    }

    private void UpdateActiveStates()
    {
        for (var i = 0; i < _buttons.Count; i++)
        {
            _buttons[i].Classes.Set("active", i == SelectedIndex);
        }
    }

    private void OnHostLayoutUpdated(object? sender, EventArgs e)
    {
        if (!IsVisible) return;
        UpdatePillPosition();
    }

    private void UpdatePillPosition()
    {
        if (SelectedIndex < 0 || SelectedIndex >= _buttons.Count)
        {
            _pill.IsVisible = false;
            return;
        }

        var target = _buttons[SelectedIndex];
        if (target.Bounds.Width <= 0) return;

        if (!_pill.IsVisible) _pill.IsVisible = true;
        if (double.IsNaN(_pill.Width) || Math.Abs(_pill.Width - target.Bounds.Width) > 0.05)
        {
            _pill.Width = target.Bounds.Width;
        }

        if (double.IsNaN(_pillTransform.X) || Math.Abs(_pillTransform.X - target.Bounds.X) > 0.05)
        {
            _pillTransform.X = target.Bounds.X;
        }
    }

    private IBrush ResolveBrush(string key, Color fallback) =>
        this.TryFindResource(key, out var res) && res is IBrush b ? b : new SolidColorBrush(fallback);
}
