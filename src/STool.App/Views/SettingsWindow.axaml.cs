using System.ComponentModel;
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
    private bool _isClosed;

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
        _viewModel.PropertyChanged += OnViewModelPropertyChanged;
        _viewModel.FeedbackRequested += OnViewModelFeedbackRequested;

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

        WindowChrome.CloseRequested += RequestCloseWindow;
        Closing += OnWindowClosing;
        Closed += OnWindowClosed;

        UpdateVisibleTab(_viewModel.SelectedTabIndex);
    }

    public void ShowFeedback(string message, FeedbackTone tone = FeedbackTone.Normal) =>
        Feedback.Show(message, tone);

    public void ForceClose()
    {
        if (_isClosed) return;
        _allowClose = true;
        Close();
    }

    private void RequestCloseWindow()
    {
        if (_isClosed) return;
        Close();
    }

    private void OnWindowClosing(object? sender, WindowClosingEventArgs e)
    {
        if (_allowClose || e.CloseReason is WindowCloseReason.OSShutdown or WindowCloseReason.ApplicationShutdown)
        {
            return;
        }

        if (_viewModel is not null && !_viewModel.CanCloseWindow(() =>
        {
            if (!_isClosed)
            {
                _allowClose = true;
                Close();
            }
        }))
        {
            e.Cancel = true;
        }
    }

    private void OnWindowClosed(object? sender, EventArgs e)
    {
        _isClosed = true;
        if (_viewModel is not null)
        {
            _viewModel.PropertyChanged -= OnViewModelPropertyChanged;
            _viewModel.FeedbackRequested -= OnViewModelFeedbackRequested;
            _viewModel.ClearPendingGuardAction();
        }

        DataContext = null;
    }

    private void OnViewModelPropertyChanged(object? sender, PropertyChangedEventArgs args)
    {
        if (_viewModel is not null && args.PropertyName == nameof(SettingsViewModel.SelectedTabIndex))
        {
            UpdateVisibleTab(_viewModel.SelectedTabIndex);
        }
    }

    private void OnViewModelFeedbackRequested(string msg, FeedbackTone tone) =>
        Feedback.Show(msg, tone);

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
