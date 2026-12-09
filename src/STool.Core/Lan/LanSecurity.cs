using System.Collections.Concurrent;
using System.Globalization;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Http;
using STool.Core.Configuration;

namespace STool.Core.Lan;

public sealed record LanSendEntry(string RelativeArchivePath, string FullPath, long SizeBytes);

public sealed record LanSession(
    string SessionId,
    string ClientIp,
    string CsrfToken,
    DateTimeOffset CreatedAtUtc,
    DateTimeOffset LastSeenUtc);

public static class LanPathSecurity
{
    private static readonly HashSet<string> ReservedDeviceNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "CON", "PRN", "AUX", "NUL",
        "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9",
        "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9"
    };

    /// <summary>
    /// Validates and resolves an incoming filename or relative path strictly within receiveRoot,
    /// rejecting path traversal (..), drive roots, symlinks/reparse points, and reserved Windows names.
    /// Automatically disambiguates colliding names as "name (1).ext".
    /// </summary>
    public static (bool Ok, string? FullPath, string? ErrorMessage) ResolveSafeReceivePath(
        string receiveRoot,
        string? rawRelativePath,
        bool allowSubdirectories = true)
    {
        if (string.IsNullOrWhiteSpace(receiveRoot))
        {
            return (false, null, "接收目录未设置");
        }

        if (string.IsNullOrWhiteSpace(rawRelativePath))
        {
            return (false, null, "文件名不能为空");
        }

        var canonicalRoot = Path.GetFullPath(receiveRoot);
        if (Directory.Exists(canonicalRoot) && IsReparsePoint(canonicalRoot))
        {
            return (false, null, "接收目录不允许为符号链接");
        }

        var normalized = rawRelativePath.Replace('\\', '/').Trim();
        if (normalized.StartsWith('/') || normalized.Contains(':', StringComparison.Ordinal))
        {
            return (false, null, "非法文件路径");
        }

        var rawSegments = normalized.Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (rawSegments.Length == 0)
        {
            return (false, null, "文件名无效");
        }

        if (!allowSubdirectories && rawSegments.Length > 1)
        {
            rawSegments = [rawSegments[^1]];
        }

        var invalidChars = Path.GetInvalidFileNameChars();
        var cleanSegments = new List<string>(rawSegments.Length);

        foreach (var seg in rawSegments)
        {
            var trimmed = seg.Trim();
            if (trimmed is "." or ".." || string.IsNullOrWhiteSpace(trimmed))
            {
                return (false, null, "禁止路径穿越");
            }

            var sanitized = new string(trimmed.Select(c => invalidChars.Contains(c) || char.IsControl(c) ? '_' : c).ToArray())
                .TrimEnd('.', ' ');

            if (string.IsNullOrWhiteSpace(sanitized) || sanitized is "." or "..")
            {
                return (false, null, "文件名包含非法字符");
            }

            var dotIdx = sanitized.IndexOf('.');
            var baseName = dotIdx >= 0 ? sanitized[..dotIdx] : sanitized;
            if (ReservedDeviceNames.Contains(baseName))
            {
                sanitized = "_" + sanitized;
            }

            cleanSegments.Add(sanitized);
        }

        var combined = Path.GetFullPath(Path.Combine([canonicalRoot, .. cleanSegments]));
        var rootWithSep = canonicalRoot.EndsWith(Path.DirectorySeparatorChar)
            ? canonicalRoot
            : canonicalRoot + Path.DirectorySeparatorChar;

        if (!combined.StartsWith(rootWithSep, StringComparison.OrdinalIgnoreCase))
        {
            return (false, null, "目标路径越界");
        }

        // Reject any existing symlink / reparse point along parent segments.
        var walk = canonicalRoot;
        for (var i = 0; i < cleanSegments.Count - 1; i++)
        {
            walk = Path.Combine(walk, cleanSegments[i]);
            if (Directory.Exists(walk) && IsReparsePoint(walk))
            {
                return (false, null, "拒绝写入符号链接目录");
            }
        }

        if (File.Exists(combined) && IsReparsePoint(combined))
        {
            return (false, null, "拒绝覆盖符号链接文件");
        }

        var finalPath = DeduplicatePath(combined);
        return (true, finalPath, null);
    }

    /// <summary>
    /// Safely expands files and directories to send, skipping symlinks / reparse points to prevent data exfiltration.
    /// </summary>
    public static List<LanSendEntry> EnumerateSafeSendEntries(IReadOnlyList<string> inputPaths)
    {
        var entries = new List<LanSendEntry>();
        var usedArchiveNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var raw in inputPaths)
        {
            if (string.IsNullOrWhiteSpace(raw)) continue;
            var full = Path.GetFullPath(raw);

            if (File.Exists(full))
            {
                if (IsReparsePoint(full)) continue;
                var fi = new FileInfo(full);
                var name = MakeUniqueArchiveName(fi.Name, usedArchiveNames);
                entries.Add(new LanSendEntry(name, full, fi.Length));
            }
            else if (Directory.Exists(full))
            {
                if (IsReparsePoint(full)) continue;
                var dirName = Path.GetFileName(full.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
                if (string.IsNullOrWhiteSpace(dirName)) dirName = "Folder";
                WalkDirectorySafe(full, dirName, entries, usedArchiveNames);
            }
        }

        return entries;
    }

    private static void WalkDirectorySafe(
        string currentDir,
        string archivePrefix,
        List<LanSendEntry> entries,
        HashSet<string> usedArchiveNames)
    {
        IEnumerable<string> files;
        try { files = Directory.EnumerateFiles(currentDir); }
        catch { return; }

        foreach (var file in files)
        {
            if (IsReparsePoint(file)) continue;
            try
            {
                var fi = new FileInfo(file);
                var rel = MakeUniqueArchiveName($"{archivePrefix}/{fi.Name}", usedArchiveNames);
                entries.Add(new LanSendEntry(rel, file, fi.Length));
            }
            catch
            {
            }
        }

        IEnumerable<string> subDirs;
        try { subDirs = Directory.EnumerateDirectories(currentDir); }
        catch { return; }

        foreach (var sub in subDirs)
        {
            if (IsReparsePoint(sub)) continue;
            var name = Path.GetFileName(sub);
            if (!string.IsNullOrWhiteSpace(name))
            {
                WalkDirectorySafe(sub, $"{archivePrefix}/{name}", entries, usedArchiveNames);
            }
        }
    }

    public static bool IsReparsePoint(string path)
    {
        try
        {
            return (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0;
        }
        catch
        {
            return true;
        }
    }

    private static string DeduplicatePath(string path)
    {
        if (!File.Exists(path)) return path;

        var dir = Path.GetDirectoryName(path) ?? string.Empty;
        var stem = Path.GetFileNameWithoutExtension(path);
        var ext = Path.GetExtension(path);

        for (var i = 1; i < 10_000; i++)
        {
            var candidate = Path.Combine(dir, $"{stem} ({i}){ext}");
            if (!File.Exists(candidate)) return candidate;
        }

        return Path.Combine(dir, $"{stem}_{Guid.NewGuid():N}{ext}");
    }

    private static string MakeUniqueArchiveName(string proposed, HashSet<string> used)
    {
        if (used.Add(proposed)) return proposed;

        var slash = proposed.LastIndexOf('/');
        var prefix = slash >= 0 ? proposed[..(slash + 1)] : string.Empty;
        var file = slash >= 0 ? proposed[(slash + 1)..] : proposed;
        var stem = Path.GetFileNameWithoutExtension(file);
        var ext = Path.GetExtension(file);

        for (var i = 1; i < 10_000; i++)
        {
            var cand = $"{prefix}{stem} ({i}){ext}";
            if (used.Add(cand)) return cand;
        }

        var fallback = $"{prefix}{stem}_{Guid.NewGuid():N}{ext}";
        used.Add(fallback);
        return fallback;
    }
}

