using System.Buffers.Binary;
using System.IO.Compression;
using System.Runtime.InteropServices.WindowsRuntime;
using Windows.Foundation;
using Windows.Graphics.Imaging;
using Windows.Storage.Streams;

namespace STool.Platform.Windows.Clipboard;

/// <summary>
/// Pure managed DIB (CF_DIB / CF_DIBV5) to PNG encoder, PNG header reader,
/// and WinRT WIC PNG to standard 32bpp CF_DIB converter for universal Windows paste compatibility.
/// </summary>
internal static class DibPngCodec
{
    public static bool TryConvertPngToDib(byte[] pngBytes, out byte[] dibBytes)
    {
        dibBytes = [];
        if (pngBytes.Length < 24) return false;

        try
        {
            using var ras = new InMemoryRandomAccessStream();
            ras.WriteAsync(pngBytes.AsBuffer()).AsTask().GetAwaiter().GetResult();
            ras.Seek(0);

            var decoder = BitmapDecoder.CreateAsync(ras).AsTask().GetAwaiter().GetResult();
            var width = (int)decoder.PixelWidth;
            var height = (int)decoder.PixelHeight;
            if (width <= 0 || height <= 0) return false;

            var pixelData = decoder.GetPixelDataAsync(
                BitmapPixelFormat.Bgra8,
                BitmapAlphaMode.Straight,
                new BitmapTransform(),
                ExifOrientationMode.IgnoreExifOrientation,
                ColorManagementMode.DoNotColorManage).AsTask().GetAwaiter().GetResult();

            var bgra = pixelData.DetachPixelData();
            var stride = width * 4;
            if (bgra.Length < stride * height) return false;

            // Build standard 40-byte BITMAPINFOHEADER + bottom-up 32bpp BGRA pixels (universal CF_DIB)
            var dib = new byte[40 + stride * height];
            BinaryPrimitives.WriteInt32LittleEndian(dib.AsSpan(0, 4), 40);
            BinaryPrimitives.WriteInt32LittleEndian(dib.AsSpan(4, 4), width);
            BinaryPrimitives.WriteInt32LittleEndian(dib.AsSpan(8, 4), height); // positive = bottom-up (widest app support)
            BinaryPrimitives.WriteUInt16LittleEndian(dib.AsSpan(12, 2), 1);   // planes
            BinaryPrimitives.WriteUInt16LittleEndian(dib.AsSpan(14, 2), 32);  // bpp
            BinaryPrimitives.WriteUInt32LittleEndian(dib.AsSpan(16, 4), 0);   // BI_RGB
            BinaryPrimitives.WriteInt32LittleEndian(dib.AsSpan(20, 4), stride * height);

            for (var y = 0; y < height; y++)
            {
                var srcRow = (height - 1 - y) * stride;
                var dstRow = 40 + y * stride;
                System.Buffer.BlockCopy(bgra, srcRow, dib, dstRow, stride);
            }

            dibBytes = dib;
            return true;
        }
        catch
        {
            return false;
        }
    }

    public static bool TryEncodeBgraToJpeg(byte[] bgra, int width, int height, out byte[] jpegBytes, float quality = 0.88f)
    {
        jpegBytes = [];
        if (width <= 0 || height <= 0 || bgra.Length < width * height * 4) return false;

        try
        {
            using var ras = new InMemoryRandomAccessStream();
            var props = new BitmapPropertySet
            {
                ["ImageQuality"] = new BitmapTypedValue(Math.Clamp(quality, 0.1f, 1.0f), PropertyType.Single)
            };

            var encoder = BitmapEncoder.CreateAsync(BitmapEncoder.JpegEncoderId, ras, props)
                .AsTask().GetAwaiter().GetResult();
            encoder.SetPixelData(
                BitmapPixelFormat.Bgra8,
                BitmapAlphaMode.Ignore,
                (uint)width,
                (uint)height,
                96,
                96,
                bgra);
            encoder.FlushAsync().AsTask().GetAwaiter().GetResult();

            var size = (int)ras.Size;
            if (size <= 0) return false;

            ras.Seek(0);
            var output = new byte[size];
            var readBuf = ras.ReadAsync(output.AsBuffer(), (uint)size, InputStreamOptions.None)
                .AsTask().GetAwaiter().GetResult();
            if (readBuf.Length == 0) return false;

            jpegBytes = readBuf.Length == (uint)size ? output : output[..(int)readBuf.Length];
            return true;
        }
        catch
        {
            return false;
        }
    }
    public static bool TryReadPngDimensions(byte[] pngBytes, out int width, out int height)
    {
        width = 0;
        height = 0;
        if (pngBytes.Length < 24) return false;

        // PNG signature: 89 50 4E 47 0D 0A 1A 0A + IHDR
        if (pngBytes[0] != 0x89 || pngBytes[1] != 0x50 || pngBytes[2] != 0x4E || pngBytes[3] != 0x47)
            return false;

        width = BinaryPrimitives.ReadInt32BigEndian(pngBytes.AsSpan(16, 4));
        height = BinaryPrimitives.ReadInt32BigEndian(pngBytes.AsSpan(20, 4));
        return width > 0 && height > 0;
    }

