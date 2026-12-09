using System.Collections.ObjectModel;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using STool.App.DesignSystem.Controls;
using STool.App.Services;
using STool.Core.Clipboard;
using STool.Core.Configuration;
using STool.Platform.Windows.Clipboard;

namespace STool.App.ViewModels;

public sealed partial class ClipboardViewModel : ObservableObject, IDisposable
{
    private readonly ClipboardRepository _repository;
    private readonly WindowsClipboardService _clipboardService;
    private readonly ConfigStore _configStore;
    private readonly ClipboardThumbnailCache _thumbnailCache;
    private readonly Action<AppConfig> _configChangedHandler;
    private readonly DispatcherTimer _searchDebounceTimer;
    private CancellationTokenSource? _refreshCts;
    private bool _disposed;

    public event Action<string, FeedbackTone>? FeedbackRequested;
    public event Action? CloseWindowRequested;
    public event Action<ClipboardItemViewModel>? QuickLookRequested;

    public ClipboardViewModel(
        ClipboardRepository repository,
        WindowsClipboardService clipboardService,
        ConfigStore configStore,
        ClipboardThumbnailCache thumbnailCache)
    {
        _repository = repository;
        _clipboardService = clipboardService;
        _configStore = configStore;
        _thumbnailCache = thumbnailCache;

        FilterTabs = ["全部", "文本", "图片", "文件", "收藏"];
        _isRecordingPaused = !_configStore.Current.Clipboard.Enabled;

        _searchDebounceTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(120) };
        _searchDebounceTimer.Tick += (_, _) =>
        {
            _searchDebounceTimer.Stop();
            if (!_disposed) RefreshList();
        };

