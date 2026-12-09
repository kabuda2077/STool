using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Threading.Channels;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;
using STool.Core.Configuration;
using STool.Core.Diagnostics;

namespace STool.Core.Lan;

/// <summary>
/// Embedded Kestrel Minimal API + SSE LAN transfer server (ARCHITECTURE.md §2.1 &amp; DESIGN.md §5.4):
/// - Zero UAC netsh urlacl dependency.
/// - Real-time SSE state pushes (no mobile polling).
/// - Single-file Range download with progress merge; multi-file/folder Store-mode streaming ZIP + per-file downloads.
/// - Non-2xx (499) on cancellation, Host/Origin/CSRF &amp; IP-bound session checks, path traversal &amp; symlink guards.
/// - Auto-stop after background active transfers finish.
/// </summary>
public sealed class LanTransferServer : IDisposable, IAsyncDisposable
{
    private const int MaxHistoryCount = 100;
    private const int MaxSseClients = 16;
    private const int MaxPairJsonBytes = 16 * 1024;
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase
    };

    private sealed class TransferRecord
    {
        public required string Id { get; init; }
        public required LanTransferDirection Direction { get; init; }
        public LanTransferStatus Status { get; set; }
        public required string DisplayName { get; init; }
        public required List<LanSendEntry> Entries { get; init; }
        public long TotalBytes { get; set; }
        public long TransferredBytes { get; set; }
        public double BytesPerSecond { get; set; }
        public string? SavedPath { get; set; }
        public string? ErrorMessage { get; set; }
        public DateTimeOffset CreatedAtUtc { get; init; } = DateTimeOffset.UtcNow;
        public DateTimeOffset? CompletedAtUtc { get; set; }
        public CancellationTokenSource? ActiveCts { get; set; }
        public long LastProgressTicks { get; set; }
        public long LastProgressBytes { get; set; }
        public int ActiveRangeRequests { get; set; }
        public CancellationTokenSource? GraceCts { get; set; }

        public LanTransferSnapshot ToSnapshot() => new(
            Id,
            Direction,
            Status,
            DisplayName,
            Entries.Count > 1,
            Entries.Count,
            TotalBytes,
            Math.Min(TotalBytes > 0 ? TotalBytes : TransferredBytes, TransferredBytes),
            BytesPerSecond,
            SavedPath,
            ErrorMessage,
            CreatedAtUtc,
            CompletedAtUtc,
            Entries.Select((e, idx) => new LanTransferFileEntryDto(idx, e.RelativeArchivePath, e.SizeBytes)).ToList());
    }

    private readonly PortablePaths _paths;
    private readonly ConfigStore _configStore;
    private readonly DiagnosticLogger _logger;
    private readonly LanSecurityManager _security;
    private readonly object _stateLock = new();
    private readonly object _fileCommitLock = new();
    private readonly SemaphoreSlim _lifecycleLock = new(1, 1);

    private readonly List<TransferRecord> _transfers = [];
    private readonly ConcurrentDictionary<Guid, Channel<string>> _sseClients = new();

    private WebApplication? _app;
    private string _boundIp = "127.0.0.1";
    private int _port = 17654;
    private bool _startFailed;
    private string? _startError;
    private bool _stopWhenActiveComplete;
    private volatile bool _disposed;

    public event Action<LanServerStateSnapshot>? StateChanged;
    public event Action? BackgroundTransfersFinishedAndStopped;

    public LanTransferServer(
        PortablePaths paths,
        ConfigStore configStore,
        DiagnosticLogger logger)
    {
        _paths = paths;
        _configStore = configStore;
        _logger = logger;
        _security = new LanSecurityManager(paths);
    }

    public bool IsRunning => _app is not null;

    public bool HasActiveTransfers
    {
        get { lock (_stateLock) return _transfers.Any(t => t.Status == LanTransferStatus.Active); }
    }

    public bool HasWaitingTransfers
    {
        get { lock (_stateLock) return _transfers.Any(t => t.Status == LanTransferStatus.Waiting); }
    }

    public string GetReceiveDirectory()
    {
        var configured = _configStore.Current.Lan.ReceiveDirectory;
        if (!string.IsNullOrWhiteSpace(configured))
        {
            return configured;
        }

        var downloads = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
            "Downloads",
            "STool");
        return downloads;
    }

    public async Task<bool> StartAsync(int? overridePort = null, CancellationToken cancellationToken = default)
    {
        if (_disposed) return false;

        await _lifecycleLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (_disposed) return false;

            if (_app is not null)
            {
                lock (_stateLock) _stopWhenActiveComplete = false;
                BroadcastState();
                return true;
            }

            lock (_stateLock) _stopWhenActiveComplete = false;
            _boundIp = LanNetworkHelper.GetBestLanIpv4Address();
            _port = overridePort ?? _configStore.Current.Lan.PreferredPort;
            if (_port is < 1024 or > 65535) _port = 17654;

            WebApplication? app = null;
            try
            {
                var builder = WebApplication.CreateSlimBuilder();
                builder.Logging.ClearProviders();
                builder.WebHost.UseKestrel(k =>
                {
                    k.Limits.MaxRequestBodySize = null;
                    k.Listen(IPAddress.Any, _port);
                });

                app = builder.Build();
                MapRoutes(app);

                await app.StartAsync(cancellationToken).ConfigureAwait(false);
                lock (_stateLock)
                {
                    _app = app;
                    _startFailed = false;
                    _startError = null;
                }

                BroadcastState();
                return true;
            }
            catch (Exception ex)
            {
                if (app is not null)
                {
                    try { await app.DisposeAsync().ConfigureAwait(false); } catch { }
                }

                _logger.Error("LanServer", $"Failed to start Kestrel on port {_port}", ex);
                lock (_stateLock)
                {
                    _startFailed = true;
                    _startError = ex is IOException || ex.InnerException is System.Net.Sockets.SocketException
                        ? $"端口 {_port} 已被占用"
                        : $"服务启动失败（端口 {_port}）";
                }

                BroadcastState();
                return false;
            }
        }
        finally
        {
            _lifecycleLock.Release();
        }
    }

    public async Task<bool> RetryWithAvailablePortAsync(CancellationToken cancellationToken = default)
    {
        await StopAsync().ConfigureAwait(false);
        var nextPort = LanNetworkHelper.FindAvailablePort(_port + 1);
        _configStore.Update(cfg => cfg.Lan.PreferredPort = nextPort);
        return await StartAsync(nextPort, cancellationToken).ConfigureAwait(false);
    }

    public async Task StopAsync()
    {
        await _lifecycleLock.WaitAsync().ConfigureAwait(false);
        try
        {
            WebApplication? appToStop;

            lock (_stateLock)
            {
                _stopWhenActiveComplete = false;
                appToStop = _app;
                _app = null;

                foreach (var t in _transfers)
                {
                    CancelAndDisposeGraceLocked(t);
                    if (t.Status == LanTransferStatus.Active)
                    {
                        try { t.ActiveCts?.Cancel(); } catch { }
                        t.Status = LanTransferStatus.Cancelled;
                        t.CompletedAtUtc = DateTimeOffset.UtcNow;
                        t.BytesPerSecond = 0;
                    }
                }

                TrimHistoryLocked();
            }

            foreach (var (_, ch) in _sseClients)
            {
                ch.Writer.TryComplete();
            }
            _sseClients.Clear();

            if (appToStop is not null)
            {
                try
                {
                    using var stopCts = new CancellationTokenSource(TimeSpan.FromSeconds(2));
                    await appToStop.StopAsync(stopCts.Token).ConfigureAwait(false);
                    await appToStop.DisposeAsync().ConfigureAwait(false);
                }
                catch
                {
                }
            }

            BroadcastState();
        }
        finally
        {
            _lifecycleLock.Release();
        }
    }

    public void RequestStopWhenActiveTransfersComplete()
    {
        bool shouldStopNow;
        lock (_stateLock)
        {
            if (_transfers.Any(t => t.Status == LanTransferStatus.Active))
            {
                _stopWhenActiveComplete = true;
                shouldStopNow = false;
            }
            else
            {
                _stopWhenActiveComplete = false;
                shouldStopNow = true;
            }
        }

        if (shouldStopNow)
        {
            _ = StopSafelyAsync();
        }
    }

    public void CancelBackgroundAutoStop()
    {
        lock (_stateLock)
        {
            _stopWhenActiveComplete = false;
        }
    }

    public string RefreshPairCode()
    {
        var code = _security.RefreshPairCodeAndQrToken();
        BroadcastState();
        return code;
    }

    public void RevokeRememberedDevices()
    {
        _security.RevokeAllRememberedDevices();
        foreach (var (_, ch) in _sseClients)
        {
            ch.Writer.TryComplete();
        }
        _sseClients.Clear();
        BroadcastState();
    }

    public (bool Added, string? ErrorMessage) EnqueueSendPaths(IReadOnlyList<string> paths)
    {
        var entries = LanPathSecurity.EnumerateSafeSendEntries(paths);
        if (entries.Count == 0)
        {
            return (false, "未找到可发送的有效文件");
        }

        var totalBytes = entries.Sum(e => e.SizeBytes);
        string displayName;
        if (entries.Count == 1)
        {
            displayName = entries[0].RelativeArchivePath;
        }
        else if (paths.Count == 1 && Directory.Exists(paths[0]))
        {
            var dirName = Path.GetFileName(paths[0].TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
            displayName = $"{dirName}（文件夹）";
        }
        else
        {
            var first = Path.GetFileName(paths[0].TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
            displayName = $"{first} 等 {entries.Count} 项";
        }

        var rec = new TransferRecord
        {
            Id = Guid.NewGuid().ToString("N")[..12],
            Direction = LanTransferDirection.Send,
            Status = LanTransferStatus.Waiting,
            DisplayName = displayName,
            Entries = entries,
            TotalBytes = totalBytes,
            SavedPath = paths[0]
        };

        lock (_stateLock)
        {
            _transfers.Insert(0, rec);
        }

        BroadcastState();
        return (true, null);
    }

    public void CancelOrRemoveTransfer(string transferId)
    {
        lock (_stateLock)
        {
            var rec = _transfers.FirstOrDefault(t => string.Equals(t.Id, transferId, StringComparison.Ordinal));
            if (rec is null) return;

            if (rec.Status == LanTransferStatus.Waiting)
            {
                _transfers.Remove(rec);
            }
            else if (rec.Status == LanTransferStatus.Active)
            {
                CancelAndDisposeGraceLocked(rec);
                rec.Status = LanTransferStatus.Cancelled;
                rec.CompletedAtUtc = DateTimeOffset.UtcNow;
                rec.BytesPerSecond = 0;
                try { rec.ActiveCts?.Cancel(); } catch { }
                TrimHistoryLocked();
            }
        }

        BroadcastState();
        CheckBackgroundAutoStop();
    }

    public void ClearWaitingQueue()
    {
        lock (_stateLock)
        {
            _transfers.RemoveAll(t => t.Status == LanTransferStatus.Waiting);
        }

        BroadcastState();
    }

    public LanServerStateSnapshot GetSnapshot()
    {
        lock (_stateLock)
        {
            var active = _transfers.Where(t => t.Status == LanTransferStatus.Active).Select(t => t.ToSnapshot()).ToList();
            var waiting = _transfers.Where(t => t.Status == LanTransferStatus.Waiting).Select(t => t.ToSnapshot()).ToList();
            var history = _transfers
                .Where(t => t.Status is LanTransferStatus.Completed or LanTransferStatus.Cancelled or LanTransferStatus.Failed)
                .OrderByDescending(t => t.CompletedAtUtc ?? t.CreatedAtUtc)
                .Take(MaxHistoryCount)
                .Select(t => t.ToSnapshot())
                .ToList();

            var baseUrl = $"http://{_boundIp}:{_port}";
            var pairUrl = $"{baseUrl}/#pair={_security.QrToken}";

            return new LanServerStateSnapshot(
                IsRunning: _app is not null,
                StartFailed: _startFailed,
                StartErrorMessage: _startError,
                BoundIp: _boundIp,
                Port: _port,
                PairCode: _security.PairCode,
                PairUrl: pairUrl,
                ConnectedDevices: _sseClients.Count,
                RememberedDevices: _security.RememberedDeviceCount,
                ActiveTransfers: active,
                WaitingTransfers: waiting,
                HistoryTransfers: history);
        }
    }

    private void MapRoutes(WebApplication app)
    {
        // Host & Origin guard middleware on every request
        app.Use(async (ctx, next) =>
        {
            if (!LanSecurityManager.ValidateHostAndOrigin(ctx.Request, _boundIp, _port))
            {
                ctx.Response.StatusCode = StatusCodes.Status403Forbidden;
                await ctx.Response.WriteAsync("Forbidden host or origin");
                return;
            }

            await next();
        });

        app.MapGet("/", () => Results.Content(MobileWebAssets.IndexHtml, "text/html; charset=utf-8"));

        app.MapGet("/api/status", (HttpContext ctx) =>
        {
            var session = _security.ValidateOrRestoreSession(ctx, requireCsrf: false);
            return Results.Json(new
            {
                authenticated = session is not null,
                csrfToken = session?.CsrfToken ?? string.Empty,
                rememberedCount = _security.RememberedDeviceCount
            }, JsonOptions);
        });

        app.MapPost("/api/pair/code", async (HttpContext ctx) =>
        {
            var ip = LanSecurityManager.NormalizeIp(ctx.Connection.RemoteIpAddress);
            if (_security.IsPairRateLimited(ip))
            {
                return Results.StatusCode(StatusCodes.Status429TooManyRequests);
            }

            var (parsed, req) = await TryReadBoundedJsonAsync<PairCodeRequest>(ctx, MaxPairJsonBytes);
            if (!parsed)
            {
                return Results.BadRequest();
            }

            var (ok, session, remToken) = _security.PairWithCode(req?.Code ?? string.Empty, ip, req?.Remember ?? false);
            if (!ok || session is null)
            {
                return _security.IsPairRateLimited(ip)
                    ? Results.StatusCode(StatusCodes.Status429TooManyRequests)
                    : Results.Unauthorized();
            }

            LanSecurityManager.AppendSessionCookie(ctx.Response, session.SessionId);
            if (!string.IsNullOrEmpty(remToken))
            {
                LanSecurityManager.AppendRememberCookie(ctx.Response, remToken);
            }

            BroadcastState();
            return Results.Json(new { csrfToken = session.CsrfToken }, JsonOptions);
        });

        app.MapPost("/api/pair/qr", async (HttpContext ctx) =>
        {
            var ip = LanSecurityManager.NormalizeIp(ctx.Connection.RemoteIpAddress);
            if (_security.IsPairRateLimited(ip))
            {
                return Results.StatusCode(StatusCodes.Status429TooManyRequests);
            }

            var (parsed, req) = await TryReadBoundedJsonAsync<PairQrRequest>(ctx, MaxPairJsonBytes);
            if (!parsed)
            {
                return Results.BadRequest();
            }

            var (ok, session, remToken) = _security.PairWithQrToken(req?.Token ?? string.Empty, ip, req?.Remember ?? true);
            if (!ok || session is null)
            {
                return _security.IsPairRateLimited(ip)
                    ? Results.StatusCode(StatusCodes.Status429TooManyRequests)
                    : Results.Unauthorized();
            }

            LanSecurityManager.AppendSessionCookie(ctx.Response, session.SessionId);
            if (!string.IsNullOrEmpty(remToken))
            {
                LanSecurityManager.AppendRememberCookie(ctx.Response, remToken);
            }

            BroadcastState();
            return Results.Json(new { csrfToken = session.CsrfToken }, JsonOptions);
        });

        app.MapGet("/api/state", (HttpContext ctx) =>
        {
            if (_security.ValidateOrRestoreSession(ctx, requireCsrf: false) is null)
                return Results.Unauthorized();

            return Results.Json(GetSnapshot(), JsonOptions);
        });

        app.MapGet("/api/events", async (HttpContext ctx) =>
        {
            if (_security.ValidateOrRestoreSession(ctx, requireCsrf: false) is null)
            {
                ctx.Response.StatusCode = StatusCodes.Status401Unauthorized;
                return;
            }

            if (_sseClients.Count >= MaxSseClients)
            {
                ctx.Response.StatusCode = StatusCodes.Status429TooManyRequests;
                return;
            }

            ctx.Response.Headers.ContentType = "text/event-stream; charset=utf-8";
            ctx.Response.Headers.CacheControl = "no-cache";
            ctx.Response.Headers.Connection = "keep-alive";

            var clientId = Guid.NewGuid();
            var channel = Channel.CreateBounded<string>(new BoundedChannelOptions(16)
            {
                FullMode = BoundedChannelFullMode.DropOldest
            });

            _sseClients[clientId] = channel;
            BroadcastState();

            try
            {
                var initial = JsonSerializer.Serialize(GetSnapshot(), JsonOptions);
                await ctx.Response.WriteAsync($"data: {initial}\n\n", ctx.RequestAborted);
                await ctx.Response.Body.FlushAsync(ctx.RequestAborted);

                await foreach (var payload in channel.Reader.ReadAllAsync(ctx.RequestAborted))
                {
                    await ctx.Response.WriteAsync($"data: {payload}\n\n", ctx.RequestAborted);
                    await ctx.Response.Body.FlushAsync(ctx.RequestAborted);
                }
            }
            catch (OperationCanceledException)
            {
            }
            finally
            {
                if (_sseClients.TryRemove(clientId, out _) && IsRunning)
                {
                    BroadcastState();
                }
            }
        });

        app.MapGet("/api/files/{id}/download", async (HttpContext ctx, string id) =>
        {
            if (_security.ValidateOrRestoreSession(ctx, requireCsrf: false) is null)
            {
                ctx.Response.StatusCode = StatusCodes.Status401Unauthorized;
                return;
            }

            await HandleDownloadAsync(ctx, id, singleEntryIndex: null);
        });

        app.MapGet("/api/files/{id}/item/{index:int}", async (HttpContext ctx, string id, int index) =>
        {
            if (_security.ValidateOrRestoreSession(ctx, requireCsrf: false) is null)
            {
                ctx.Response.StatusCode = StatusCodes.Status401Unauthorized;
                return;
            }

            await HandleDownloadAsync(ctx, id, singleEntryIndex: index);
        });

        app.MapPost("/api/upload", async (HttpContext ctx) =>
        {
            if (_security.ValidateOrRestoreSession(ctx, requireCsrf: true) is null)
            {
                ctx.Response.StatusCode = StatusCodes.Status401Unauthorized;
                return;
            }

            var relPath = ctx.Request.Query["path"].ToString();
            var receiveRoot = GetReceiveDirectory();

            string finalPath;
            string partPath;
            var transferId = Guid.NewGuid().ToString("N")[..12];
            try
            {
                Directory.CreateDirectory(receiveRoot);
                var safe = LanPathSecurity.ResolveSafeReceivePath(receiveRoot, relPath);
                if (!safe.Ok || string.IsNullOrEmpty(safe.FullPath))
                {
                    ctx.Response.StatusCode = StatusCodes.Status400BadRequest;
                    await ctx.Response.WriteAsync(safe.ErrorMessage ?? "Invalid file path");
                    return;
                }

                finalPath = safe.FullPath;
                var dir = Path.GetDirectoryName(finalPath);
                if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
                partPath = $"{finalPath}.{transferId}.stoolpart";
            }
            catch (Exception ex)
            {
                _logger.Error("LanUpload", "Failed preparing receive directory", ex);
                ctx.Response.StatusCode = StatusCodes.Status500InternalServerError;
                return;
            }

            var totalBytes = ctx.Request.ContentLength ?? 0;
            var rec = new TransferRecord
            {
                Id = transferId,
                Direction = LanTransferDirection.Receive,
                Status = LanTransferStatus.Active,
                DisplayName = Path.GetFileName(finalPath),
                Entries = [],
                TotalBytes = totalBytes,
                SavedPath = finalPath,
                ActiveCts = CancellationTokenSource.CreateLinkedTokenSource(ctx.RequestAborted),
                LastProgressTicks = Stopwatch.GetTimestamp()
            };

            lock (_stateLock)
            {
                _transfers.Insert(0, rec);
            }
            BroadcastState();

            try
            {
                var buffer = new byte[128 * 1024];
                await using (var fs = new FileStream(partPath, FileMode.CreateNew, FileAccess.Write, FileShare.None, 128 * 1024, useAsync: true))
                {
                    int read;
                    while ((read = await ctx.Request.Body.ReadAsync(buffer, rec.ActiveCts.Token)) > 0)
                    {
                        await fs.WriteAsync(buffer.AsMemory(0, read), rec.ActiveCts.Token);
                        UpdateTransferProgress(rec, read);
                    }
                    await fs.FlushAsync(rec.ActiveCts.Token);
                }

                var committedPath = CommitUploadedFileAtomically(partPath, finalPath);

                lock (_stateLock)
                {
                    rec.SavedPath = committedPath;
                    rec.TotalBytes = Math.Max(rec.TotalBytes, rec.TransferredBytes);
                    rec.Status = LanTransferStatus.Completed;
                    rec.CompletedAtUtc = DateTimeOffset.UtcNow;
                    rec.BytesPerSecond = 0;
                    TrimHistoryLocked();
                }

                ctx.Response.StatusCode = StatusCodes.Status200OK;
                await ctx.Response.WriteAsJsonAsync(new { saved = Path.GetFileName(committedPath) });
            }
            catch (OperationCanceledException)
            {
                TryDeleteFile(partPath);
                lock (_stateLock)
                {
                    rec.Status = LanTransferStatus.Cancelled;
                    rec.CompletedAtUtc = DateTimeOffset.UtcNow;
                    rec.BytesPerSecond = 0;
                    TrimHistoryLocked();
                }

                // ARCHITECTURE.md §2.1: Return non-2xx (499) on cancel.
                if (!ctx.Response.HasStarted) ctx.Response.StatusCode = 499;
            }
            catch (Exception ex)
            {
                TryDeleteFile(partPath);
                _logger.Error("LanUpload", "Failed receiving uploaded file", ex);
                lock (_stateLock)
                {
                    rec.Status = LanTransferStatus.Failed;
                    rec.ErrorMessage = ex.Message;
                    rec.CompletedAtUtc = DateTimeOffset.UtcNow;
                    rec.BytesPerSecond = 0;
                    TrimHistoryLocked();
                }

                if (!ctx.Response.HasStarted) ctx.Response.StatusCode = StatusCodes.Status500InternalServerError;
            }
            finally
            {
                lock (_stateLock)
                {
                    rec.ActiveCts?.Dispose();
                    rec.ActiveCts = null;
                }
                BroadcastState();
                CheckBackgroundAutoStop();
            }
        });

        app.MapPost("/api/transfers/{id}/cancel", (HttpContext ctx, string id) =>
        {
            if (_security.ValidateOrRestoreSession(ctx, requireCsrf: true) is null)
                return Results.Unauthorized();

            CancelOrRemoveTransfer(id);
            return Results.Ok();
        });
    }

    private async Task HandleDownloadAsync(HttpContext ctx, string id, int? singleEntryIndex)
    {
        TransferRecord? rec;
        lock (_stateLock)
        {
            rec = _transfers.FirstOrDefault(t => string.Equals(t.Id, id, StringComparison.Ordinal) && t.Direction == LanTransferDirection.Send);
        }

        if (rec is null || rec.Entries.Count == 0)
        {
            ctx.Response.StatusCode = StatusCodes.Status404NotFound;
            return;
        }

        var isZipBundle = !singleEntryIndex.HasValue && rec.Entries.Count > 1;
        LanSendEntry? singleEntry = null;
        if (!isZipBundle)
        {
            var idx = singleEntryIndex ?? 0;
            if (idx < 0 || idx >= rec.Entries.Count || !File.Exists(rec.Entries[idx].FullPath))
            {
                ctx.Response.StatusCode = StatusCodes.Status404NotFound;
                return;
            }

            singleEntry = rec.Entries[idx];
        }

        CancellationTokenSource linkedCts;
        lock (_stateLock)
        {
            CancelAndDisposeGraceLocked(rec);

            if (rec.Status == LanTransferStatus.Waiting)
            {
                rec.Status = LanTransferStatus.Active;
                rec.TransferredBytes = 0;
                rec.LastProgressBytes = 0;
                rec.LastProgressTicks = Stopwatch.GetTimestamp();
            }

            rec.ActiveRangeRequests++;
            rec.ActiveCts ??= new CancellationTokenSource();
            linkedCts = CancellationTokenSource.CreateLinkedTokenSource(ctx.RequestAborted, rec.ActiveCts.Token);
        }

        BroadcastState();

        var downloadSucceeded = false;
        try
        {
            if (isZipBundle)
            {
                var zipName = $"{SanitizeDownloadHeaderName(rec.DisplayName)}.zip";
                ctx.Response.Headers.ContentType = "application/zip";
                ctx.Response.Headers.ContentDisposition = $"attachment; filename*=UTF-8''{Uri.EscapeDataString(zipName)}";

                await StreamingZipWriter.WriteStoreZipAsync(
                    ctx.Response.Body,
                    rec.Entries,
                    bytes => UpdateTransferProgress(rec, bytes),
                    linkedCts.Token);
            }
            else
            {
                var entry = singleEntry!;
                var fileLen = new FileInfo(entry.FullPath).Length;
                var fileName = Path.GetFileName(entry.FullPath);

                ctx.Response.Headers.AcceptRanges = "bytes";
                ctx.Response.Headers.ContentType = "application/octet-stream";
                ctx.Response.Headers.ContentDisposition = $"attachment; filename*=UTF-8''{Uri.EscapeDataString(fileName)}";

                long start = 0;
                long end = fileLen - 1;
                var isPartial = false;

                var rangeHeader = ctx.Request.Headers.Range.ToString();
                if (!string.IsNullOrWhiteSpace(rangeHeader) && TryParseSingleByteRange(rangeHeader, fileLen, out var rs, out var re))
                {
                    start = rs;
                    end = re;
                    isPartial = true;
                    ctx.Response.StatusCode = StatusCodes.Status206PartialContent;
                    ctx.Response.Headers.ContentRange = $"bytes {start}-{end}/{fileLen}";
                }

                var lengthToSend = fileLen == 0 ? 0 : (end - start + 1);
                ctx.Response.ContentLength = lengthToSend;

                if (lengthToSend > 0)
                {
                    var buffer = new byte[128 * 1024];
                    await using var fs = new FileStream(entry.FullPath, FileMode.Open, FileAccess.Read, FileShare.Read, 128 * 1024, useAsync: true);
                    fs.Seek(start, SeekOrigin.Begin);

                    var remaining = lengthToSend;
                    while (remaining > 0)
                    {
                        var toRead = (int)Math.Min(buffer.Length, remaining);
                        var read = await fs.ReadAsync(buffer.AsMemory(0, toRead), linkedCts.Token);
                        if (read == 0) break;

                        await ctx.Response.Body.WriteAsync(buffer.AsMemory(0, read), linkedCts.Token);
                        remaining -= read;
                        UpdateTransferProgress(rec, read);
                    }
                    await ctx.Response.Body.FlushAsync(linkedCts.Token);
                }

                _ = isPartial;
            }

            downloadSucceeded = true;
        }
        catch (OperationCanceledException)
        {
            if (!ctx.Response.HasStarted) ctx.Response.StatusCode = 499;
            lock (_stateLock)
            {
                if (rec.Status == LanTransferStatus.Active)
                {
                    if (rec.ActiveCts?.IsCancellationRequested == true)
                    {
                        rec.Status = LanTransferStatus.Cancelled;
                        rec.CompletedAtUtc = DateTimeOffset.UtcNow;
                        rec.BytesPerSecond = 0;
                        TrimHistoryLocked();
                    }
                    else if (rec.ActiveRangeRequests <= 1)
                    {
                        // Client aborted/disconnected mid-download: revert to Waiting so user can retry and auto-stop isn't stuck.
                        rec.Status = LanTransferStatus.Waiting;
                        rec.BytesPerSecond = 0;
                    }
                }
            }
        }
        catch (Exception ex)
        {
            _logger.Error("LanDownload", $"Failed streaming transfer {id}", ex);
            if (!ctx.Response.HasStarted) ctx.Response.StatusCode = StatusCodes.Status500InternalServerError;
            lock (_stateLock)
            {
                if (rec.Status == LanTransferStatus.Active && rec.ActiveRangeRequests <= 1)
                {
                    rec.Status = LanTransferStatus.Failed;
                    rec.ErrorMessage = ex.Message;
                    rec.CompletedAtUtc = DateTimeOffset.UtcNow;
                    rec.BytesPerSecond = 0;
                    TrimHistoryLocked();
                }
            }
        }
        finally
        {
            linkedCts.Dispose();
            lock (_stateLock)
            {
                rec.ActiveRangeRequests = Math.Max(0, rec.ActiveRangeRequests - 1);
                if (rec.ActiveRangeRequests == 0 && rec.Status is LanTransferStatus.Cancelled or LanTransferStatus.Failed)
                {
                    rec.ActiveCts?.Dispose();
                    rec.ActiveCts = null;
                }
            }

            if (downloadSucceeded)
            {
                SchedulePostDownloadGraceCompletion(rec, singleEntryIndex.HasValue);
            }

            BroadcastState();
            CheckBackgroundAutoStop();
        }
    }

    private void SchedulePostDownloadGraceCompletion(TransferRecord rec, bool wasIndividualBundleItem)
    {
        // Keep bundle in waiting queue if user only downloaded 1 individual sub-file, so they can grab remaining files.
        if (wasIndividualBundleItem)
        {
            lock (_stateLock)
            {
                if (rec.ActiveRangeRequests == 0 && rec.Status == LanTransferStatus.Active)
                {
                    rec.Status = LanTransferStatus.Waiting;
                    rec.BytesPerSecond = 0;
                }
            }
            return;
        }

        // Short grace period (1500ms) so multi-range mobile download managers can open follow-up Range chunks.
        var graceCts = new CancellationTokenSource();
        CancellationToken graceToken;
        lock (_stateLock)
        {
            CancelAndDisposeGraceLocked(rec);
            rec.GraceCts = graceCts;
            graceToken = graceCts.Token;
        }

        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(1500, graceToken).ConfigureAwait(false);
                var completed = false;
                lock (_stateLock)
                {
                    if (rec.ActiveRangeRequests == 0 && rec.Status == LanTransferStatus.Active)
                    {
                        rec.TransferredBytes = rec.TotalBytes;
                        rec.Status = LanTransferStatus.Completed;
                        rec.CompletedAtUtc = DateTimeOffset.UtcNow;
                        rec.BytesPerSecond = 0;
                        rec.ActiveCts?.Dispose();
                        rec.ActiveCts = null;
                        TrimHistoryLocked();
                        completed = true;
                    }
                }

                if (completed)
                {
                    BroadcastState();
                    CheckBackgroundAutoStop();
                }
            }
            catch (OperationCanceledException)
            {
            }
            catch (ObjectDisposedException)
            {
            }
            catch (Exception ex)
            {
                _logger.Error("LanServer", "Post-download grace completion failed", ex);
            }
            finally
            {
                lock (_stateLock)
                {
                    if (ReferenceEquals(rec.GraceCts, graceCts))
                    {
                        rec.GraceCts = null;
                    }
                }
                graceCts.Dispose();
            }
        });
    }

    private void UpdateTransferProgress(TransferRecord rec, long deltaBytes)
    {
        var shouldBroadcast = false;
        lock (_stateLock)
        {
            rec.TransferredBytes += deltaBytes;
            var nowTicks = Stopwatch.GetTimestamp();
            var elapsedSec = (double)(nowTicks - rec.LastProgressTicks) / Stopwatch.Frequency;
            if (elapsedSec >= 0.25)
            {
                rec.BytesPerSecond = (rec.TransferredBytes - rec.LastProgressBytes) / elapsedSec;
                rec.LastProgressBytes = rec.TransferredBytes;
                rec.LastProgressTicks = nowTicks;
                shouldBroadcast = true;
            }
        }

        if (shouldBroadcast)
        {
            BroadcastState();
        }
    }

    private void TrimHistoryLocked()
    {
        var history = _transfers
            .Where(t => t.Status is LanTransferStatus.Completed or LanTransferStatus.Cancelled or LanTransferStatus.Failed)
            .OrderByDescending(t => t.CompletedAtUtc ?? t.CreatedAtUtc)
            .Skip(MaxHistoryCount)
            .ToList();

        foreach (var old in history)
        {
            _transfers.Remove(old);
        }
    }

    private void CheckBackgroundAutoStop()
    {
        lock (_stateLock)
        {
            if (!_stopWhenActiveComplete) return;
            if (_transfers.Any(t => t.Status == LanTransferStatus.Active)) return;
            _stopWhenActiveComplete = false;
        }

        _ = Task.Run(async () =>
        {
            try
            {
                await StopAsync().ConfigureAwait(false);
                BackgroundTransfersFinishedAndStopped?.Invoke();
            }
            catch (Exception ex)
            {
                _logger.Error("LanServer", "Background auto-stop failed", ex);
            }
        });
    }

    private async Task StopSafelyAsync()
    {
        try
        {
            await StopAsync().ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _logger.Error("LanServer", "Failed stopping LAN server", ex);
        }
    }

    private static void CancelAndDisposeGraceLocked(TransferRecord rec)
    {
        var old = rec.GraceCts;
        rec.GraceCts = null;
        if (old is not null)
        {
            try { old.Cancel(); } catch { }
        }
    }

    private string CommitUploadedFileAtomically(string partPath, string desiredPath)
    {
        lock (_fileCommitLock)
        {
            var dir = Path.GetDirectoryName(desiredPath) ?? string.Empty;
            var stem = Path.GetFileNameWithoutExtension(desiredPath);
            var ext = Path.GetExtension(desiredPath);

            for (var attempt = 0; attempt < 10_000; attempt++)
            {
                var candidate = attempt == 0
                    ? desiredPath
                    : Path.Combine(dir, $"{stem} ({attempt}){ext}");

                if (File.Exists(candidate)) continue;

                try
                {
                    File.Move(partPath, candidate, overwrite: false);
                    return candidate;
                }
                catch (IOException) when (File.Exists(candidate))
                {
                    // Another concurrent upload claimed this path; retry next suffix.
                }
            }

            var fallback = Path.Combine(dir, $"{stem}_{Guid.NewGuid():N}{ext}");
            File.Move(partPath, fallback, overwrite: false);
            return fallback;
        }
    }

    private static async Task<(bool Ok, T? Value)> TryReadBoundedJsonAsync<T>(HttpContext ctx, int maxBytes)
    {
        if (ctx.Request.ContentLength is > 0 && ctx.Request.ContentLength.Value > maxBytes)
        {
            return (false, default);
        }

        using var ms = new MemoryStream();
        var buf = new byte[4096];
        var total = 0;
        int read;
        while ((read = await ctx.Request.Body.ReadAsync(buf, ctx.RequestAborted)) > 0)
        {
            total += read;
            if (total > maxBytes) return (false, default);
            ms.Write(buf, 0, read);
        }

        if (total == 0) return (false, default);
        ms.Position = 0;
        try
        {
            var value = await JsonSerializer.DeserializeAsync<T>(ms, JsonOptions, ctx.RequestAborted);
            return (value is not null, value);
        }
        catch (JsonException)
        {
            return (false, default);
        }
    }

    private void BroadcastState()
    {
        var snap = GetSnapshot();
        StateChanged?.Invoke(snap);

        if (_sseClients.IsEmpty) return;
        var json = JsonSerializer.Serialize(snap, JsonOptions);
        foreach (var (_, ch) in _sseClients)
        {
            ch.Writer.TryWrite(json);
        }
    }

    private static bool TryParseSingleByteRange(string header, long fileLen, out long start, out long end)
    {
        start = 0;
        end = fileLen - 1;
        if (fileLen <= 0 || !header.StartsWith("bytes=", StringComparison.OrdinalIgnoreCase)) return false;

        var spec = header[6..].Split(',')[0].Trim();
        var dash = spec.IndexOf('-');
        if (dash < 0) return false;

        var startPart = spec[..dash].Trim();
        var endPart = spec[(dash + 1)..].Trim();

        if (string.IsNullOrEmpty(startPart))
        {
            if (!long.TryParse(endPart, out var suffix) || suffix <= 0) return false;
            start = Math.Max(0, fileLen - suffix);
            end = fileLen - 1;
            return true;
        }

        if (!long.TryParse(startPart, out start) || start < 0 || start >= fileLen) return false;
        if (string.IsNullOrEmpty(endPart))
        {
            end = fileLen - 1;
            return true;
        }

        if (!long.TryParse(endPart, out end) || end < start) return false;
        end = Math.Min(end, fileLen - 1);
        return true;
    }

    private static string SanitizeDownloadHeaderName(string name)
    {
        var invalid = Path.GetInvalidFileNameChars();
        var clean = new string(name.Select(c => invalid.Contains(c) ? '_' : c).ToArray()).Trim();
        return string.IsNullOrWhiteSpace(clean) ? "STool_Files" : clean;
    }

    private static void TryDeleteFile(string path)
    {
        try { if (File.Exists(path)) File.Delete(path); } catch { }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;

        try
        {
            // Run on thread pool so sync DI disposal on UI thread can never deadlock.
            Task.Run(StopAsync).Wait(TimeSpan.FromSeconds(3));
        }
        catch
        {
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (_disposed) return;
        _disposed = true;

        await StopAsync().ConfigureAwait(false);
    }

    private sealed record PairCodeRequest(string Code, bool Remember);
    private sealed record PairQrRequest(string Token, bool Remember);
}
