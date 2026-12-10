using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Platform.Storage;
using STool.App.DesignSystem.Controls;
using STool.App.Services;
using STool.App.ViewModels;

namespace STool.App.Views;

public partial class LanTransferWindow : Window
{
    private readonly LanTransferViewModel? _viewModel;
    private readonly Action<string>? _onBackgroundContinueNotice;
    private bool _allowClose;
    private bool _closeLifecycleHandled;
    private bool _isClosed;

    public LanTransferWindow()
    {
        InitializeComponent();
    }

    public LanTransferWindow(
        LanTransferViewModel viewModel,
        Action<string>? onBackgroundContinueNotice = null) : this()
    {
        _viewModel = viewModel;
        _onBackgroundContinueNotice = onBackgroundContinueNotice;
        DataContext = viewModel;
        Icon = AppIconFactory.CreateAppIcon();

        _viewModel.FeedbackRequested += OnViewModelFeedbackRequested;
        WindowChrome.PinToggled += pinned =>
            Feedback.Show(pinned ? "已置顶" : "已取消置顶", FeedbackTone.Normal);
        WindowChrome.CloseRequested += RequestCloseWindow;

        AddHandler(DragDrop.DragEnterEvent, OnDragEnter);
        AddHandler(DragDrop.DragLeaveEvent, OnDragLeave);
        AddHandler(DragDrop.DropEvent, OnDrop);
        QrPopover.Opened += (_, _) => QrPopoverTrigger.Classes.Set("active", true);
        QrPopover.Closed += (_, _) => QrPopoverTrigger.Classes.Set("active", false);
        Closing += OnWindowClosing;
        Closed += OnWindowClosed;
    }

    public async Task PrepareAndStartAsync()
    {
        if (_viewModel is not null)
        {
            await _viewModel.EnsureStartedAsync();
        }
    }

    public void ForceClose()
    {
        if (_isClosed) return;
        _allowClose = true;
        QrPopover.IsOpen = false;
        Close();
    }

    private void RequestCloseWindow()
    {
        if (_isClosed) return;
        Close();
    }

    private void OnWindowClosing(object? sender, WindowClosingEventArgs e)
    {
        QrPopover.IsOpen = false;
        if (_allowClose || e.CloseReason is WindowCloseReason.OSShutdown or WindowCloseReason.ApplicationShutdown)
        {
            _viewModel?.SetWindowVisible(false);
            return;
        }

        if (!_closeLifecycleHandled && _viewModel is not null)
        {
            _closeLifecycleHandled = true;
            _viewModel.SetWindowVisible(false);
            _viewModel.HandleWindowCloseLifecycle(out var notice);
            if (!string.IsNullOrWhiteSpace(notice))
            {
                _onBackgroundContinueNotice?.Invoke(notice);
            }
        }
    }

    private void OnWindowClosed(object? sender, EventArgs e)
    {
        _isClosed = true;
        QrPopover.IsOpen = false;
        if (_viewModel is not null)
        {
            _viewModel.FeedbackRequested -= OnViewModelFeedbackRequested;
            _viewModel.SetWindowVisible(false);
        }

        DataContext = null;
    }

    private void OnViewModelFeedbackRequested(string msg, FeedbackTone tone) =>
        Feedback.Show(msg, tone);

    private void OnToggleQrPopoverClick(object? sender, RoutedEventArgs e)
    {
        QrPopover.IsOpen = !QrPopover.IsOpen;
    }

    private async void OnPickReceiveDirectoryClick(object? sender, RoutedEventArgs e)
    {
        try
        {
            var folders = await StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions
            {
                Title = "选择接收目录",
                AllowMultiple = false
            });

            var local = folders.Count > 0 ? folders[0].TryGetLocalPath() : null;
            if (!string.IsNullOrWhiteSpace(local))
            {
                _viewModel?.SetReceiveDirectory(local);
            }
        }
        catch (Exception ex)
        {
            Feedback.Show($"无法选择目录：{ex.Message}", FeedbackTone.Danger);
        }
    }

    private async void OnPickFilesToSendClick(object? sender, RoutedEventArgs e)
    {
        try
        {
            var files = await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
            {
                Title = "选择要发送的文件",
                AllowMultiple = true
            });

            var paths = files
                .Select(f => f.TryGetLocalPath())
                .Where(p => !string.IsNullOrWhiteSpace(p))
                .Cast<string>()
                .ToList();

            _viewModel?.EnqueuePaths(paths);
        }
        catch (Exception ex)
        {
            Feedback.Show($"无法选择文件：{ex.Message}", FeedbackTone.Danger);
        }
    }

    private async void OnPickFolderToSendClick(object? sender, RoutedEventArgs e)
    {
        try
        {
            var folders = await StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions
            {
                Title = "选择要发送的文件夹",
                AllowMultiple = false
            });

            var local = folders.Count > 0 ? folders[0].TryGetLocalPath() : null;
            if (!string.IsNullOrWhiteSpace(local))
            {
                _viewModel?.EnqueuePaths([local]);
            }
        }
        catch (Exception ex)
        {
            Feedback.Show($"无法选择文件夹：{ex.Message}", FeedbackTone.Danger);
        }
    }

    private void OnCancelRowClick(object? sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: string id })
        {
            _viewModel?.CancelTransferCommand.Execute(id);
        }
    }

    private void OnOpenRowFolderClick(object? sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: string path })
        {
            _viewModel?.OpenTransferFolderCommand.Execute(path);
        }
    }

    private void OnDragEnter(object? sender, DragEventArgs e)
    {
        if (e.DataTransfer.Contains(DataFormat.File))
        {
            e.DragEffects = DragDropEffects.Copy;
            DragOverlay.IsVisible = true;
        }
    }

    private void OnDragLeave(object? sender, DragEventArgs e)
    {
        DragOverlay.IsVisible = false;
    }

    private void OnDrop(object? sender, DragEventArgs e)
    {
        DragOverlay.IsVisible = false;
        var items = e.DataTransfer.TryGetFiles();
        if (items is null) return;

        var paths = items
            .Select(i => i.TryGetLocalPath())
            .Where(p => !string.IsNullOrWhiteSpace(p))
            .Cast<string>()
            .ToList();

        _viewModel?.EnqueuePaths(paths);
    }
}
