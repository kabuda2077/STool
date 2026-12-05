namespace STool.Core.Lan;

public enum LanTransferDirection
{
    Send,
    Receive
}

public enum LanTransferStatus
{
    Waiting,
    Active,
    Completed,
    Cancelled,
    Failed
}

public sealed record LanTransferFileEntryDto(int Index, string RelativePath, long SizeBytes);

public sealed record LanTransferSnapshot(
    string Id,
    LanTransferDirection Direction,
    LanTransferStatus Status,
    string DisplayName,
    bool IsBundle,
    int FileCount,
    long TotalBytes,
    long TransferredBytes,
    double BytesPerSecond,
    string? SavedPath,
    string? ErrorMessage,
    DateTimeOffset CreatedAtUtc,
    DateTimeOffset? CompletedAtUtc,
    IReadOnlyList<LanTransferFileEntryDto> Files)
{
    public double ProgressRatio => TotalBytes <= 0 ? 0 : Math.Clamp((double)TransferredBytes / TotalBytes, 0, 1);
}

public sealed record LanServerStateSnapshot(
    bool IsRunning,
    bool StartFailed,
    string? StartErrorMessage,
    string BoundIp,
    int Port,
    string PairCode,
    string PairUrl,
    int ConnectedDevices,
    int RememberedDevices,
    IReadOnlyList<LanTransferSnapshot> ActiveTransfers,
    IReadOnlyList<LanTransferSnapshot> WaitingTransfers,
    IReadOnlyList<LanTransferSnapshot> HistoryTransfers);
