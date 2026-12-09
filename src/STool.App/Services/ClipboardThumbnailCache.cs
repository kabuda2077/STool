using System.Collections.Concurrent;
using Avalonia.Media.Imaging;

namespace STool.App.Services;

/// <summary>
/// Thread-safe, bounded LRU cache with deduplicated off-UI-thread decoding for clipboard image thumbnails.
/// </summary>
public sealed class ClipboardThumbnailCache : IDisposable
{
    private const int DefaultCapacity = 256;
    private const int ThumbnailDecodeWidth = 120;

    private readonly int _capacity;
    private readonly object _lruLock = new();
    private readonly Dictionary<string, LinkedListNode<CacheEntry>> _map = new(StringComparer.OrdinalIgnoreCase);
    private readonly LinkedList<CacheEntry> _lru = new();
    private readonly ConcurrentDictionary<string, Task<Bitmap?>> _inFlight = new(StringComparer.OrdinalIgnoreCase);
    private readonly SemaphoreSlim _decodeGate = new(4, 4);
    private bool _disposed;

    public ClipboardThumbnailCache(int capacity = DefaultCapacity)
    {
        _capacity = Math.Max(32, capacity);
    }

    public bool TryGet(string path, out Bitmap? bitmap)
    {
        bitmap = null;
        if (string.IsNullOrWhiteSpace(path)) return false;

        lock (_lruLock)
        {
            if (_disposed || !_map.TryGetValue(path, out var node))
            {
                return false;
            }

            _lru.Remove(node);
            _lru.AddFirst(node);
            bitmap = node.Value.Bitmap;
            return true;
        }
    }

    public async Task<Bitmap?> GetOrLoadAsync(string path, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(path) || _disposed || cancellationToken.IsCancellationRequested) return null;
        if (TryGet(path, out var cached)) return cached;

        var task = _inFlight.GetOrAdd(path, p => LoadCoreAsync(p, cancellationToken));
        try
        {
            return await task.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return null;
        }
    }

    public void Remove(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return;

        lock (_lruLock)
        {
            if (_map.Remove(path, out var node))
            {
                _lru.Remove(node);
            }
        }
    }

    public void PruneMissingFiles()
    {
        List<string> snapshot;
        lock (_lruLock)
        {
            if (_disposed || _map.Count == 0) return;
            snapshot = [.. _map.Keys];
        }

        List<string>? missing = null;
        foreach (var path in snapshot)
        {
            if (!File.Exists(path))
            {
                missing ??= [];
                missing.Add(path);
            }
        }

        if (missing is null) return;

        lock (_lruLock)
        {
            if (_disposed) return;
            foreach (var path in missing)
            {
                if (_map.Remove(path, out var node))
                {
                    _lru.Remove(node);
                }
            }
        }
    }

    private async Task<Bitmap?> LoadCoreAsync(string path, CancellationToken cancellationToken)
    {
        var acquired = false;
        try
        {
            await _decodeGate.WaitAsync(cancellationToken).ConfigureAwait(false);
            acquired = true;
            if (_disposed || cancellationToken.IsCancellationRequested || !File.Exists(path)) return null;

            var bmp = await Task.Run(() => DecodeThumbnail(path), cancellationToken).ConfigureAwait(false);
            if (bmp is null) return null;

            lock (_lruLock)
            {
                if (_disposed)
                {
                    bmp.Dispose();
                    return null;
                }

                if (_map.TryGetValue(path, out var existing))
                {
                    _lru.Remove(existing);
                    _lru.AddFirst(existing);
                    bmp.Dispose();
                    return existing.Value.Bitmap;
                }

                var node = new LinkedListNode<CacheEntry>(new CacheEntry(path, bmp));
                _lru.AddFirst(node);
                _map[path] = node;

                while (_lru.Count > _capacity && _lru.Last is { } tail)
                {
                    _lru.RemoveLast();
                    _map.Remove(tail.Value.Path);
                    // Intentionally let GC reclaim evicted bitmaps once Avalonia's render thread releases them.
                }
            }

            return bmp;
        }
        catch
        {
            return null;
        }
        finally
        {
            _inFlight.TryRemove(path, out _);
            if (acquired)
            {
                try { _decodeGate.Release(); } catch (ObjectDisposedException) { }
            }
        }
    }

    private static Bitmap? DecodeThumbnail(string path)
    {
        try
        {
            using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            return Bitmap.DecodeToWidth(fs, ThumbnailDecodeWidth);
        }
        catch
        {
            return null;
        }
    }

    public void Dispose()
    {
        lock (_lruLock)
        {
            if (_disposed) return;
            _disposed = true;

            foreach (var entry in _lru)
            {
                entry.Bitmap.Dispose();
            }

            _lru.Clear();
            _map.Clear();
        }

        _decodeGate.Dispose();
    }

    private readonly record struct CacheEntry(string Path, Bitmap Bitmap);
}
