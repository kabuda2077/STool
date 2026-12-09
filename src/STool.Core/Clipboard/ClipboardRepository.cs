using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using STool.Core.Configuration;
using STool.Core.Diagnostics;

namespace STool.Core.Clipboard;

public sealed class ClipboardRepository : IDisposable
{
    private readonly PortablePaths _paths;
    private readonly DiagnosticLogger _logger;
    private readonly object _dbLock = new();
    private SqliteConnection? _connection;

    public ClipboardRepository(PortablePaths paths, DiagnosticLogger logger)
    {
        _paths = paths;
        _logger = logger;
    }

    public bool IsDisabledDueToCorruption { get; private set; }
    public string? CorruptionWarning { get; private set; }

    public bool Initialize()
    {
        lock (_dbLock)
        {
            if (IsDisabledDueToCorruption) return false;
            if (_connection is not null) return true;

            Directory.CreateDirectory(_paths.DataDirectory);
            var dbExists = File.Exists(_paths.ClipboardDbPath);

            SqliteConnection? conn = null;
            try
            {
                conn = OpenConnection();
                if (dbExists && !VerifyDatabaseIntegrity(conn))
                {
                    conn.Dispose();
                    conn = null;
                    HandleCorruption("剪贴板数据库损坏，已备份并暂停记录");
                    return false;
                }

                EnsureSchema(conn);
                _connection = conn;
                conn = null;
                return true;
            }
            catch (SqliteException ex)
            {
                conn?.Dispose();
                _logger.Error("ClipboardDb", "SQLite initialization failed; disabling clipboard DB to protect images.", ex);
                HandleCorruption("剪贴板数据库损坏，已备份并暂停记录");
                return false;
            }
        }
    }

