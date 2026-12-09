using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using STool.Platform.Windows.Clipboard;
using Windows.Win32;
using Windows.Win32.Foundation;
using Windows.Win32.Graphics.Gdi;
using Windows.Win32.UI.WindowsAndMessaging;

namespace STool.Platform.Windows.Capture;

public sealed record PhysicalRect(int X, int Y, int Width, int Height)
{
    public int Right => X + Width;
    public int Bottom => Y + Height;
    public bool Contains(int px, int py) => px >= X && py >= Y && px < Right && py < Bottom;
}

public sealed class CapturedDesktopFrame
{
    public CapturedDesktopFrame(byte[] bgraPixels, int width, int height, int virtualLeft, int virtualTop)
    {
        BgraPixels = bgraPixels;
        Width = width;
        Height = height;
        VirtualLeft = virtualLeft;
        VirtualTop = virtualTop;
    }

    public byte[] BgraPixels { get; }
    public int Width { get; }
    public int Height { get; }
    public int VirtualLeft { get; }
    public int VirtualTop { get; }

    public (byte R, byte G, byte B) SampleRgb(int x, int y)
    {
        var cx = Math.Clamp(x, 0, Width - 1);
        var cy = Math.Clamp(y, 0, Height - 1);
        var idx = (cy * Width + cx) * 4;
        return (BgraPixels[idx + 2], BgraPixels[idx + 1], BgraPixels[idx]);
    }

    public byte[] CropBgra(PhysicalRect rect)
    {
        var x = Math.Clamp(rect.X, 0, Width - 1);
        var y = Math.Clamp(rect.Y, 0, Height - 1);
        var w = Math.Clamp(rect.Width, 1, Width - x);
        var h = Math.Clamp(rect.Height, 1, Height - y);

        var output = new byte[w * h * 4];
        var srcStride = Width * 4;
        var dstStride = w * 4;

        for (var row = 0; row < h; row++)
        {
            Buffer.BlockCopy(BgraPixels, (y + row) * srcStride + x * 4, output, row * dstStride, dstStride);
        }

        return output;
    }

    public static byte[] EncodeBgraToPng(byte[] bgra, int width, int height)
    {
        var rgba = new byte[bgra.Length];
        for (var i = 0; i < bgra.Length; i += 4)
        {
            rgba[i] = bgra[i + 2];
            rgba[i + 1] = bgra[i + 1];
            rgba[i + 2] = bgra[i];
            rgba[i + 3] = 255;
        }

        return DibPngCodec.EncodeRgbaToPng(rgba, width, height);
    }

    public static byte[] EncodeBgraToJpegOrPng(byte[] bgra, int width, int height, float quality = 0.88f)
    {
        if (DibPngCodec.TryEncodeBgraToJpeg(bgra, width, height, out var jpeg, quality))
        {
            return jpeg;
        }

        return EncodeBgraToPng(bgra, width, height);
    }

    public static (byte[] Bgra, int Width, int Height) DownscaleIfNeeded(byte[] bgra, int width, int height, int maxEdge = 1920)
    {
        if (width <= maxEdge && height <= maxEdge)
        {
            return (bgra, width, height);
        }

        var scale = Math.Min((double)maxEdge / width, (double)maxEdge / height);
        var dstW = Math.Max(1, (int)Math.Round(width * scale));
        var dstH = Math.Max(1, (int)Math.Round(height * scale));
        var dst = new byte[dstW * dstH * 4];

        for (var dy = 0; dy < dstH; dy++)
        {
            var sy = Math.Min(height - 1, (int)(dy / scale));
            var srcRow = sy * width * 4;
            var dstRow = dy * dstW * 4;
            for (var dx = 0; dx < dstW; dx++)
            {
                var sx = Math.Min(width - 1, (int)(dx / scale));
                var s = srcRow + sx * 4;
                var d = dstRow + dx * 4;
                dst[d] = bgra[s];
                dst[d + 1] = bgra[s + 1];
                dst[d + 2] = bgra[s + 2];
                dst[d + 3] = 255;
            }
        }

        return (dst, dstW, dstH);
    }
}

/// <summary>
/// Fast off-UI-thread virtual-screen capture using a reusable pre-allocated DIB section
/// to avoid repeated large allocations and page-fault stalls (ARCHITECTURE.md §2.2).
/// </summary>
public sealed class ScreenCaptureService : IDisposable
{
    private static readonly TimeSpan IdleBufferReleaseDelay = TimeSpan.FromMinutes(3);

    private readonly object _lock = new();
    private HBITMAP _cachedBitmap;
    private unsafe void* _cachedBits;
    private int _cachedWidth;
    private int _cachedHeight;
    private Timer? _idleReleaseTimer;
    private bool _disposed;

    public Task<CapturedDesktopFrame> CaptureVirtualScreenAsync(CancellationToken cancellationToken = default) =>
        Task.Run(CaptureVirtualScreenSync, cancellationToken);

    public unsafe CapturedDesktopFrame CaptureVirtualScreenSync()
    {
        lock (_lock)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);

            var vLeft = PInvoke.GetSystemMetrics(SYSTEM_METRICS_INDEX.SM_XVIRTUALSCREEN);
            var vTop = PInvoke.GetSystemMetrics(SYSTEM_METRICS_INDEX.SM_YVIRTUALSCREEN);
            var vWidth = PInvoke.GetSystemMetrics(SYSTEM_METRICS_INDEX.SM_CXVIRTUALSCREEN);
            var vHeight = PInvoke.GetSystemMetrics(SYSTEM_METRICS_INDEX.SM_CYVIRTUALSCREEN);
            if (vWidth <= 0 || vHeight <= 0)
            {
                throw new InvalidOperationException("当前无法获取桌面画面（可能处于锁屏或无活动显示会话）。");
            }

