using System.Collections.Specialized;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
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
    private readonly List<(Button Button, string Value)> _optionButtons = [];
    private int _highlightedIndex = -1;

    public EditableModelComboBox()
    {
        InitializeComponent();
        DropPopup.Opened += (_, _) => ChevronIcon.RotationAngle = 180.0;
        DropPopup.Closed += (_, _) =>
        {
            ChevronIcon.RotationAngle = 0.0;
            _highlightedIndex = -1;
        };
        InputBox.KeyDown += OnInputKeyDown;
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

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        if (_subscribedCollection is null && Suggestions is INotifyCollectionChanged incc)
        {
            _subscribedCollection = incc;
            _subscribedCollection.CollectionChanged += OnSuggestionsCollectionChanged;
        }
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnDetachedFromVisualTree(e);
        DropPopup.IsOpen = false;
        if (_subscribedCollection is not null)
        {
            _subscribedCollection.CollectionChanged -= OnSuggestionsCollectionChanged;
            _subscribedCollection = null;
        }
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

    private void OnInputKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape && DropPopup.IsOpen)
        {
            e.Handled = true;
            DropPopup.IsOpen = false;
            return;
        }

        if (e.Key == Key.Down)
        {
            e.Handled = true;
            if (!DropPopup.IsOpen)
            {
                RebuildOptions();
                DropPopup.IsOpen = true;
            }
            if (_optionButtons.Count > 0)
            {
                var next = _highlightedIndex < 0 ? 0 : (_highlightedIndex + 1) % _optionButtons.Count;
                SetHighlight(next);
            }
        }
        else if (e.Key == Key.Up && DropPopup.IsOpen && _optionButtons.Count > 0)
        {
            e.Handled = true;
            var next = _highlightedIndex < 0 ? _optionButtons.Count - 1 : (_highlightedIndex - 1 + _optionButtons.Count) % _optionButtons.Count;
            SetHighlight(next);
        }
        else if (e.Key == Key.Enter && DropPopup.IsOpen && _highlightedIndex >= 0 && _highlightedIndex < _optionButtons.Count)
        {
            e.Handled = true;
            Text = _optionButtons[_highlightedIndex].Value;
            DropPopup.IsOpen = false;
        }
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

    private void RebuildOptions()
    {
        OptionsPanel.Children.Clear();
        _optionButtons.Clear();
        _highlightedIndex = -1;
        var list = Suggestions?.Where(s => !string.IsNullOrWhiteSpace(s)).Distinct(StringComparer.OrdinalIgnoreCase).ToList() ?? [];

        if (list.Count == 0)
        {
            OptionsPanel.Children.Add(new TextBlock
            {
                Text = "暂无预设模型",
                FontSize = 12,
                Foreground = this.TryFindResource("TextHintBrush", out var b) && b is IBrush br ? br : Brushes.Gray,
                Margin = new Thickness(8, 8)
            });
            return;
        }

        var checkGeom = this.TryFindResource("IconCheck", out var g) && g is Geometry geom ? geom : null;
        var accentBrush = this.TryFindResource("AccentBrush", out var ab) && ab is IBrush abr ? abr : Brushes.DodgerBlue;

        for (var idx = 0; idx < list.Count; idx++)
        {
            var item = list[idx];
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
                _highlightedIndex = idx;
            }

            var captured = item;
            btn.Click += (_, _) =>
            {
                Text = captured;
                DropPopup.IsOpen = false;
            };

            _optionButtons.Add((btn, item));
            OptionsPanel.Children.Add(btn);
        }
    }
}