public sealed class LanSecurityManager
{
    public const string SessionCookieName = "stool_lan_sid";
    public const string RememberCookieName = "stool_lan_dev";
    public const string CsrfHeaderName = "X-STool-Csrf";

    private const int MaxSessions = 64;
    private static readonly TimeSpan SessionIdleTtl = TimeSpan.FromHours(24);
    private const int MaxPairFailuresPerWindow = 5;
    private static readonly TimeSpan PairLockoutDuration = TimeSpan.FromSeconds(60);

    private readonly string _devicesPath;
    private readonly object _lock = new();
    private readonly ConcurrentDictionary<string, LanSession> _sessions = new();
    private readonly Dictionary<string, (int Failures, DateTimeOffset WindowStartUtc, DateTimeOffset LockedUntilUtc)> _pairAttempts = new(StringComparer.Ordinal);
    private readonly HashSet<string> _rememberedTokenHashes = new(StringComparer.Ordinal);

    private string _pairCode = GeneratePairCode();
    private string _qrOneTimeToken = GenerateRandomToken();

    public LanSecurityManager(PortablePaths paths)
    {
        _devicesPath = Path.Combine(paths.DataDirectory, "lan_devices.json");
        LoadRememberedDevices();
    }

    public string PairCode
    {
        get { lock (_lock) return _pairCode; }
    }

