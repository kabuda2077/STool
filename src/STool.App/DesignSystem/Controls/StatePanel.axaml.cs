using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;

namespace STool.App.DesignSystem.Controls;

public partial class StatePanel : UserControl
{
    public static readonly StyledProperty<string> TitleProperty =
        AvaloniaProperty.Register<StatePanel, string>(nameof(Title), string.Empty);

    public static readonly StyledProperty<string> DescriptionProperty =
        AvaloniaProperty.Register<StatePanel, string>(nameof(Description), string.Empty);

    public static readonly StyledProperty<IBrush> DotBrushProperty =
        AvaloniaProperty.Register<StatePanel, IBrush>(nameof(DotBrush), new SolidColorBrush(Color.Parse("#C9372C")));

    public static readonly StyledProperty<object?> ActionsContentProperty =
        AvaloniaProperty.Register<StatePanel, object?>(nameof(ActionsContent));

    public StatePanel()
    {
        InitializeComponent();
    }

    public string Title
    {
        get => GetValue(TitleProperty);
        set => SetValue(TitleProperty, value);
    }

    public string Description
    {
        get => GetValue(DescriptionProperty);
        set => SetValue(DescriptionProperty, value);
    }

    public IBrush DotBrush
    {
        get => GetValue(DotBrushProperty);
        set => SetValue(DotBrushProperty, value);
    }

    public object? ActionsContent
    {
        get => GetValue(ActionsContentProperty);
        set => SetValue(ActionsContentProperty, value);
    }
}