        _configChangedHandler = cfg => Dispatcher.UIThread.Post(() =>
        {
            if (!_disposed)
            {
                IsRecordingPaused = !cfg.Clipboard.Enabled;
            }
        });
        _configStore.ConfigChanged += _configChangedHandler;
        // Defer initial SQLite query & thumbnail decoding until ClipboardWindow is actually opened.
    }

    public IReadOnlyList<string> FilterTabs { get; }
    public ObservableCollection<ClipboardItemViewModel> Items { get; } = [];

    [ObservableProperty] private int _selectedFilterIndex;
    [ObservableProperty] private string _searchText = string.Empty;
    [ObservableProperty] private ClipboardItemViewModel? _selectedItem;
    [ObservableProperty] private int _totalCount;
    [ObservableProperty] private bool _isRecordingPaused;

    public bool IsCorrupted => _repository.IsDisabledDueToCorruption;
    public string CorruptionMessage => _repository.CorruptionWarning ?? "剪贴板数据库异常";
    public bool HasSearchText => !string.IsNullOrEmpty(SearchText);
    public bool HasItems => !IsCorrupted && Items.Count > 0;
    public bool ShowEmptyState => !IsCorrupted && Items.Count == 0;
    public bool ShowClearFilterButton => ShowEmptyState && (HasSearchText || SelectedFilterIndex > 0);
    public string CountText => $"共 {TotalCount} 条";
    public string PauseToggleText => IsRecordingPaused ? "恢复记录" : "暂停记录";

    public string EmptyStateText
    {
        get
        {
            if (HasSearchText) return "未找到匹配记录";
            return (ClipboardFilterKind)SelectedFilterIndex switch
            {
                ClipboardFilterKind.Favorites => "暂无收藏记录",
                ClipboardFilterKind.Image => "暂无图片记录",
                ClipboardFilterKind.Files => "暂无文件记录",
                ClipboardFilterKind.Text => "暂无文本记录",
                _ => "暂无剪贴板记录"
            };
        }
    }

    partial void OnSelectedFilterIndexChanged(int value) => RefreshList();

    partial void OnSearchTextChanged(string value)
    {
        OnPropertyChanged(nameof(HasSearchText));
        if (string.IsNullOrEmpty(value))
        {
            _searchDebounceTimer.Stop();
            RefreshList();
            return;
        }

        _searchDebounceTimer.Stop();
        _searchDebounceTimer.Start();
    }

    partial void OnIsRecordingPausedChanged(bool value) => OnPropertyChanged(nameof(PauseToggleText));

    partial void OnTotalCountChanged(int value) => OnPropertyChanged(nameof(CountText));

    public void RefreshList()
    {
        _refreshCts?.Cancel();
        _refreshCts?.Dispose();
        _refreshCts = new CancellationTokenSource();
        var loadToken = _refreshCts.Token;

        OnPropertyChanged(nameof(IsCorrupted));
        OnPropertyChanged(nameof(CorruptionMessage));

        if (IsCorrupted)
        {
            Items.Clear();
            TotalCount = 0;
            NotifyEmptyStates();
            return;
        }

        var prevSelectedId = SelectedItem?.Id;
        var filter = (ClipboardFilterKind)SelectedFilterIndex;
        var records = _repository.Query(filter, SearchText, limit: 200);
        TotalCount = _repository.GetTotalCount();

        Items.Clear();
        foreach (var rec in records)
        {
            var imgPath = rec.Kind == ClipboardItemKind.Image ? _repository.GetFullImagePath(rec) : null;
            Items.Add(new ClipboardItemViewModel(rec, imgPath, _thumbnailCache, loadToken));
        }

        SelectedItem = prevSelectedId.HasValue
            ? Items.FirstOrDefault(i => i.Id == prevSelectedId.Value)
            : null;

        NotifyEmptyStates();
    }

    public async Task CopyItemAsync(ClipboardItemViewModel item, bool closeAfterCopy)
    {
        var ok = false;
        try
        {
            switch (item.Kind)
            {
                case ClipboardItemKind.Text:
                    ok = await _clipboardService.WriteTextAsync(item.Record.TextContent);
                    break;
                case ClipboardItemKind.Image:
                    if (!string.IsNullOrEmpty(item.FullImagePath) && File.Exists(item.FullImagePath))
                    {
                        var bytes = await File.ReadAllBytesAsync(item.FullImagePath);
                        ok = await _clipboardService.WriteImagePngAsync(bytes);
                    }
                    break;
                case ClipboardItemKind.Files:
                    ok = await _clipboardService.WriteFilesAsync(item.Record.FilePaths);
                    break;
            }
        }
        catch
        {
            ok = false;
        }

        if (!ok)
        {
            var err = item.Kind == ClipboardItemKind.Files
                ? "文件不存在或剪贴板被占用"
                : "剪贴板被占用，复制失败";
            FeedbackRequested?.Invoke(err, FeedbackTone.Danger);
            return;
        }

        if (closeAfterCopy)
        {
            CloseWindowRequested?.Invoke();
        }
        else
        {
            FeedbackRequested?.Invoke("已复制", FeedbackTone.Normal);
        }
    }

    public void OpenQuickLook(ClipboardItemViewModel item)
    {
        if (item.IsImage && !string.IsNullOrEmpty(item.FullImagePath) && File.Exists(item.FullImagePath))
        {
            QuickLookRequested?.Invoke(item);
        }
    }

    [RelayCommand]
    private void ToggleFavorite(ClipboardItemViewModel item)
    {
        var next = !item.IsFavorite;
        if (_repository.SetFavorite(item.Id, next))
        {
            item.IsFavorite = next;
            if ((ClipboardFilterKind)SelectedFilterIndex == ClipboardFilterKind.Favorites && !next)
            {
                Items.Remove(item);
                NotifyEmptyStates();
            }
        }
    }

    [RelayCommand]
    private void DeleteItem(ClipboardItemViewModel item)
    {
        if (_repository.Delete(item.Id))
        {
            _thumbnailCache.Remove(item.FullImagePath);
            Items.Remove(item);
            TotalCount = _repository.GetTotalCount();
            NotifyEmptyStates();
        }
    }

    [RelayCommand]
    private void TogglePauseRecording()
    {
        try
        {
            var updated = _configStore.Update(cfg => cfg.Clipboard.Enabled = !cfg.Clipboard.Enabled);
            IsRecordingPaused = !updated.Clipboard.Enabled;
            FeedbackRequested?.Invoke(
                IsRecordingPaused ? "已暂停记录" : "已恢复记录",
                IsRecordingPaused ? FeedbackTone.Warning : FeedbackTone.Normal);
        }
        catch (Exception ex)
        {
            FeedbackRequested?.Invoke($"保存设置失败：{ex.Message}", FeedbackTone.Danger);
        }
    }

    [RelayCommand]
    private void ClearNonFavorites()
    {
        var removed = _repository.ClearNonFavorites();
        _ = Task.Run(_thumbnailCache.PruneMissingFiles);
        RefreshList();
        FeedbackRequested?.Invoke(
            removed > 0 ? $"已清空 {removed} 条" : "无可清空记录",
            FeedbackTone.Normal);
    }

    [RelayCommand]
    private void ClearFilters()
    {
        SearchText = string.Empty;
        SelectedFilterIndex = 0;
    }

    [RelayCommand]
    private void ClearSearch() => SearchText = string.Empty;

    private void NotifyEmptyStates()
    {
        OnPropertyChanged(nameof(HasItems));
        OnPropertyChanged(nameof(ShowEmptyState));
        OnPropertyChanged(nameof(ShowClearFilterButton));
        OnPropertyChanged(nameof(EmptyStateText));
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _searchDebounceTimer.Stop();
        _configStore.ConfigChanged -= _configChangedHandler;
        _refreshCts?.Cancel();
        _refreshCts?.Dispose();
        _refreshCts = null;
    }
}