    public string QrToken
    {
        get { lock (_lock) return _qrOneTimeToken; }
    }

    public int RememberedDeviceCount
    {
        get { lock (_lock) return _rememberedTokenHashes.Count; }
    }

    public string RefreshPairCodeAndQrToken()
    {
        lock (_lock)
        {
            _pairCode = GeneratePairCode();
            _qrOneTimeToken = GenerateRandomToken();
            return _pairCode;
        }
    }

    public static bool ValidateHostAndOrigin(HttpRequest request, string boundIp, int boundPort)
    {
        var host = request.Host.Value;
        if (string.IsNullOrWhiteSpace(host)) return false;

        var allowedHosts = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            $"{boundIp}:{boundPort}",
            $"127.0.0.1:{boundPort}",
            $"localhost:{boundPort}",
            boundIp,
            "127.0.0.1",
            "localhost"
        };

        if (!allowedHosts.Contains(host))
        {
            return false;
        }

        if (HttpMethods.IsPost(request.Method) || HttpMethods.IsPut(request.Method) || HttpMethods.IsDelete(request.Method))
        {
            var origin = request.Headers.Origin.ToString();
            if (!string.IsNullOrWhiteSpace(origin))
            {
                if (!Uri.TryCreate(origin, UriKind.Absolute, out var originUri))
                {
                    return false;
                }

                var originAuthority = originUri.IsDefaultPort ? originUri.Host : $"{originUri.Host}:{originUri.Port}";
                if (!string.Equals(originAuthority, host, StringComparison.OrdinalIgnoreCase))
                {
                    return false;
                }
            }
        }

