using System.Collections.Specialized;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Data;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;

namespace STool.App.DesignSystem.Controls;

public sealed record SelectOption(string Value, string Label);

public partial class PopoverSelect : UserControl
{
    public static readonly StyledProperty<IEnumerable<SelectOption>?> OptionsProperty =
        AvaloniaProperty.Register<PopoverSelect, IEnumerable<SelectOption>?>(nameof(Options));

    public static readonly StyledProperty<string?> SelectedValueProperty =
        AvaloniaProperty.Register<PopoverSelect, string?>(
            nameof(SelectedValue),
            null,
            defaultBindingMode: BindingMode.TwoWay);

    public static readonly StyledProperty<string> PlaceholderProperty =
        AvaloniaProperty.Register<PopoverSelect, string>(nameof(Placeholder), "请选择");

    public static readonly StyledProperty<double> ControlHeightProperty =
        AvaloniaProperty.Register<PopoverSelect, double>(nameof(ControlHeight), 32.0);

    public static readonly StyledProperty<bool> IsCanvasSurfaceProperty =
        AvaloniaProperty.Register<PopoverSelect, bool>(nameof(IsCanvasSurface), false);

    public static readonly StyledProperty<bool> AlignPopupRightProperty =
        AvaloniaProperty.Register<PopoverSelect, bool>(nameof(AlignPopupRight), false);

    private INotifyCollectionChanged? _subscribed;
    private readonly List<(Button Button, string Value)> _optionButtons = [];
    private int _highlightedIndex = -1;

    public event Action<string?>? SelectionChanged;

    public PopoverSelect()
    {
        InitializeComponent();
        DropPopup.Opened += (_, _) => SetOpenVisuals(true);
        DropPopup.Closed += (_, _) => SetOpenVisuals(false);
        TriggerButton.KeyDown += OnKeyNavigation;
        OptionsPanel.KeyDown += OnKeyNavigation;
        UpdateLabel();
    }

    public IEnumerable<SelectOption>? Options
    {
        get => GetValue(OptionsProperty);
        set => SetValue(OptionsProperty, value);
    }

    public string? SelectedValue
    {
        get => GetValue(SelectedValueProperty);
        set => SetValue(SelectedValueProperty, value);
    }

    public string Placeholder
    {
        get => GetValue(PlaceholderProperty);
        set => SetValue(PlaceholderProperty, value);
    }

    public double ControlHeight
    {
        get => GetValue(ControlHeightProperty);
        set => SetValue(ControlHeightProperty, value);
    }

    public bool IsCanvasSurface
    {
        get => GetValue(IsCanvasSurfaceProperty);
        set => SetValue(IsCanvasSurfaceProperty, value);
    }

