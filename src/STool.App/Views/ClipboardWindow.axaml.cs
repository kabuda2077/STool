using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.VisualTree;
using STool.App.DesignSystem.Controls;
using STool.App.Services;
using STool.App.ViewModels;

namespace STool.App.Views;

public partial class ClipboardWindow : Window
{
    private readonly ClipboardViewModel? _viewModel;
    private ImageQuickLookWindow? _quickLookWindow;
    private bool _isClosed;

    public ClipboardWindow()
    {
        InitializeComponent();
    }

    public ClipboardWindow(ClipboardViewModel viewModel) : this()
    {
        _viewModel = viewModel;
        DataContext = viewModel;
        Icon = AppIconFactory.CreateAppIcon();

        _viewModel.FeedbackRequested += OnViewModelFeedbackRequested;
        _viewModel.CloseWindowRequested += CloseWindow;
        _viewModel.QuickLookRequested += OpenQuickLookWindow;

        WindowChrome.PinToggled += pinned =>
            Feedback.Show(pinned ? "已置顶" : "已取消置顶", FeedbackTone.Normal);
        WindowChrome.CloseRequested += CloseWindow;

        AddHandler(KeyDownEvent, OnWindowTunnelKeyDown, RoutingStrategies.Tunnel);
        AddHandler(TextInputEvent, OnWindowTextInput, RoutingStrategies.Bubble);
        Closing += OnWindowClosing;
        Closed += OnWindowClosed;
    }

    public void FocusSearch()
    {
        SearchBox.Focus();
        SearchBox.SelectAll();
    }

    public void PrepareAndFocusSearch()
    {
        _viewModel?.RefreshList();
        FocusSearch();
    }

    public void ForceClose()
    {
        CloseQuickLook();
        CloseWindow();
    }

    private void CloseWindow()
    {
        if (_isClosed) return;
        CloseQuickLook();
        Close();
    }

    private void OnWindowClosing(object? sender, WindowClosingEventArgs e)
    {
        CloseQuickLook();
    }

    private void OnWindowClosed(object? sender, EventArgs e)
    {
        _isClosed = true;
        CloseQuickLook();
        if (_viewModel is not null)
        {
            _viewModel.FeedbackRequested -= OnViewModelFeedbackRequested;
            _viewModel.CloseWindowRequested -= CloseWindow;
            _viewModel.QuickLookRequested -= OpenQuickLookWindow;
        }

        DataContext = null;
    }

    private void OnViewModelFeedbackRequested(string msg, FeedbackTone tone) =>
        Feedback.Show(msg, tone);

    private void CloseQuickLook()
    {
        if (_quickLookWindow is not null)
        {
            var win = _quickLookWindow;
            _quickLookWindow = null;
            win.Close();
        }
    }

    private void OpenQuickLookWindow(ClipboardItemViewModel item)
    {
        CloseQuickLook();
        if (string.IsNullOrEmpty(item.FullImagePath) || !File.Exists(item.FullImagePath)) return;

        var win = new ImageQuickLookWindow(
            item.FullImagePath,
            item.Record.ImageWidth,
            item.Record.ImageHeight,
            item.Record.ByteSize,
            async () =>
            {
                if (_viewModel is not null)
                {
                    await _viewModel.CopyItemAsync(item, closeAfterCopy: false);
                }
            });
        win.Closed += (_, _) =>
        {
            if (_quickLookWindow == win) _quickLookWindow = null;
        };
        _quickLookWindow = win;
        WindowPresentationHelper.PresentSmoothly(win);
    }

