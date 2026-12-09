using System.Windows.Input;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Threading;

namespace STool.App.DesignSystem.Controls;

/// <summary>
/// Two-step inline confirmation button (DESIGN.md §4.5):
/// First click switches text to ConfirmText in danger styling and auto-resets after 3 seconds.
/// Second click invokes ConfirmedCommand.
/// </summary>
public sealed class InlineConfirmButton : Button
{
    public static readonly StyledProperty<string> DefaultTextProperty =
        AvaloniaProperty.Register<InlineConfirmButton, string>(nameof(DefaultText), "删除");

    public static readonly StyledProperty<string> ConfirmTextProperty =
        AvaloniaProperty.Register<InlineConfirmButton, string>(nameof(ConfirmText), "确认删除？");

    public static readonly StyledProperty<ICommand?> ConfirmedCommandProperty =
        AvaloniaProperty.Register<InlineConfirmButton, ICommand?>(nameof(ConfirmedCommand));

    public static readonly StyledProperty<object?> ConfirmedCommandParameterProperty =
        AvaloniaProperty.Register<InlineConfirmButton, object?>(nameof(ConfirmedCommandParameter));

    private readonly DispatcherTimer _resetTimer;
    private bool _isConfirming;

    protected override Type StyleKeyOverride => typeof(Button);

    public InlineConfirmButton()
    {
        _resetTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(3) };
        _resetTimer.Tick += (_, _) => Reset();
        Content = DefaultText;
    }

    public string DefaultText
    {
        get => GetValue(DefaultTextProperty);
        set => SetValue(DefaultTextProperty, value);
    }

    public string ConfirmText
    {
        get => GetValue(ConfirmTextProperty);
        set => SetValue(ConfirmTextProperty, value);
    }

    public ICommand? ConfirmedCommand
    {
        get => GetValue(ConfirmedCommandProperty);
        set => SetValue(ConfirmedCommandProperty, value);
    }

    public object? ConfirmedCommandParameter
    {
        get => GetValue(ConfirmedCommandParameterProperty);
        set => SetValue(ConfirmedCommandParameterProperty, value);
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == DefaultTextProperty && !_isConfirming)
        {
            Content = DefaultText;
        }
        else if (change.Property == ConfirmTextProperty && _isConfirming)
        {
            Content = ConfirmText;
        }
    }

    protected override void OnClick()
    {
        base.OnClick();
        if (!_isConfirming)
        {
            _isConfirming = true;
            PseudoClasses.Set(":confirming", true);
            Content = ConfirmText;
            _resetTimer.Stop();
            _resetTimer.Start();
            return;
        }

        var cmd = ConfirmedCommand;
        var param = ConfirmedCommandParameter;
        Reset();

        if (cmd is not null && cmd.CanExecute(param))
        {
            cmd.Execute(param);
        }
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnDetachedFromVisualTree(e);
        Reset();
    }

    public void Reset()
    {
        _resetTimer.Stop();
        _isConfirming = false;
        PseudoClasses.Set(":confirming", false);
        Content = DefaultText;
    }
}
