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
    private bool _isClosed;

    public TranslationWindow()
    {
        InitializeComponent();
    }

    public TranslationWindow(TranslationViewModel viewModel) : this()
    {
        _viewModel = viewModel;
        DataContext = viewModel;
        Icon = AppIconFactory.CreateAppIcon();

        _viewModel.FeedbackRequested += OnViewModelFeedbackRequested;
        _viewModel.CloseWindowRequested += CloseWindow;

        WindowChrome.PinToggled += pinned =>
            Feedback.Show(pinned ? "已置顶" : "已取消置顶", FeedbackTone.Normal);
        WindowChrome.CloseRequested += CloseWindow;

        SourceInputBox.AddHandler(KeyDownEvent, OnSourceKeyDown, RoutingStrategies.Tunnel);
        KeyDown += OnWindowKeyDown;
        Closing += OnWindowClosing;
        Closed += OnWindowClosed;
    }

    public void FocusInput()
    {
        SourceInputBox.Focus();
        SourceInputBox.CaretIndex = SourceInputBox.Text?.Length ?? 0;
    }

    public void ForceClose()
    {
        _viewModel?.CancelActiveTranslation();
        CloseWindow();
    }

    private void CloseWindow()
    {
        if (_isClosed) return;
        _viewModel?.CancelActiveTranslation();
        Close();
    }

    private void OnWindowClosing(object? sender, WindowClosingEventArgs e)
    {
        _viewModel?.CancelActiveTranslation();
    }

    private void OnWindowClosed(object? sender, EventArgs e)
    {
        _isClosed = true;
        _viewModel?.CancelActiveTranslation();
        if (_viewModel is not null)
        {
            _viewModel.FeedbackRequested -= OnViewModelFeedbackRequested;
            _viewModel.CloseWindowRequested -= CloseWindow;
        }

        DataContext = null;
    }

    private void OnViewModelFeedbackRequested(string msg, FeedbackTone tone) =>
        Feedback.Show(msg, tone);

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
                CloseWindow();
            }
        }
    }
}
