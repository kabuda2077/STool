using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using STool.App.DesignSystem.Controls;
using STool.App.Services;
using STool.App.ViewModels;
using STool.Core.Configuration;

namespace STool.App.Views;

public partial class SettingsWindow : Window
{
    private readonly SettingsViewModel? _viewModel;
    private bool _allowClose;

    public SettingsWindow()
    {
        InitializeComponent();
    }

    public SettingsWindow(SettingsViewModel viewModel) : this()
    {
        _viewModel = viewModel;
        DataContext = viewModel;
        Icon = AppIconFactory.CreateAppIcon();

        NavTabs.SelectionGuard = idx => _viewModel.CanSwitchTab(idx);
        NavTabs.SelectedIndexChanged += UpdateVisibleTab;
        _viewModel.PropertyChanged += (_, args) =>
        {
            if (args.PropertyName == nameof(SettingsViewModel.SelectedTabIndex))
            {
                UpdateVisibleTab(_viewModel.SelectedTabIndex);
            }
        };

        _viewModel.FeedbackRequested += (msg, tone) => Feedback.Show(msg, tone);

        HkScreenshot.BindingCaptured += b => _viewModel.UpdateHotkey(HotkeyAction.Screenshot, b);
        HkTranslate.BindingCaptured += b => _viewModel.UpdateHotkey(HotkeyAction.Translate, b);
        HkClipboard.BindingCaptured += b => _viewModel.UpdateHotkey(HotkeyAction.Clipboard, b);
        HkLanTransfer.BindingCaptured += b => _viewModel.UpdateHotkey(HotkeyAction.LanTransfer, b);
        HkSettings.BindingCaptured += b => _viewModel.UpdateHotkey(HotkeyAction.Settings, b);

        NewExcludedAppBox.KeyDown += (_, e) =>
        {
            if (e.Key == Key.Enter)
            {
                e.Handled = true;
                _viewModel.AddExcludedAppCommand.Execute(null);
            }
        };

        WindowChrome.CloseRequested += RequestHideOrClose;
        Closing += OnWindowClosing;

        UpdateVisibleTab(_viewModel.SelectedTabIndex);
    }

    public void ShowFeedback(string message, FeedbackTone tone = FeedbackTone.Normal) =>
        Feedback.Show(message, tone);

    public void ForceClose()
    {
        _allowClose = true;
        Close();
    }

    private void RequestHideOrClose()
    {
        if (_viewModel is not null && !_viewModel.CanCloseWindow(() => HideWindowCleanly()))
        {
            return;
        }

        HideWindowCleanly();
    }

    private void HideWindowCleanly()
    {
        // Clear focus so hidden TextBox caret blink timers don't wake the UI thread while idle in tray.
        FocusManager?.ClearFocus();
        Hide();
    }

    private void OnWindowClosing(object? sender, WindowClosingEventArgs e)
    {
        if (_allowClose || e.CloseReason is WindowCloseReason.OSShutdown or WindowCloseReason.ApplicationShutdown)
        {
            return;
        }

        // Keep app alive in tray on window close; guard unsaved AI edits first.
        e.Cancel = true;
        RequestHideOrClose();
    }

    private void UpdateVisibleTab(int index)
    {
        TabGeneral.IsVisible = index == 0;
        TabClipboard.IsVisible = index == 1;
        TabRecognition.IsVisible = index == 2;
        TabAiConnections.IsVisible = index == 3;
    }

    private void OnRemoveExcludedAppClick(object? sender, RoutedEventArgs e)
    {
        if (_viewModel is not null && sender is Button { Tag: string appName })
        {
            _viewModel.RemoveExcludedAppCommand.Execute(appName);
        }
    }
}
