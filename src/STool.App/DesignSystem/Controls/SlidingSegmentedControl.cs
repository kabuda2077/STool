using Avalonia;
using Avalonia.Animation;
using Avalonia.Animation.Easings;
using Avalonia.Controls;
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

    private readonly Grid _hostGrid;
    private readonly Border _pill;
    private readonly TranslateTransform _pillTransform;
    private readonly StackPanel _buttonsPanel;
    private readonly List<Button> _buttons = [];

    public Func<int, bool>? SelectionGuard { get; set; }
    public event Action<int>? SelectedIndexChanged;

    public SlidingSegmentedControl()
    {
        CornerRadius = new CornerRadius(8);
        Padding = new Thickness(2);
        Height = 28;

        _pillTransform = new TranslateTransform();
        _pill = new Border
        {
            CornerRadius = new CornerRadius(6),
            BorderThickness = new Thickness(1),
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
        else if (change.Property == VariantProperty)
        {
            ApplyVariantVisuals();
            RebuildButtons();
        }
    }

    private void ApplyVariantVisuals()
    {
        var surfaceBrush = ResolveBrush("BgSurfaceBrush", Colors.White);
        var borderBrush = ResolveBrush("BorderBrushDefault", Color.Parse("#E2E2E8"));

        _pill.Background = surfaceBrush;
        _pill.BorderBrush = borderBrush;

        switch (Variant)
        {
            case SegmentedVariant.TransparentNav:
                Background = Brushes.Transparent;
                Padding = new Thickness(0);
                Height = 30;
                _buttonsPanel.Spacing = 4;
                break;
            case SegmentedVariant.CanvasTrack:
                Background = ResolveBrush("BgControlCanvasBrush", Color.Parse("#E6E6ED"));
                Padding = new Thickness(2);
                Height = 28;
                _buttonsPanel.Spacing = 2;
                break;
            default:
                Background = ResolveBrush("BgControlBrush", Color.Parse("#EFEFF3"));
                Padding = new Thickness(2);
                Height = 28;
                _buttonsPanel.Spacing = 2;
                break;
        }
    }

    private void RebuildButtons()
    {
        _buttonsPanel.Children.Clear();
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

        _pill.IsVisible = true;
        _pill.Width = target.Bounds.Width;
        _pillTransform.X = target.Bounds.X;
    }

    private IBrush ResolveBrush(string key, Color fallback) =>
        this.TryFindResource(key, out var res) && res is IBrush b ? b : new SolidColorBrush(fallback);
}