    public ClipboardRecord? AddOrBump(ClipboardCapturePayload payload, int maxNonFavoriteItems)
    {
        ArgumentNullException.ThrowIfNull(payload);

        lock (_dbLock)
        {
            if (IsDisabledDueToCorruption) return null;
            if (_connection is null && !Initialize()) return null;

            if (payload.Kind == ClipboardItemKind.Image)
            {
                if (payload.ImagePngBytes is null ||
                    payload.ImagePngBytes.Length == 0 ||
                    payload.ImagePngBytes.Length > ClipboardCapturePayload.MaxImageBytes ||
                    payload.ImageWidth <= 1 ||
                    payload.ImageHeight <= 1)
                {
                    return null;
                }
            }
            else if (payload.Kind == ClipboardItemKind.Text && string.IsNullOrWhiteSpace(payload.TextContent))
            {
                return null;
            }
            else if (payload.Kind == ClipboardItemKind.Files && payload.FilePaths.Count == 0)
            {
                return null;
            }

            var hash = ComputeContentHash(payload);
            var now = DateTimeOffset.UtcNow;
            var nowIso = now.ToString("O", CultureInfo.InvariantCulture);

            string? createdImagePath = null;
            long? resultId = null;
            List<string>? prunedImages = null;

            using (var tx = _connection!.BeginTransaction())
            {
                try
                {
                    // Check existing duplicate by content_hash -> bump updated_at_utc to top
                    using (var findCmd = _connection.CreateCommand())
                    {
                        findCmd.Transaction = tx;
                        findCmd.CommandText = "SELECT id FROM clipboard_items WHERE content_hash = $hash LIMIT 1;";
                        findCmd.Parameters.AddWithValue("$hash", hash);
                        var existingObj = findCmd.ExecuteScalar();
                        if (existingObj is long existingId)
                        {
                            using var updCmd = _connection.CreateCommand();
                            updCmd.Transaction = tx;
                            updCmd.CommandText = """
                                UPDATE clipboard_items
                                SET updated_at_utc = $now,
                                    source_app = CASE WHEN $app <> '' THEN $app ELSE source_app END
                                WHERE id = $id;
                                """;
                            updCmd.Parameters.AddWithValue("$now", nowIso);
                            updCmd.Parameters.AddWithValue("$app", payload.SourceApp ?? string.Empty);
                            updCmd.Parameters.AddWithValue("$id", existingId);
                            updCmd.ExecuteNonQuery();

                            tx.Commit();
                            resultId = existingId;
                        }
                    }

                    if (!resultId.HasValue)
                    {
                        string? imageRelPath = null;
                        long byteSize;
                        string previewText;
                        string filePathsJson = "[]";

                        switch (payload.Kind)
                        {
                            case ClipboardItemKind.Text:
                                byteSize = Encoding.UTF8.GetByteCount(payload.TextContent);
                                previewText = BuildTextPreview(payload.TextContent);
                                break;
                            case ClipboardItemKind.Image:
                                Directory.CreateDirectory(_paths.ClipboardImagesDirectory);
                                imageRelPath = $"{hash[..16]}.png";
                                var fullImgPath = Path.Combine(_paths.ClipboardImagesDirectory, imageRelPath);
                                if (!File.Exists(fullImgPath))
                                {
                                    var tmpImgPath = $"{fullImgPath}.{Guid.NewGuid():N}.tmp";
                                    File.WriteAllBytes(tmpImgPath, payload.ImagePngBytes!);
                                    File.Move(tmpImgPath, fullImgPath, overwrite: true);
                                    createdImagePath = fullImgPath;
                                }

                                byteSize = payload.ImagePngBytes!.Length;
                                previewText = $"图片 {payload.ImageWidth} × {payload.ImageHeight}";
                                break;
                            case ClipboardItemKind.Files:
                                filePathsJson = payload.SerializeFilePaths();
                                byteSize = ComputeTotalFileSize(payload.FilePaths);
                                previewText = BuildFilesPreview(payload.FilePaths);
                                break;
                            default:
                                return null;
                        }

                        long insertedId;
                        using (var insCmd = _connection.CreateCommand())
                        {
                            insCmd.Transaction = tx;
                            insCmd.CommandText = """
                                INSERT INTO clipboard_items (
                                    kind, text_content, preview_text, file_paths_json,
                                    image_rel_path, image_width, image_height, byte_size,
                                    content_hash, source_app, is_favorite, created_at_utc, updated_at_utc
                                )
                                VALUES (
                                    $kind, $text, $preview, $files,
                                    $imgPath, $imgW, $imgH, $bytes,
                                    $hash, $app, 0, $now, $now
                                );
                                SELECT last_insert_rowid();
                                """;
                            insCmd.Parameters.AddWithValue("$kind", (int)payload.Kind);
                            insCmd.Parameters.AddWithValue("$text", payload.TextContent ?? string.Empty);
                            insCmd.Parameters.AddWithValue("$preview", previewText);
                            insCmd.Parameters.AddWithValue("$files", filePathsJson);
                            insCmd.Parameters.AddWithValue("$imgPath", (object?)imageRelPath ?? DBNull.Value);
                            insCmd.Parameters.AddWithValue("$imgW", payload.ImageWidth);
                            insCmd.Parameters.AddWithValue("$imgH", payload.ImageHeight);
                            insCmd.Parameters.AddWithValue("$bytes", byteSize);
                            insCmd.Parameters.AddWithValue("$hash", hash);
                            insCmd.Parameters.AddWithValue("$app", payload.SourceApp ?? string.Empty);
                            insCmd.Parameters.AddWithValue("$now", nowIso);
                            insertedId = (long)insCmd.ExecuteScalar()!;
                        }

                        prunedImages = PruneNonFavoritesLocked(tx, Math.Max(1, maxNonFavoriteItems));
                        tx.Commit();
                        resultId = insertedId;
                    }
                }
                catch
                {
                    try { tx.Rollback(); } catch { }
                    if (createdImagePath is not null)
                    {
                        try { if (File.Exists(createdImagePath)) File.Delete(createdImagePath); } catch { }
                    }
                    throw;
                }
            }

            if (prunedImages is not null)
            {
                foreach (var img in prunedImages)
                {
                    TryDeleteUnreferencedImageLocked(img);
                }
            }

            return resultId.HasValue ? GetByIdLocked(resultId.Value) : null;
        }
    }

