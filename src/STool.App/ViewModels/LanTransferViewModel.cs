using System.Collections.ObjectModel;
using Avalonia.Media;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using STool.App.DesignSystem.Controls;
using STool.Core.Configuration;
using STool.Core.Lan;
using STool.Platform.Windows;

namespace STool.App.ViewModels;

public sealed class LanTransferRowViewModel
{
    private static readonly IBrush AccentSoft = new SolidColorBrush(Color.Parse("#EDF5FD"));
    private static readonly IBrush AccentText = new SolidColorBrush(Color.Parse("#0055AD"));
    private static readonly IBrush WarningSoft = new SolidColorBrush(Color.Parse("#FFFBEB"));
    private static readonly IBrush WarningText = new SolidColorBrush(Color.Parse("#B45309"));
    private static readonly IBrush SuccessSoft = new SolidColorBrush(Color.Parse("#ECFDF3"));
    private static readonly IBrush SuccessText = new SolidColorBrush(Color.Parse("#15803D"));
    private static readonly IBrush DangerSoft = new SolidColorBrush(Color.Parse("#FEF2F2"));
    private static readonly IBrush DangerText = new SolidColorBrush(Color.Parse("#C9372C"));
    private static readonly IBrush NeutralSoft = new SolidColorBrush(Color.Parse("#EFEFF3"));
    private static readonly IBrush NeutralText = new SolidColorBrush(Color.Parse("#666672"));

    public LanTransferRowViewModel(LanTransferSnapshot snap, bool isPhoneConnected, bool showTopDivider = false)
    {
        Snapshot = snap;
        Id = snap.Id;
        DisplayName = snap.DisplayName;
        SavedPath = snap.SavedPath;
        ShowTopDivider = showTopDivider;
        ProgressPercent = snap.ProgressRatio * 100.0;
        IsActive = snap.Status == LanTransferStatus.Active;
        IsWaiting = snap.Status == LanTransferStatus.Waiting;
        IsHistory = snap.Status is LanTransferStatus.Completed or LanTransferStatus.Cancelled or LanTransferStatus.Failed;
        CanCancel = IsActive || IsWaiting;
        CanOpenFolder = IsHistory && snap.Status == LanTransferStatus.Completed && !string.IsNullOrEmpty(snap.SavedPath);

        (BadgeText, BadgeBg, BadgeFg) = snap.Status switch
        {
            LanTransferStatus.Active => snap.Direction == LanTransferDirection.Send
                ? ("发送中", AccentSoft, AccentText)
                : ("接收中", AccentSoft, AccentText),
            LanTransferStatus.Waiting => ("待接收", WarningSoft, WarningText),
            LanTransferStatus.Completed => snap.Direction == LanTransferDirection.Send
                ? ("已发送", SuccessSoft, SuccessText)
                : ("已接收", SuccessSoft, SuccessText),
            LanTransferStatus.Cancelled => ("已取消", NeutralSoft, NeutralText),
            LanTransferStatus.Failed => ("失败", DangerSoft, DangerText),
            _ => ("", NeutralSoft, NeutralText)
        };

        MetaText = BuildMeta(snap, isPhoneConnected);
    }

    public LanTransferSnapshot Snapshot { get; }
    public string Id { get; }
    public string DisplayName { get; }
    public string? SavedPath { get; }
    public bool ShowTopDivider { get; }
    public double ProgressPercent { get; }
    public bool IsActive { get; }
    public bool IsWaiting { get; }
    public bool IsHistory { get; }
    public bool CanCancel { get; }
    public bool CanOpenFolder { get; }
    public string BadgeText { get; }
    public IBrush BadgeBg { get; }
    public IBrush BadgeFg { get; }
    public string MetaText { get; }

    private static string BuildMeta(LanTransferSnapshot s, bool phoneConnected)
    {
        if (s.Status == LanTransferStatus.Active)
        {
            var pct = (int)Math.Round(s.ProgressRatio * 100);
            var spd = s.BytesPerSecond > 0 ? $" · {ClipboardItemViewModel.FormatBytes((long)s.BytesPerSecond)}/s" : string.Empty;
            return $"{ClipboardItemViewModel.FormatBytes(s.TransferredBytes)} / {ClipboardItemViewModel.FormatBytes(s.TotalBytes)} ({pct}%){spd}";
        }

        if (s.Status == LanTransferStatus.Waiting)
        {
            var suffix = phoneConnected ? "等待手机下载" : "等待手机扫码";
            return $"{ClipboardItemViewModel.FormatBytes(s.TotalBytes)} · {suffix}";
        }

        var time = (s.CompletedAtUtc ?? s.CreatedAtUtc).ToLocalTime().ToString("HH:mm", System.Globalization.CultureInfo.InvariantCulture);
        return $"{ClipboardItemViewModel.FormatBytes(s.TotalBytes)} · {time}";
    }
}