        return true;
    }

    public bool IsPairRateLimited(string clientIp)
    {
        lock (_lock)
        {
            return IsRateLimitedLocked(clientIp, DateTimeOffset.UtcNow);
        }
    }

    public (bool Success, LanSession? Session, string? RememberToken) PairWithCode(string code, string clientIp, bool rememberDevice)
    {
        var normalized = new string((code ?? string.Empty).Where(char.IsDigit).ToArray());
        var now = DateTimeOffset.UtcNow;
        lock (_lock)
        {
            if (IsRateLimitedLocked(clientIp, now))
            {
                return (false, null, null);
            }

            if (!CryptographicOperations.FixedTimeEquals(
                    Encoding.UTF8.GetBytes(normalized),
                    Encoding.UTF8.GetBytes(_pairCode)))
            {
                RecordPairFailureLocked(clientIp, now);
                return (false, null, null);
            }

            _pairAttempts.Remove(clientIp);
        }

        var session = CreateSession(clientIp);
        string? remToken = null;
        if (rememberDevice)
        {
            remToken = RegisterRememberedDevice();
        }

        return (true, session, remToken);
    }

    public (bool Success, LanSession? Session, string? RememberToken) PairWithQrToken(string token, string clientIp, bool rememberDevice)
    {
        var candidate = (token ?? string.Empty).Trim();
        var now = DateTimeOffset.UtcNow;
        lock (_lock)
        {
            if (IsRateLimitedLocked(clientIp, now))
            {
                return (false, null, null);
            }

            if (string.IsNullOrEmpty(candidate) ||
                !CryptographicOperations.FixedTimeEquals(
                    Encoding.UTF8.GetBytes(candidate),
                    Encoding.UTF8.GetBytes(_qrOneTimeToken)))
            {
                RecordPairFailureLocked(clientIp, now);
                return (false, null, null);
            }

            _pairAttempts.Remove(clientIp);
            // One-time QR token: rotate immediately upon successful pairing.
            _qrOneTimeToken = GenerateRandomToken();
        }

        var session = CreateSession(clientIp);
        string? remToken = null;
        if (rememberDevice)
        {
            remToken = RegisterRememberedDevice();
        }

        return (true, session, remToken);
    }

    public LanSession? ValidateOrRestoreSession(HttpContext context, bool requireCsrf)
    {
        var clientIp = NormalizeIp(context.Connection.RemoteIpAddress);
        var now = DateTimeOffset.UtcNow;
        LanSession? session = null;

        if (context.Request.Cookies.TryGetValue(SessionCookieName, out var sid) &&
            !string.IsNullOrWhiteSpace(sid) &&
            _sessions.TryGetValue(sid, out var existing))
        {
            if (now - existing.LastSeenUtc > SessionIdleTtl)
            {
                _sessions.TryRemove(sid, out _);
            }
            else if (string.Equals(existing.ClientIp, clientIp, StringComparison.Ordinal))
            {
                session = existing with { LastSeenUtc = now };
                _sessions[sid] = session;
            }
        }
        else if (!requireCsrf &&
                 context.Request.Cookies.TryGetValue(RememberCookieName, out var devToken) &&
                 !string.IsNullOrWhiteSpace(devToken) &&
                 IsValidRememberedDevice(devToken))
        {
            session = CreateSession(clientIp);
            AppendSessionCookie(context.Response, session.SessionId);
        }

        if (session is null) return null;

        if (requireCsrf)
        {
            var headerToken = context.Request.Headers[CsrfHeaderName].ToString();
            if (string.IsNullOrWhiteSpace(headerToken) ||
                !CryptographicOperations.FixedTimeEquals(
                    Encoding.UTF8.GetBytes(headerToken),
                    Encoding.UTF8.GetBytes(session.CsrfToken)))
            {
                return null;
            }
        }

        return session;
    }

    public void RevokeAllRememberedDevices()
    {
        lock (_lock)
        {
            _rememberedTokenHashes.Clear();
            SaveRememberedDevicesLocked();
        }

        _sessions.Clear();
    }

    public static void AppendSessionCookie(HttpResponse response, string sessionId)
    {
        response.Cookies.Append(SessionCookieName, sessionId, new CookieOptions
        {
            HttpOnly = true,
            SameSite = SameSiteMode.Strict,
            Path = "/"
        });
    }

    public static void AppendRememberCookie(HttpResponse response, string rememberToken)
    {
        response.Cookies.Append(RememberCookieName, rememberToken, new CookieOptions
        {
            HttpOnly = true,
            SameSite = SameSiteMode.Strict,
            Path = "/",
            Expires = DateTimeOffset.UtcNow.AddDays(30)
        });
    }

    public static string NormalizeIp(IPAddress? ip)
    {
        if (ip is null) return "unknown";
        return ip.IsIPv4MappedToIPv6 ? ip.MapToIPv4().ToString() : ip.ToString();
    }

    private LanSession CreateSession(string clientIp)
    {
        PruneExpiredSessions();

        var sid = GenerateRandomToken();
        var csrf = GenerateRandomToken();
        var now = DateTimeOffset.UtcNow;
        var session = new LanSession(sid, clientIp, csrf, now, now);
        _sessions[sid] = session;
        return session;
    }

    private void PruneExpiredSessions()
    {
        var now = DateTimeOffset.UtcNow;
        foreach (var kv in _sessions)
        {
            if (now - kv.Value.LastSeenUtc > SessionIdleTtl)
            {
                _sessions.TryRemove(kv.Key, out _);
            }
        }

        if (_sessions.Count >= MaxSessions)
        {
            foreach (var oldest in _sessions.OrderBy(kv => kv.Value.LastSeenUtc).Take(_sessions.Count - MaxSessions + 1))
            {
                _sessions.TryRemove(oldest.Key, out _);
            }
        }
    }

    private bool IsRateLimitedLocked(string clientIp, DateTimeOffset now)
    {
        if (!_pairAttempts.TryGetValue(clientIp, out var entry)) return false;
        if (entry.LockedUntilUtc > now) return true;
        if (now - entry.WindowStartUtc > PairLockoutDuration)
        {
            _pairAttempts.Remove(clientIp);
        }

        return false;
    }

    private void RecordPairFailureLocked(string clientIp, DateTimeOffset now)
    {
        if (_pairAttempts.Count > 256)
        {
            var expired = _pairAttempts
                .Where(kv => now - kv.Value.WindowStartUtc > PairLockoutDuration && kv.Value.LockedUntilUtc <= now)
                .Select(kv => kv.Key)
                .ToList();
            foreach (var key in expired) _pairAttempts.Remove(key);
        }

        if (!_pairAttempts.TryGetValue(clientIp, out var entry) || now - entry.WindowStartUtc > PairLockoutDuration)
        {
            _pairAttempts[clientIp] = (1, now, DateTimeOffset.MinValue);
            return;
        }

        var failures = entry.Failures + 1;
        var lockedUntil = failures >= MaxPairFailuresPerWindow ? now + PairLockoutDuration : DateTimeOffset.MinValue;
        _pairAttempts[clientIp] = (failures, entry.WindowStartUtc, lockedUntil);
    }

    private string RegisterRememberedDevice()
    {
        var token = GenerateRandomToken();
        var hash = HashToken(token);
        lock (_lock)
        {
            _rememberedTokenHashes.Add(hash);
            SaveRememberedDevicesLocked();
        }

        return token;
    }

    private bool IsValidRememberedDevice(string token)
    {
        var hash = HashToken(token);
        lock (_lock)
        {
            return _rememberedTokenHashes.Contains(hash);
        }
    }

    private void LoadRememberedDevices()
    {
        try
        {
            if (!File.Exists(_devicesPath)) return;
            var list = JsonSerializer.Deserialize<List<string>>(File.ReadAllText(_devicesPath, Encoding.UTF8));
            if (list is null) return;
            lock (_lock)
            {
                foreach (var h in list)
                {
                    if (!string.IsNullOrWhiteSpace(h)) _rememberedTokenHashes.Add(h);
                }
            }
        }
        catch
        {
        }
    }

    private void SaveRememberedDevicesLocked()
    {
        try
        {
            var dir = Path.GetDirectoryName(_devicesPath);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            var json = JsonSerializer.Serialize(_rememberedTokenHashes.ToList());
            var tmpPath = _devicesPath + ".tmp";
            File.WriteAllText(tmpPath, json, Encoding.UTF8);
            File.Move(tmpPath, _devicesPath, overwrite: true);
        }
        catch
        {
        }
    }

    private static string GeneratePairCode() =>
        RandomNumberGenerator.GetInt32(0, 1_000_000).ToString("D6", CultureInfo.InvariantCulture);

    private static string GenerateRandomToken() =>
        Convert.ToHexString(RandomNumberGenerator.GetBytes(24)).ToLowerInvariant();

    private static string HashToken(string token) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(token)));
}