    public static bool TryConvertDibToPng(ReadOnlySpan<byte> dib, out byte[] pngBytes, out int width, out int height)
    {
        pngBytes = [];
        width = 0;
        height = 0;

        if (dib.Length < 40) return false;

        var headerSize = BinaryPrimitives.ReadInt32LittleEndian(dib[0..4]);
        if (headerSize < 40 || dib.Length < headerSize) return false;

        width = BinaryPrimitives.ReadInt32LittleEndian(dib[4..8]);
        var rawHeight = BinaryPrimitives.ReadInt32LittleEndian(dib[8..12]);
        if (rawHeight == int.MinValue) return false;
        var topDown = rawHeight < 0;
        height = Math.Abs(rawHeight);
        var bpp = BinaryPrimitives.ReadUInt16LittleEndian(dib[14..16]);
        var compression = BinaryPrimitives.ReadUInt32LittleEndian(dib[16..20]);
        var clrUsed = BinaryPrimitives.ReadUInt32LittleEndian(dib[32..36]);

        if (width <= 1 || height <= 1 || width > 16384 || height > 16384) return false;
        if (bpp != 24 && bpp != 32) return false;
        // Support BI_RGB (0) and BI_BITFIELDS (3)
        if (compression != 0 && compression != 3) return false;

        var maskBytes = (compression == 3 && headerSize == 40) ? 12L : 0L;
        var paletteBytes = (long)clrUsed * 4L;
        var pixelOffsetLong = headerSize + maskBytes + paletteBytes;
        var stride = ((width * bpp + 31) / 32) * 4;
        if (pixelOffsetLong < headerSize || pixelOffsetLong > int.MaxValue || pixelOffsetLong + (long)stride * height > dib.Length)
        {
            return false;
        }

        var pixelOffset = (int)pixelOffsetLong;

        var rgba = new byte[width * height * 4];
        var anyNonZero = false;
        var hasAlphaNonZero = false;

        for (var y = 0; y < height; y++)
        {
            var srcRow = topDown ? y : (height - 1 - y);
            var srcOffset = pixelOffset + srcRow * stride;
            var dstOffset = y * width * 4;

            if (bpp == 32)
            {
                for (var x = 0; x < width; x++)
                {
                    var s = srcOffset + x * 4;
                    var d = dstOffset + x * 4;
                    var b = dib[s];
                    var g = dib[s + 1];
                    var r = dib[s + 2];
                    var a = dib[s + 3];
                    rgba[d] = r;
                    rgba[d + 1] = g;
                    rgba[d + 2] = b;
                    rgba[d + 3] = a;
                    if ((r | g | b | a) != 0) anyNonZero = true;
                    if (a != 0) hasAlphaNonZero = true;
                }
            }
            else
            {
                for (var x = 0; x < width; x++)
                {
                    var s = srcOffset + x * 3;
                    var d = dstOffset + x * 4;
                    var b = dib[s];
                    var g = dib[s + 1];
                    var r = dib[s + 2];
                    rgba[d] = r;
                    rgba[d + 1] = g;
                    rgba[d + 2] = b;
                    rgba[d + 3] = 255;
                    if ((r | g | b) != 0) anyNonZero = true;
                }
                hasAlphaNonZero = true;
            }
        }

        // Reject all-zero blank placeholder images.
        if (!anyNonZero) return false;

        // Many Win32 32bpp DIBs leave the alpha byte as 0 for opaque bitmaps.
        if (bpp == 32 && !hasAlphaNonZero)
        {
            for (var i = 3; i < rgba.Length; i += 4)
            {
                rgba[i] = 255;
            }
        }

        pngBytes = EncodeRgbaToPng(rgba, width, height);
        return true;
    }

    public static byte[] EncodeRgbaToPng(byte[] rgba, int width, int height)
    {
        using var ms = new MemoryStream(width * height);
        ms.Write([0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A]);

        Span<byte> ihdr = stackalloc byte[13];
        BinaryPrimitives.WriteInt32BigEndian(ihdr[0..4], width);
        BinaryPrimitives.WriteInt32BigEndian(ihdr[4..8], height);
        ihdr[8] = 8; // bit depth
        ihdr[9] = 6; // RGBA
        ihdr[10] = 0;
        ihdr[11] = 0;
        ihdr[12] = 0;
        WriteChunk(ms, "IHDR"u8, ihdr);

        byte[] compressed;
        using (var compMs = new MemoryStream())
        {
            using (var zlib = new ZLibStream(compMs, CompressionLevel.Fastest, leaveOpen: true))
            {
                var rowBytes = width * 4;
                for (var y = 0; y < height; y++)
                {
                    zlib.WriteByte(0); // filter type 0 (None)
                    zlib.Write(rgba, y * rowBytes, rowBytes);
                }
            }

            compressed = compMs.ToArray();
        }

        WriteChunk(ms, "IDAT"u8, compressed);
        WriteChunk(ms, "IEND"u8, []);
        return ms.ToArray();
    }

    private static void WriteChunk(Stream stream, ReadOnlySpan<byte> type, ReadOnlySpan<byte> data)
    {
        Span<byte> lenBuf = stackalloc byte[4];
        BinaryPrimitives.WriteInt32BigEndian(lenBuf, data.Length);
        stream.Write(lenBuf);
        stream.Write(type);
        stream.Write(data);

        var crc = ComputeCrc32(type, data);
        BinaryPrimitives.WriteUInt32BigEndian(lenBuf, crc);
        stream.Write(lenBuf);
    }

    private static readonly uint[] CrcTable = BuildCrcTable();

    private static uint[] BuildCrcTable()
    {
        var table = new uint[256];
        for (uint n = 0; n < 256; n++)
        {
            var c = n;
            for (var k = 0; k < 8; k++)
            {
                c = (c & 1) != 0 ? (0xEDB88320u ^ (c >> 1)) : (c >> 1);
            }

            table[n] = c;
        }

        return table;
    }

    private static uint ComputeCrc32(ReadOnlySpan<byte> type, ReadOnlySpan<byte> data)
    {
        var c = 0xFFFFFFFFu;
        foreach (var b in type) c = CrcTable[(c ^ b) & 0xFF] ^ (c >> 8);
        foreach (var b in data) c = CrcTable[(c ^ b) & 0xFF] ^ (c >> 8);
        return c ^ 0xFFFFFFFFu;
    }
}