public sealed partial class LanTransferViewModel : ObservableObject
{
    private static readonly IBrush SuccessSoft = new SolidColorBrush(Color.Parse("#ECFDF3"));
    private static readonly IBrush SuccessBrush = new SolidColorBrush(Color.Parse("#15803D"));
    private static readonly IBrush WarningSoft = new SolidColorBrush(Color.Parse("#FFFBEB"));
    private static readonly IBrush WarningBrush = new SolidColorBrush(Color.Parse("#B45309"));
    private static readonly IBrush DangerSoft = new SolidColorBrush(Color.Parse("#FEF2F2"));
    private static readonly IBrush DangerBrush = new SolidColorBrush(Color.Parse("#C9372C"));

    private readonly LanTransferServer _server;
    private readonly ConfigStore _configStore;
    private readonly Func<string, Task<bool>> _copyTextAction;
    private bool _isWindowVisible;

    public event Action<string, FeedbackTone>? FeedbackRequested;

    public LanTransferViewModel(
        LanTransferServer server,
        ConfigStore configStore,
        Func<string, Task<bool>> copyTextAction)
    {
        _server = server;
        _configStore = configStore;
        _copyTextAction = copyTextAction;

        _server.StateChanged += snap =>
        {
            if (!_isWindowVisible) return;
            Dispatcher.UIThread.Post(() =>
            {
                if (_isWindowVisible) ApplySnapshot(snap);
            });
        };
        RefreshReceiveDirectoryDisplay();
        ApplySnapshot(_server.GetSnapshot());
    }

    public void SetWindowVisible(bool visible)
    {
        _isWindowVisible = visible;
        if (visible)
        {
            ApplySnapshot(_server.GetSnapshot());
        }
    }

    public ObservableCollection<LanTransferRowViewModel> WaitingRows { get; } = [];
    public ObservableCollection<LanTransferRowViewModel> UnifiedQueueRows { get; } = [];

    [ObservableProperty] private bool _isStartFailed;
    [ObservableProperty] private string _startErrorMessage = string.Empty;
    [ObservableProperty] private bool _isPhoneOnline;
    [ObservableProperty] private string _pairCodeDisplay = "000 000";
    [ObservableProperty] private string _pairUrl = string.Empty;
    [ObservableProperty] private string _ipAddressDisplay = string.Empty;
    [ObservableProperty] private int _rememberedDevices;
    [ObservableProperty] private string _receiveDirectoryFull = string.Empty;
    [ObservableProperty] private string _receiveDirectoryShort = string.Empty;

    public bool ShowActionBar => !IsStartFailed;
    public bool ShowToolbarQrButton => !IsStartFailed && IsPhoneOnline;
    public bool ShowWaitingEmptyState => !IsStartFailed && !IsPhoneOnline && WaitingRows.Count == 0;
    public bool ShowWaitingWithQueueState => !IsStartFailed && !IsPhoneOnline && WaitingRows.Count > 0;
    public bool ShowConnectedState => !IsStartFailed && IsPhoneOnline;
    public bool ShowConnectedEmptyHint => ShowConnectedState && UnifiedQueueRows.Count == 0;
    public bool ShowRememberedFooter => RememberedDevices >= 1;
    public string RememberedDevicesText => $"已记住 {RememberedDevices} 台设备";

    public string StatusBadgeText => IsStartFailed ? "启动失败" : IsPhoneOnline ? "手机在线" : "等待扫码";
    public IBrush StatusBadgeBg => IsStartFailed ? DangerSoft : IsPhoneOnline ? SuccessSoft : WarningSoft;
    public IBrush StatusBadgeFg => IsStartFailed ? DangerBrush : IsPhoneOnline ? SuccessBrush : WarningBrush;

    public async Task EnsureStartedAsync()
    {
        _server.CancelBackgroundAutoStop();
        RefreshReceiveDirectoryDisplay();
        if (!_server.IsRunning)
        {
            await _server.StartAsync();
        }
        else
        {
            ApplySnapshot(_server.GetSnapshot());
        }
    }

    public bool HandleWindowCloseLifecycle(out string? backgroundNotice)
    {
        backgroundNotice = null;

        if (_server.HasActiveTransfers)
        {
            // DESIGN.md §5.4: Active transfer -> hide window, continue in background, auto-stop when done.
            _server.RequestStopWhenActiveTransfersComplete();
            backgroundNotice = "已在后台继续传输";
            return true;
        }

        if (_server.HasWaitingTransfers)
        {
            // DESIGN.md §5.4: Only queued unsent waiting items -> clear waiting queue & stop immediately.
            _server.ClearWaitingQueue();
        }

        _ = _server.StopAsync();
        return true;
    }

    public void EnqueuePaths(IReadOnlyList<string> paths)
    {
        if (paths.Count == 0) return;
        var (added, err) = _server.EnqueueSendPaths(paths);
        if (!added)
        {
            FeedbackRequested?.Invoke(err ?? "未能添加待发文件", FeedbackTone.Warning);
        }
    }