    public IReadOnlyList<ClipboardRecord> Query(ClipboardFilterKind filter, string? searchText, int limit = 200)
    {
        lock (_dbLock)
        {
            if (IsDisabledDueToCorruption || _connection is null) return [];

            var trimmedSearch = (searchText ?? string.Empty).Trim();
            var hasSearch = !string.IsNullOrEmpty(trimmedSearch);

            var whereParts = new List<string>();
            switch (filter)
            {
                case ClipboardFilterKind.Text:
                    whereParts.Add("i.kind = 0");
                    break;
                case ClipboardFilterKind.Image:
                    whereParts.Add("i.kind = 1");
                    break;
                case ClipboardFilterKind.Files:
                    whereParts.Add("i.kind = 2");
                    break;
                case ClipboardFilterKind.Favorites:
                    whereParts.Add("i.is_favorite = 1");
                    break;
            }

            using var cmd = _connection.CreateCommand();
            if (hasSearch)
            {
                // Combine FTS5 match (fast tokenized search) with LIKE substring match (CJK / path segments)
                var ftsQuery = BuildSafeFtsQuery(trimmedSearch);
                var likePattern = $"%{EscapeLike(trimmedSearch)}%";
                cmd.Parameters.AddWithValue("$like", likePattern);

                if (!string.IsNullOrEmpty(ftsQuery))
                {
                    cmd.Parameters.AddWithValue("$fts", ftsQuery);
                    whereParts.Add("""
                        (
                            i.id IN (SELECT rowid FROM clipboard_fts WHERE clipboard_fts MATCH $fts)
                            OR i.text_content LIKE $like ESCAPE '\'
                            OR i.preview_text LIKE $like ESCAPE '\'
                            OR i.file_paths_json LIKE $like ESCAPE '\'
                            OR i.source_app LIKE $like ESCAPE '\'
                        )
                        """);
                }
                else
                {
                    whereParts.Add("""
                        (
                            i.text_content LIKE $like ESCAPE '\'
                            OR i.preview_text LIKE $like ESCAPE '\'
                            OR i.file_paths_json LIKE $like ESCAPE '\'
                            OR i.source_app LIKE $like ESCAPE '\'
                        )
                        """);
                }
            }

            var whereClause = whereParts.Count > 0 ? "WHERE " + string.Join(" AND ", whereParts) : string.Empty;
            cmd.CommandText = $"""
                SELECT i.id, i.kind, i.text_content, i.preview_text, i.file_paths_json,
                       i.image_rel_path, i.image_width, i.image_height, i.byte_size,
                       i.content_hash, i.source_app, i.is_favorite, i.created_at_utc, i.updated_at_utc
                FROM clipboard_items i
                {whereClause}
                ORDER BY i.updated_at_utc DESC, i.id DESC
                LIMIT $limit;
                """;
            cmd.Parameters.AddWithValue("$limit", limit);

            var list = new List<ClipboardRecord>();
            using var reader = cmd.ExecuteReader();
            while (reader.Read())
            {
                list.Add(ReadRecord(reader));
            }

            return list;
        }
    }

    public int GetTotalCount()
    {
        lock (_dbLock)
        {
            if (IsDisabledDueToCorruption || _connection is null) return 0;
            using var cmd = _connection.CreateCommand();
            cmd.CommandText = "SELECT COUNT(*) FROM clipboard_items;";
            return Convert.ToInt32(cmd.ExecuteScalar(), CultureInfo.InvariantCulture);
        }
    }

    public bool SetFavorite(long id, bool isFavorite)
    {
        lock (_dbLock)
        {
            if (IsDisabledDueToCorruption || _connection is null) return false;
            using var cmd = _connection.CreateCommand();
            cmd.CommandText = "UPDATE clipboard_items SET is_favorite = $fav WHERE id = $id;";
            cmd.Parameters.AddWithValue("$fav", isFavorite ? 1 : 0);
            cmd.Parameters.AddWithValue("$id", id);
            return cmd.ExecuteNonQuery() > 0;
        }
    }

    public bool Delete(long id)
    {
        lock (_dbLock)
        {
            if (IsDisabledDueToCorruption || _connection is null) return false;

            string? relPath = null;
            using (var sel = _connection.CreateCommand())
            {
                sel.CommandText = "SELECT image_rel_path FROM clipboard_items WHERE id = $id;";
                sel.Parameters.AddWithValue("$id", id);
                var obj = sel.ExecuteScalar();
                if (obj is string s) relPath = s;
            }

            using var del = _connection.CreateCommand();
            del.CommandText = "DELETE FROM clipboard_items WHERE id = $id;";
            del.Parameters.AddWithValue("$id", id);
            var affected = del.ExecuteNonQuery() > 0;

            if (affected && !string.IsNullOrEmpty(relPath))
            {
                TryDeleteUnreferencedImageLocked(relPath);
            }

            return affected;
        }
    }

