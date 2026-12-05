using System.Collections.Specialized;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;

namespace STool.App.DesignSystem.Controls;

public partial class EditableModelComboBox : UserControl
{
    public static readonly StyledProperty<string> TextProperty =
        AvaloniaProperty.Register<EditableModelComboBox, string>(
            nameof(Text),
            string.Empty,
            defaultBindingMode: Avalonia.Data.BindingMode.TwoWay);

    public static readonly StyledProperty<string?> WatermarkProperty =
        AvaloniaProperty.Register<EditableModelComboBox, string?>(nameof(Watermark));

    public static readonly StyledProperty<IEnumerable<string>?> SuggestionsProperty =
        AvaloniaProperty.Register<EditableModelComboBox, IEnumerable<string>?>(nameof(Suggestions));

    private INotifyCollectionChanged? _subscribedCollection;

    public EditableModelComboBox()
    {
        InitializeComponent();
    }

    public string Text
    {
        get => GetValue(TextProperty);
        set => SetValue(TextProperty, value);
    }

    public string? Watermark
    {
        get => GetValue(WatermarkProperty);
        set => SetValue(WatermarkProperty, value);
    }

    public IEnumerable<string>? Suggestions
    {
        get => GetValue(SuggestionsProperty);
        set => SetValue(SuggestionsProperty, value);
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == SuggestionsProperty)
        {
            if (_subscribedCollection is not null)
            {
                _subscribedCollection.CollectionChanged -= OnSuggestionsCollectionChanged;
                _subscribedCollection = null;
            }

            if (change.NewValue is INotifyCollectionChanged incc)
            {
                _subscribedCollection = incc;
                _subscribedCollection.CollectionChanged += OnSuggestionsCollectionChanged;
            }

            if (DropPopup.IsOpen)
            {
                RebuildOptions();
            }
        }
    }

    private void OnSuggestionsCollectionChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        if (DropPopup.IsOpen)
        {
            RebuildOptions();
        }
    }

    private void OnToggleClick(object? sender, RoutedEventArgs e)
    {
        if (DropPopup.IsOpen)
        {
            DropPopup.IsOpen = false;
            return;
        }

        RebuildOptions();
        DropPopup.IsOpen = true;
    }

    private void RebuildOptions()
    {
        OptionsPanel.Children.Clear();
        var list = Suggestions?.Where(s => !string.IsNullOrWhiteSpace(s)).Distinct(StringComparer.OrdinalIgnoreCase).ToList() ?? [];

        if (list.Count == 0)
        {
            OptionsPanel.Children.Add(new TextBlock
            {
                Text = "暂无预设，可直接输入或点击获取模型",
                FontSize = 12,
                Foreground = this.TryFindResource("TextHintBrush", out var b) && b is IBrush br ? br : Brushes.Gray,
                Margin = new Thickness(8, 8)
            });
            return;
        }

        var checkGeom = this.TryFindResource("IconCheck", out var g) && g is Geometry geom ? geom : null;
        var accentBrush = this.TryFindResource("AccentBrush", out var ab) && ab is IBrush abr ? abr : Brushes.DodgerBlue;

        foreach (var item in list)
        {
            var isSelected = string.Equals(item, Text?.Trim(), StringComparison.OrdinalIgnoreCase);

            var rowGrid = new Grid
            {
                ColumnDefinitions = new ColumnDefinitions("*,Auto")
            };

            var label = new TextBlock
            {
                Text = item,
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

            var captured = item;
            btn.Click += (_, _) =>
            {
                Text = captured;
                DropPopup.IsOpen = false;
            };

            OptionsPanel.Children.Add(btn);
        }
    }
}