    public bool AlignPopupRight
    {
        get => GetValue(AlignPopupRightProperty);
        set => SetValue(AlignPopupRightProperty, value);
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        if (_subscribed is null && Options is INotifyCollectionChanged incc)
        {
            _subscribed = incc;
            _subscribed.CollectionChanged += OnOptionsCollectionChanged;
            UpdateLabel();
        }
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnDetachedFromVisualTree(e);
        DropPopup.IsOpen = false;
        if (_subscribed is not null)
        {
            _subscribed.CollectionChanged -= OnOptionsCollectionChanged;
            _subscribed = null;
        }
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == OptionsProperty)
        {
            if (_subscribed is not null)
            {
                _subscribed.CollectionChanged -= OnOptionsCollectionChanged;
                _subscribed = null;
            }

            if (change.NewValue is INotifyCollectionChanged incc)
            {
                _subscribed = incc;
                _subscribed.CollectionChanged += OnOptionsCollectionChanged;
            }

            UpdateLabel();
        }
        else if (change.Property == SelectedValueProperty || change.Property == PlaceholderProperty)
        {
            UpdateLabel();
        }
        else if (change.Property == IsCanvasSurfaceProperty)
        {
            TriggerButton.Classes.Set("on-canvas", IsCanvasSurface);
        }
        else if (change.Property == AlignPopupRightProperty)
        {
            DropPopup.Placement = AlignPopupRight
                ? PlacementMode.BottomEdgeAlignedRight
                : PlacementMode.BottomEdgeAlignedLeft;
            DropPopup.HorizontalOffset = AlignPopupRight ? 16 : -16;
        }
    }

    private void OnOptionsCollectionChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        UpdateLabel();
        if (DropPopup.IsOpen)
        {
            RebuildMenu();
        }
    }

    private void UpdateLabel()
    {
        var match = Options?.FirstOrDefault(o => string.Equals(o.Value, SelectedValue, StringComparison.Ordinal));
        if (match is not null)
        {
            SelectedLabel.Text = match.Label;
            SelectedLabel.Foreground = this.TryFindResource("TextPrimaryBrush", out var b) && b is IBrush br ? br : Brushes.Black;
        }
        else
        {
            SelectedLabel.Text = Placeholder;
            SelectedLabel.Foreground = this.TryFindResource("TextHintBrush", out var b) && b is IBrush br ? br : Brushes.Gray;
        }
    }

    private void OnTriggerClick(object? sender, RoutedEventArgs e)
    {
        if (DropPopup.IsOpen)
        {
            DropPopup.IsOpen = false;
            return;
        }

        RebuildMenu();
        DropPopup.IsOpen = true;
    }

    private void SetOpenVisuals(bool isOpen)
    {
        TriggerButton.Classes.Set("open", isOpen);
        ChevronIcon.RotationAngle = isOpen ? 180.0 : 0.0;
        if (!isOpen)
        {
            _highlightedIndex = -1;
        }
    }

    private void OnKeyNavigation(object? sender, KeyEventArgs e)
    {
        if (!DropPopup.IsOpen)
        {
            if (e.Key is Key.Down or Key.Up or Key.Space)
            {
                e.Handled = true;
                RebuildMenu();
                DropPopup.IsOpen = true;
            }
            return;
        }

        if (e.Key == Key.Escape)
        {
            e.Handled = true;
            DropPopup.IsOpen = false;
            TriggerButton.Focus();
            return;
        }

        if (_optionButtons.Count == 0) return;

        if (e.Key == Key.Down)
        {
            e.Handled = true;
            MoveHighlight(1);
        }
        else if (e.Key == Key.Up)
        {
            e.Handled = true;
            MoveHighlight(-1);
        }
        else if (e.Key == Key.Enter && _highlightedIndex >= 0 && _highlightedIndex < _optionButtons.Count)
        {
            e.Handled = true;
            var val = _optionButtons[_highlightedIndex].Value;
            SelectedValue = val;
            DropPopup.IsOpen = false;
            SelectionChanged?.Invoke(val);
            TriggerButton.Focus();
        }
    }

    private void MoveHighlight(int delta)
    {
        var next = _highlightedIndex < 0
            ? (delta > 0 ? 0 : _optionButtons.Count - 1)
            : (_highlightedIndex + delta + _optionButtons.Count) % _optionButtons.Count;
        SetHighlight(next);
    }

    private void SetHighlight(int index)
    {
        _highlightedIndex = index;
        for (var i = 0; i < _optionButtons.Count; i++)
        {
            _optionButtons[i].Button.Classes.Set("keyboard-focus", i == index);
        }
        if (index >= 0 && index < _optionButtons.Count)
        {
            _optionButtons[index].Button.BringIntoView();
        }
    }

    private void RebuildMenu()
    {
        OptionsPanel.Children.Clear();
        _optionButtons.Clear();
        _highlightedIndex = -1;
        var items = Options?.ToList() ?? [];
        if (items.Count == 0)
        {
            OptionsPanel.Children.Add(new TextBlock
            {
                Text = "暂无可选项",
                FontSize = 12,
                Foreground = this.TryFindResource("TextHintBrush", out var b) && b is IBrush br ? br : Brushes.Gray,
                Margin = new Thickness(8, 8)
            });
            return;
        }

        var checkGeom = this.TryFindResource("IconCheck", out var g) && g is Geometry geom ? geom : null;
        var accentBrush = this.TryFindResource("AccentBrush", out var ab) && ab is IBrush abr ? abr : Brushes.DodgerBlue;

        for (var idx = 0; idx < items.Count; idx++)
        {
            var opt = items[idx];
            var isSelected = string.Equals(opt.Value, SelectedValue, StringComparison.Ordinal);

            var rowGrid = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto") };
            var label = new TextBlock
            {
                Text = opt.Label,
                TextTrimming = TextTrimming.CharacterEllipsis,
                VerticalAlignment = VerticalAlignment.Center,
                FontWeight = FontWeight.Normal,
                FontSize = 12.5
            };
            Grid.SetColumn(label, 0);
            rowGrid.Children.Add(label);

            if (isSelected && checkGeom is not null)
            {
                var check = new LucideIcon
                {
                    Data = checkGeom,
                    IconSize = 13,
                    StrokeWidth = 1.8,
                    Foreground = accentBrush,
                    Margin = new Thickness(12, 0, 0, 0),
                    VerticalAlignment = VerticalAlignment.Center
                };
                Grid.SetColumn(check, 1);
                rowGrid.Children.Add(check);
            }

            var btn = new Button
            {
                Classes = { "popover-item" },
                Content = rowGrid,
                HorizontalAlignment = HorizontalAlignment.Stretch,
                HorizontalContentAlignment = HorizontalAlignment.Stretch
            };
            if (isSelected)
            {
                btn.Classes.Add("selected");
                _highlightedIndex = idx;
            }

            var captured = opt.Value;
            btn.Click += (_, _) =>
            {
                SelectedValue = captured;
                DropPopup.IsOpen = false;
                SelectionChanged?.Invoke(captured);
            };

            _optionButtons.Add((btn, opt.Value));
            OptionsPanel.Children.Add(btn);
        }
    }
}