    public void SetReceiveDirectory(string folderPath)
    {
        if (string.IsNullOrWhiteSpace(folderPath)) return;
        try
        {
            _configStore.Update(cfg => cfg.Lan.ReceiveDirectory = folderPath);
            RefreshReceiveDirectoryDisplay();
            FeedbackRequested?.Invoke("已更新接收目录", FeedbackTone.Normal);
        }
        catch (Exception ex)
        {
            FeedbackRequested?.Invoke($"更新接收目录失败：{ex.Message}", FeedbackTone.Danger);
        }
    }

    [RelayCommand]
    private void RefreshPairCode()
    {
        _server.RefreshPairCode();
        FeedbackRequested?.Invoke("已刷新配对码", FeedbackTone.Normal);
    }

    [RelayCommand]
    private async Task CopyLanAddressAsync()
    {
        if (string.IsNullOrWhiteSpace(IpAddressDisplay)) return;
        var url = $"http://{IpAddressDisplay}";
        if (await _copyTextAction(url))
        {
            FeedbackRequested?.Invoke("已复制地址", FeedbackTone.Normal);
        }
    }

    [RelayCommand]
    private void RevokeRememberedDevices()
    {
        _server.RevokeRememberedDevices();
        FeedbackRequested?.Invoke("已吊销所有设备", FeedbackTone.Normal);
    }

    [RelayCommand]
    private async Task RetryStartWithNewPortAsync()
    {
        var ok = await _server.RetryWithAvailablePortAsync();
        if (ok)
        {
            FeedbackRequested?.Invoke($"已切换至端口 {_server.GetSnapshot().Port}", FeedbackTone.Normal);
        }
    }

    [RelayCommand]
    private void CancelTransfer(string transferId)
    {
        _server.CancelOrRemoveTransfer(transferId);
    }

    [RelayCommand]
    private void OpenTransferFolder(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return;
        var dir = Directory.Exists(path) ? path : Path.GetDirectoryName(path);
        if (string.IsNullOrWhiteSpace(dir) || !Directory.Exists(dir) || !WindowsShellHelper.OpenFolder(dir))
        {
            FeedbackRequested?.Invoke("目录不存在或无法打开", FeedbackTone.Warning);
        }
    }

    private void RefreshReceiveDirectoryDisplay()
    {
        var full = _server.GetReceiveDirectory();
        ReceiveDirectoryFull = full;

        var userProfile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        if (!string.IsNullOrEmpty(userProfile) &&
            full.StartsWith(userProfile, StringComparison.OrdinalIgnoreCase))
        {
            ReceiveDirectoryShort = full[userProfile.Length..].TrimStart(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        }
        else
        {
            ReceiveDirectoryShort = full;
        }
    }

    private void ApplySnapshot(LanServerStateSnapshot snap)
    {
        IsStartFailed = snap.StartFailed;
        StartErrorMessage = snap.StartErrorMessage ?? string.Empty;
        IsPhoneOnline = snap.IsRunning && !snap.StartFailed && snap.ConnectedDevices > 0;
        RememberedDevices = snap.RememberedDevices;
        PairUrl = snap.PairUrl;
        IpAddressDisplay = $"{snap.BoundIp}:{snap.Port}";
        PairCodeDisplay = snap.PairCode.Length == 6
            ? $"{snap.PairCode[..3]} {snap.PairCode[3..]}"
            : snap.PairCode;

        WaitingRows.Clear();
        for (var i = 0; i < snap.WaitingTransfers.Count; i++)
        {
            WaitingRows.Add(new LanTransferRowViewModel(snap.WaitingTransfers[i], IsPhoneOnline, showTopDivider: i > 0));
        }

        UnifiedQueueRows.Clear();
        var unifiedIdx = 0;
        foreach (var a in snap.ActiveTransfers) UnifiedQueueRows.Add(new LanTransferRowViewModel(a, IsPhoneOnline, showTopDivider: unifiedIdx++ > 0));
        foreach (var w in snap.WaitingTransfers) UnifiedQueueRows.Add(new LanTransferRowViewModel(w, IsPhoneOnline, showTopDivider: unifiedIdx++ > 0));
        foreach (var h in snap.HistoryTransfers) UnifiedQueueRows.Add(new LanTransferRowViewModel(h, IsPhoneOnline, showTopDivider: unifiedIdx++ > 0));

        OnPropertyChanged(nameof(ShowActionBar));
        OnPropertyChanged(nameof(ShowToolbarQrButton));
        OnPropertyChanged(nameof(ShowWaitingEmptyState));
        OnPropertyChanged(nameof(ShowWaitingWithQueueState));
        OnPropertyChanged(nameof(ShowConnectedState));
        OnPropertyChanged(nameof(ShowConnectedEmptyHint));
        OnPropertyChanged(nameof(ShowRememberedFooter));
        OnPropertyChanged(nameof(RememberedDevicesText));
        OnPropertyChanged(nameof(StatusBadgeText));
        OnPropertyChanged(nameof(StatusBadgeBg));
        OnPropertyChanged(nameof(StatusBadgeFg));
    }
}
