using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using STool.App.DesignSystem.Controls;
using STool.App.Services;
using STool.App.ViewModels;

namespace STool.App.Views;

public partial class TranslationWindow : Window
{
    private readonly TranslationViewModel? _viewModel;
    private bool _allowClose;

    public TranslationWindow()
    {
        InitializeComponent();
    }

    public TranslationWindow(TranslationViewModel viewModel) : this()
    {
        _viewModel = viewModel;
        DataContext = viewModel;
        Icon = AppIconFactory.CreateAppIcon();

        _viewModel.FeedbackRequested += (msg, tone) => Feedback.Show(msg, tone);
        _viewModel.CloseWindowRequested += HideWindow;

        WindowChrome.PinToggled += pinned =>
            Feedback.Show(pinned ? "已置顶" : "已取消置顶", FeedbackTone.Normal);
        WindowChrome.CloseRequested += HideWindow;

        SourceInputBox.AddHandler(KeyDownEvent, OnSourceKeyDown, RoutingStrategies.Tunnel);
        KeyDown += OnWindowKeyDown;
        Closing += OnWindowClosing;
    }

    public void FocusInput()
    {
        SourceInputBox.Focus();
        SourceInputBox.CaretIndex = SourceInputBox.Text?.Length ?? 0;
    }

    public void ForceClose()
    {
        _allowClose = true;
        _viewModel?.CancelActiveTranslation();
        Close();
    }

    private void HideWindow()
    {
        _viewModel?.CancelActiveTranslation();
        FocusManager?.ClearFocus();
        Hide();
    }

    private void OnWindowClosing(object? sender, WindowClosingEventArgs e)
    {
        if (_allowClose || e.CloseReason is WindowCloseReason.OSShutdown or WindowCloseReason.ApplicationShutdown)
        {
            _viewModel?.CancelActiveTranslation();
            return;
        }

        e.Cancel = true;
        HideWindow();
    }

    private void OnSourceKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter && !e.KeyModifiers.HasFlag(KeyModifiers.Shift))
        {
            e.Handled = true;
            _viewModel?.TranslateOrStopCommand.Execute(null);
        }
    }

    private void OnWindowKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape)
        {
            e.Handled = true;
            if (_viewModel is { IsTranslating: true })
            {
                _viewModel.CancelActiveTranslation();
            }
            else
            {
                HideWindow();
            }
        }
    }
}
