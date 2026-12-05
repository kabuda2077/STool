using System.Collections.Specialized;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Data;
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

    private INotifyCollectionChanged? _subscribed;

    public event Action<string?>? SelectionChanged;

    public PopoverSelect()
    {
        InitializeComponent();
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

    private void RebuildMenu()
    {
        OptionsPanel.Children.Clear();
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

        foreach (var opt in items)
        {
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
                    Margin = new Thickness(8, 0, 0, 0),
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
            }

            var captured = opt.Value;
            btn.Click += (_, _) =>
            {
                SelectedValue = captured;
                DropPopup.IsOpen = false;
                SelectionChanged?.Invoke(captured);
            };

            OptionsPanel.Children.Add(btn);
        }
    }
}