            var screenDc = PInvoke.GetDC(HWND.Null);
            if (screenDc.IsNull)
            {
                throw new InvalidOperationException("无法获取屏幕设备上下文（GetDC 失败）。");
            }

            HDC memDc = default;
            HGDIOBJ oldObj = default;
            try
            {
                memDc = PInvoke.CreateCompatibleDC(screenDc);
                if (memDc.IsNull)
                {
                    throw new InvalidOperationException("无法创建兼容绘图上下文。");
                }

                EnsureReusableDibLocked(memDc, vWidth, vHeight);

                oldObj = PInvoke.SelectObject(memDc, new HGDIOBJ(_cachedBitmap.Value));
                if (oldObj.IsNull || (nint)oldObj.Value == -1)
                {
                    oldObj = default;
                    throw new InvalidOperationException("无法绑定抓屏位图到绘图上下文。");
                }

                const ROP_CODE captureRop = ROP_CODE.SRCCOPY | ROP_CODE.CAPTUREBLT;
                if (!PInvoke.BitBlt(memDc, 0, 0, vWidth, vHeight, screenDc, vLeft, vTop, captureRop))
                {
                    throw new InvalidOperationException($"屏幕抓帧失败（Win32={Marshal.GetLastWin32Error()}）。");
                }

                var pixelCount = vWidth * vHeight;
                var copy = new byte[pixelCount * 4];
                CopyWithOpaqueAlpha((uint*)_cachedBits, copy, pixelCount);

                ScheduleIdleBufferReleaseLocked();
                return new CapturedDesktopFrame(copy, vWidth, vHeight, vLeft, vTop);
            }
            finally
            {
                if (!memDc.IsNull)
                {
                    if (!oldObj.IsNull) PInvoke.SelectObject(memDc, oldObj);
                    PInvoke.DeleteDC(memDc);
                }

                _ = PInvoke.ReleaseDC(HWND.Null, screenDc);
            }
        }
    }

    private void ScheduleIdleBufferReleaseLocked()
    {
        if (_disposed) return;

        if (_idleReleaseTimer is null)
        {
            _idleReleaseTimer = new Timer(_ =>
            {
                lock (_lock)
                {
                    ReleaseCachedBitmapLocked();
                }
            }, null, IdleBufferReleaseDelay, Timeout.InfiniteTimeSpan);
        }
        else
        {
            _idleReleaseTimer.Change(IdleBufferReleaseDelay, Timeout.InfiniteTimeSpan);
        }
    }

    private unsafe void EnsureReusableDibLocked(HDC memDc, int width, int height)
    {
        if (!_cachedBitmap.IsNull && _cachedWidth == width && _cachedHeight == height && _cachedBits is not null)
        {
            return;
        }

        ReleaseCachedBitmapLocked();

        var bmi = new BITMAPINFO
        {
            bmiHeader = new BITMAPINFOHEADER
            {
                biSize = (uint)Marshal.SizeOf<BITMAPINFOHEADER>(),
                biWidth = width,
                biHeight = -height, // top-down DIB
                biPlanes = 1,
                biBitCount = 32,
                biCompression = 0 // BI_RGB
            }
        };

        void* bits = null;
        var hBmp = PInvoke.CreateDIBSection(memDc, &bmi, DIB_USAGE.DIB_RGB_COLORS, &bits, HANDLE.Null, 0);
        if (hBmp.IsNull || bits is null)
        {
            throw new InvalidOperationException($"无法分配抓屏 DIB 缓冲（Win32={Marshal.GetLastWin32Error()}）。");
        }

        _cachedBitmap = hBmp;
        _cachedBits = bits;
        _cachedWidth = width;
        _cachedHeight = height;
    }

    private unsafe void ReleaseCachedBitmapLocked()
    {
        if (!_cachedBitmap.IsNull)
        {
            PInvoke.DeleteObject(new HGDIOBJ(_cachedBitmap.Value));
            _cachedBitmap = default;
            _cachedBits = null;
            _cachedWidth = 0;
            _cachedHeight = 0;
        }
    }

    private static unsafe void CopyWithOpaqueAlpha(uint* src, byte[] destination, int pixelCount)
    {
        const uint alphaMask = 0xFF000000u;
        fixed (byte* dstBytes = destination)
        {
            var dst = (uint*)dstBytes;
            var i = 0;

            if (Vector.IsHardwareAccelerated)
            {
                var vecLen = Vector<uint>.Count;
                var maskVec = new Vector<uint>(alphaMask);
                var limit = pixelCount - vecLen;
                for (; i <= limit; i += vecLen)
                {
                    var v = Unsafe.ReadUnaligned<Vector<uint>>(src + i);
                    Unsafe.WriteUnaligned(dst + i, v | maskVec);
                }
            }

            for (; i < pixelCount; i++)
            {
                dst[i] = src[i] | alphaMask;
            }
        }
    }

    public void Dispose()
    {
        lock (_lock)
        {
            if (_disposed) return;
            _disposed = true;
            _idleReleaseTimer?.Dispose();
            _idleReleaseTimer = null;
            ReleaseCachedBitmapLocked();
        }
    }
}