    private void OnWindowTunnelKeyDown(object? sender, KeyEventArgs e)
    {
        if (_viewModel is null) return;

        if (e.Key == Key.Escape)
        {
            e.Handled = true;
            // DESIGN.md §5.3 Esc cascade: Quick-Look -> Clear Search -> Close Window
            if (_quickLookWindow is not null)
            {
                CloseQuickLook();
            }
            else if (!string.IsNullOrEmpty(_viewModel.SearchText))
            {
                _viewModel.SearchText = string.Empty;
                SearchBox.Focus();
            }
            else
            {
                CloseWindow();
            }

            return;
        }

        if (e.Key == Key.Down)
        {
            if (_viewModel.Items.Count > 0)
            {
                e.Handled = true;
                var currentIdx = _viewModel.SelectedItem is null ? -1 : _viewModel.Items.IndexOf(_viewModel.SelectedItem);
                var nextIdx = Math.Min(_viewModel.Items.Count - 1, currentIdx + 1);
                _viewModel.SelectedItem = _viewModel.Items[nextIdx];
                HistoryList.ScrollIntoView(_viewModel.SelectedItem);
            }

            return;
        }

        if (e.Key == Key.Up)
        {
            if (_viewModel.Items.Count > 0)
            {
                e.Handled = true;
                var currentIdx = _viewModel.SelectedItem is null ? _viewModel.Items.Count : _viewModel.Items.IndexOf(_viewModel.SelectedItem);
                var prevIdx = Math.Max(0, currentIdx - 1);
                _viewModel.SelectedItem = _viewModel.Items[prevIdx];
                HistoryList.ScrollIntoView(_viewModel.SelectedItem);
            }

            return;
        }

        if (e.Key == Key.Enter)
        {
            var target = _viewModel.SelectedItem
                         ?? (!string.IsNullOrWhiteSpace(_viewModel.SearchText) ? _viewModel.Items.FirstOrDefault() : null);
            if (target is not null)
            {
                e.Handled = true;
                _ = _viewModel.CopyItemAsync(target, closeAfterCopy: true);
            }

            return;
        }

        if (e.Key == Key.Space && !SearchBox.IsFocused && _viewModel.SelectedItem is { IsImage: true } imgItem)
        {
            e.Handled = true;
            _viewModel.OpenQuickLook(imgItem);
        }
    }

    private void OnWindowTextInput(object? sender, TextInputEventArgs e)
    {
        // Instant type-to-search: typing anywhere outside SearchBox routes straight to SearchBox!
        if (SearchBox.IsFocused || string.IsNullOrEmpty(e.Text) || char.IsControl(e.Text[0]))
        {
            return;
        }

        if (_viewModel is null) return;
        SearchBox.Focus();
        _viewModel.SearchText += e.Text;
        SearchBox.CaretIndex = _viewModel.SearchText.Length;
        e.Handled = true;
    }

    private void OnRowPointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (!e.GetCurrentPoint(this).Properties.IsLeftButtonPressed) return;
        if (IsInsideActionButton(e.Source as Visual, sender as Visual)) return;

        if (sender is Control { DataContext: ClipboardItemViewModel item } && _viewModel is not null)
        {
            _viewModel.SelectedItem = item;
            if (e.ClickCount == 1)
            {
                _ = CopySafelyAsync(item, closeAfterCopy: false);
            }
        }
    }

    private void OnRowDoubleTapped(object? sender, TappedEventArgs e)
    {
        if (IsInsideActionButton(e.Source as Visual, sender as Visual)) return;

        if (sender is Control { DataContext: ClipboardItemViewModel item } && _viewModel is not null)
        {
            _ = CopySafelyAsync(item, closeAfterCopy: true);
        }
    }

    private async Task CopySafelyAsync(ClipboardItemViewModel item, bool closeAfterCopy)
    {
        if (_viewModel is null) return;
        try
        {
            await _viewModel.CopyItemAsync(item, closeAfterCopy);
        }
        catch
        {
            Feedback.Show("复制失败，请重试", FeedbackTone.Danger);
        }
    }

    private void OnImageThumbClick(object? sender, RoutedEventArgs e)
    {
        e.Handled = true;
        if (sender is Control { DataContext: ClipboardItemViewModel item } && _viewModel is not null)
        {
            _viewModel.OpenQuickLook(item);
        }
    }

    private void OnRowDeleteClick(object? sender, RoutedEventArgs e)
    {
        e.Handled = true;
        if (sender is Control { DataContext: ClipboardItemViewModel item } && _viewModel is not null)
        {
            _viewModel.DeleteItemCommand.Execute(item);
        }
    }

    private void OnRowStarClick(object? sender, RoutedEventArgs e)
    {
        e.Handled = true;
        if (sender is Control { DataContext: ClipboardItemViewModel item } && _viewModel is not null)
        {
            _viewModel.ToggleFavoriteCommand.Execute(item);
        }
    }

    private static bool IsInsideActionButton(Visual? source, Visual? rowRoot)
    {
        var cur = source;
        while (cur is not null && cur != rowRoot)
        {
            if (cur is Button) return true;
            cur = cur.GetVisualParent();
        }

        return false;
    }
}