    public int ClearNonFavorites()
    {
        lock (_dbLock)
        {
            if (IsDisabledDueToCorruption || _connection is null) return 0;

            var images = new List<string>();
            using (var sel = _connection.CreateCommand())
            {
                sel.CommandText = "SELECT image_rel_path FROM clipboard_items WHERE is_favorite = 0 AND image_rel_path IS NOT NULL;";
                using var r = sel.ExecuteReader();
                while (r.Read())
                {
                    if (!r.IsDBNull(0)) images.Add(r.GetString(0));
                }
            }

            using var del = _connection.CreateCommand();
            del.CommandText = "DELETE FROM clipboard_items WHERE is_favorite = 0;";
            var count = del.ExecuteNonQuery();

            foreach (var img in images)
            {
                TryDeleteUnreferencedImageLocked(img);
            }

            return count;
        }
    }

    public string? GetFullImagePath(ClipboardRecord record)
    {
        if (string.IsNullOrWhiteSpace(record.ImageRelativePath)) return null;
        var full = Path.Combine(_paths.ClipboardImagesDirectory, record.ImageRelativePath);
        return File.Exists(full) ? full : null;
    }

    private SqliteConnection OpenConnection()
    {
        var csb = new SqliteConnectionStringBuilder
        {
            DataSource = _paths.ClipboardDbPath,
            Mode = SqliteOpenMode.ReadWriteCreate,
            Pooling = false
        };
        var conn = new SqliteConnection(csb.ToString());
        conn.Open();
        return conn;
    }

    private static bool VerifyDatabaseIntegrity(SqliteConnection conn)
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "PRAGMA quick_check;";
        var result = cmd.ExecuteScalar()?.ToString();
        return string.Equals(result, "ok", StringComparison.OrdinalIgnoreCase);
    }

    private static void EnsureSchema(SqliteConnection conn)
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            PRAGMA busy_timeout = 5000;
            PRAGMA journal_mode = WAL;
            PRAGMA synchronous = NORMAL;

            CREATE TABLE IF NOT EXISTS clipboard_items (
                id INTEGER PRIMARY KEY AUTOINCREMENT,
                kind INTEGER NOT NULL,
                text_content TEXT NOT NULL DEFAULT '',
                preview_text TEXT NOT NULL DEFAULT '',
                file_paths_json TEXT NOT NULL DEFAULT '[]',
                image_rel_path TEXT NULL,
                image_width INTEGER NOT NULL DEFAULT 0,
                image_height INTEGER NOT NULL DEFAULT 0,
                byte_size INTEGER NOT NULL DEFAULT 0,
                content_hash TEXT NOT NULL UNIQUE,
                source_app TEXT NOT NULL DEFAULT '',
                is_favorite INTEGER NOT NULL DEFAULT 0,
                created_at_utc TEXT NOT NULL,
                updated_at_utc TEXT NOT NULL
            );

            CREATE INDEX IF NOT EXISTS idx_clipboard_updated ON clipboard_items(updated_at_utc DESC);
            CREATE INDEX IF NOT EXISTS idx_clipboard_kind ON clipboard_items(kind, updated_at_utc DESC);
            CREATE INDEX IF NOT EXISTS idx_clipboard_fav ON clipboard_items(is_favorite, updated_at_utc DESC);

            CREATE VIRTUAL TABLE IF NOT EXISTS clipboard_fts USING fts5(
                preview_text,
                text_content,
                file_paths_json,
                source_app,
                content='clipboard_items',
                content_rowid='id',
                tokenize='unicode61'
            );

            CREATE TRIGGER IF NOT EXISTS clipboard_items_ai AFTER INSERT ON clipboard_items BEGIN
                INSERT INTO clipboard_fts(rowid, preview_text, text_content, file_paths_json, source_app)
                VALUES (new.id, new.preview_text, new.text_content, new.file_paths_json, new.source_app);
            END;

            CREATE TRIGGER IF NOT EXISTS clipboard_items_ad AFTER DELETE ON clipboard_items BEGIN
                INSERT INTO clipboard_fts(clipboard_fts, rowid, preview_text, text_content, file_paths_json, source_app)
                VALUES ('delete', old.id, old.preview_text, old.text_content, old.file_paths_json, old.source_app);
            END;

            CREATE TRIGGER IF NOT EXISTS clipboard_items_au AFTER UPDATE ON clipboard_items BEGIN
                INSERT INTO clipboard_fts(clipboard_fts, rowid, preview_text, text_content, file_paths_json, source_app)
                VALUES ('delete', old.id, old.preview_text, old.text_content, old.file_paths_json, old.source_app);
                INSERT INTO clipboard_fts(rowid, preview_text, text_content, file_paths_json, source_app)
                VALUES (new.id, new.preview_text, new.text_content, new.file_paths_json, new.source_app);
            END;
            """;
        cmd.ExecuteNonQuery();
    }

    private void HandleCorruption(string message)
    {
        IsDisabledDueToCorruption = true;
        CorruptionWarning = message;

        try
        {
            if (File.Exists(_paths.ClipboardDbPath))
            {
                var stamp = DateTime.Now.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture);
                File.Copy(_paths.ClipboardDbPath, $"{_paths.ClipboardDbPath}.corrupt.{stamp}", overwrite: true);
            }
        }
        catch (Exception ex)
        {
            _logger.Error("ClipboardDb", "Failed to back up corrupted clipboard.db", ex);
        }
    }

    private List<string> PruneNonFavoritesLocked(SqliteTransaction tx, int maxNonFavoriteItems)
    {
        var toDeleteIds = new List<long>();
        var toDeleteImages = new List<string>();

        using (var sel = _connection!.CreateCommand())
        {
            sel.Transaction = tx;
            sel.CommandText = """
                SELECT id, image_rel_path
                FROM clipboard_items
                WHERE is_favorite = 0
                ORDER BY updated_at_utc DESC, id DESC
                LIMIT -1 OFFSET $keep;
                """;
            sel.Parameters.AddWithValue("$keep", maxNonFavoriteItems);
            using var reader = sel.ExecuteReader();
            while (reader.Read())
            {
                toDeleteIds.Add(reader.GetInt64(0));
                if (!reader.IsDBNull(1))
                {
                    toDeleteImages.Add(reader.GetString(1));
                }
            }
        }

        if (toDeleteIds.Count == 0) return toDeleteImages;

        using var del = _connection.CreateCommand();
        del.Transaction = tx;
        del.CommandText = $"DELETE FROM clipboard_items WHERE id IN ({string.Join(",", toDeleteIds)});";
        del.ExecuteNonQuery();
        return toDeleteImages;
    }

    private void TryDeleteUnreferencedImageLocked(string imageRelPath)
    {
        if (IsDisabledDueToCorruption || _connection is null || string.IsNullOrWhiteSpace(imageRelPath)) return;

        using var check = _connection.CreateCommand();
        check.CommandText = "SELECT COUNT(*) FROM clipboard_items WHERE image_rel_path = $path;";
        check.Parameters.AddWithValue("$path", imageRelPath);
        var remaining = Convert.ToInt32(check.ExecuteScalar(), CultureInfo.InvariantCulture);
        if (remaining > 0) return;

        try
        {
            var full = Path.Combine(_paths.ClipboardImagesDirectory, imageRelPath);
            if (File.Exists(full))
            {
                File.Delete(full);
            }
        }
        catch
        {
            // Best-effort cleanup of unreferenced image file.
        }
    }

    private ClipboardRecord? GetByIdLocked(long id)
    {
        if (_connection is null) return null;
        using var cmd = _connection.CreateCommand();
        cmd.CommandText = """
            SELECT id, kind, text_content, preview_text, file_paths_json,
                   image_rel_path, image_width, image_height, byte_size,
                   content_hash, source_app, is_favorite, created_at_utc, updated_at_utc
            FROM clipboard_items
            WHERE id = $id;
            """;
        cmd.Parameters.AddWithValue("$id", id);
        using var reader = cmd.ExecuteReader();
        return reader.Read() ? ReadRecord(reader) : null;
    }

    private static ClipboardRecord ReadRecord(SqliteDataReader r)
    {
        var filesJson = r.GetString(4);
        IReadOnlyList<string> files;
        try
        {
            files = JsonSerializer.Deserialize<List<string>>(filesJson) ?? [];
        }
        catch
        {
            files = [];
        }

        return new ClipboardRecord(
            Id: r.GetInt64(0),
            Kind: (ClipboardItemKind)r.GetInt32(1),
            TextContent: r.GetString(2),
            PreviewText: r.GetString(3),
            FilePaths: files,
            ImageRelativePath: r.IsDBNull(5) ? null : r.GetString(5),
            ImageWidth: r.GetInt32(6),
            ImageHeight: r.GetInt32(7),
            ByteSize: r.GetInt64(8),
            ContentHash: r.GetString(9),
            SourceApp: r.GetString(10),
            IsFavorite: r.GetInt32(11) != 0,
            CreatedAtUtc: DateTimeOffset.Parse(r.GetString(12), CultureInfo.InvariantCulture),
            UpdatedAtUtc: DateTimeOffset.Parse(r.GetString(13), CultureInfo.InvariantCulture));
    }

    public static string ComputeContentHash(ClipboardCapturePayload payload)
    {
        if (payload.Kind == ClipboardItemKind.Image)
        {
            using var hasher = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            hasher.AppendData("I:"u8);
            if (payload.ImagePngBytes is { Length: > 0 } imgBytes)
            {
                hasher.AppendData(imgBytes);
            }

            return Convert.ToHexString(hasher.GetHashAndReset());
        }

        byte[] input = payload.Kind switch
        {
            ClipboardItemKind.Text => Encoding.UTF8.GetBytes("T:" + payload.TextContent),
            ClipboardItemKind.Files => Encoding.UTF8.GetBytes("F:" + string.Join("\n", payload.FilePaths.OrderBy(p => p, StringComparer.OrdinalIgnoreCase))),
            _ => []
        };

        return Convert.ToHexString(SHA256.HashData(input));
    }

    private static string BuildTextPreview(string text)
    {
        var normalized = text.Replace("\r\n", " ").Replace('\n', ' ').Replace('\r', ' ').Trim();
        return normalized.Length > 240 ? normalized[..240] : normalized;
    }

    private static string BuildFilesPreview(IReadOnlyList<string> paths)
    {
        if (paths.Count == 0) return string.Empty;
        var firstName = Path.GetFileName(paths[0].TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
        if (string.IsNullOrWhiteSpace(firstName)) firstName = paths[0];
        return paths.Count == 1 ? firstName : $"{firstName} 等 {paths.Count} 项";
    }

    private static long ComputeTotalFileSize(IReadOnlyList<string> paths)
    {
        long total = 0;
        foreach (var p in paths)
        {
            try
            {
                if (File.Exists(p)) total += new FileInfo(p).Length;
            }
            catch
            {
            }
        }

        return total;
    }

    private static string BuildSafeFtsQuery(string raw)
    {
        var tokens = raw.Split([' ', '\t', '\r', '\n'], StringSplitOptions.RemoveEmptyEntries);
        var safe = new List<string>(tokens.Length);
        foreach (var tok in tokens)
        {
            var cleaned = new string(tok.Where(c => char.IsLetterOrDigit(c) || c == '_').ToArray());
            if (cleaned.Length >= 2)
            {
                safe.Add($"\"{cleaned}\"*");
            }
        }

        return string.Join(" AND ", safe);
    }

    private static string EscapeLike(string value) =>
        value.Replace("\\", "\\\\").Replace("%", "\\%").Replace("_", "\\_");

    public void Dispose()
    {
        lock (_dbLock)
        {
            if (_connection is not null)
            {
                try
                {
                    using var cmd = _connection.CreateCommand();
                    cmd.CommandText = "PRAGMA wal_checkpoint(TRUNCATE);";
                    cmd.ExecuteNonQuery();
                }
                catch
                {
                }

                _connection.Dispose();
                _connection = null;
            }
        }
    }
}
