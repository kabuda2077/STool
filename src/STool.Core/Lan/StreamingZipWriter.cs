using System.Buffers.Binary;
using System.Text;

namespace STool.Core.Lan;

/// <summary>
/// Store-mode (zero compression, zero temporary disk file) streaming ZIP writer
/// using ZIP Data Descriptor (bit 3) + UTF-8 filenames (bit 11) for instant LAN folder/bundle streaming.
/// </summary>
public static class StreamingZipWriter
{
    private const ushort FlagDataDescriptorAndUtf8 = 0x0808;
    private static readonly uint[] CrcTable = BuildCrcTable();

    private readonly record struct CentralEntry(
        byte[] NameBytes,
        uint Crc32,
        ulong Size,
        ulong LocalHeaderOffset,
        ushort DosTime,
        ushort DosDate,
        bool UseZip64);

    public static async Task WriteStoreZipAsync(
        Stream output,
        IReadOnlyList<LanSendEntry> entries,
        Action<long>? onBytesWritten = null,
        CancellationToken cancellationToken = default)
    {
        var centralDirectory = new List<CentralEntry>(entries.Count);
        ulong offset = 0;
        var buffer = new byte[128 * 1024];

        foreach (var entry in entries)
        {
            cancellationToken.ThrowIfCancellationRequested();

            var nameBytes = Encoding.UTF8.GetBytes(entry.RelativeArchivePath.Replace('\\', '/'));
            if (nameBytes.Length > ushort.MaxValue)
            {
                throw new InvalidDataException("ZIP entry path exceeds 65535 bytes.");
            }

            var (dosTime, dosDate) = GetDosTimestamp(File.Exists(entry.FullPath) ? File.GetLastWriteTime(entry.FullPath) : DateTime.Now);
            var localOffset = offset;

            await using var fs = new FileStream(entry.FullPath, FileMode.Open, FileAccess.Read, FileShare.Read, 128 * 1024, useAsync: true);
            var expectedSize = (ulong)Math.Max(0L, fs.Length);
            var useZip64Entry = expectedSize >= 0xFFFFFFFFUL || localOffset >= 0xFFFFFFFFUL;
            var versionNeeded = (ushort)(useZip64Entry ? 45 : 20);

            // 1. Local File Header (30 + nameLen bytes; with Data Descriptor bit 3 + UTF-8 bit 11)
            var lfh = new byte[30 + nameBytes.Length];
            BinaryPrimitives.WriteUInt32LittleEndian(lfh.AsSpan(0, 4), 0x04034B50u); // signature
            BinaryPrimitives.WriteUInt16LittleEndian(lfh.AsSpan(4, 2), versionNeeded);
            BinaryPrimitives.WriteUInt16LittleEndian(lfh.AsSpan(6, 2), FlagDataDescriptorAndUtf8);
            BinaryPrimitives.WriteUInt16LittleEndian(lfh.AsSpan(8, 2), 0);           // compression = Store (0)
            BinaryPrimitives.WriteUInt16LittleEndian(lfh.AsSpan(10, 2), dosTime);
            BinaryPrimitives.WriteUInt16LittleEndian(lfh.AsSpan(12, 2), dosDate);
            // crc32, compressedSize, uncompressedSize = 0 (supplied in Data Descriptor)
            BinaryPrimitives.WriteUInt16LittleEndian(lfh.AsSpan(26, 2), (ushort)nameBytes.Length);
            BinaryPrimitives.WriteUInt16LittleEndian(lfh.AsSpan(28, 2), 0);
            Buffer.BlockCopy(nameBytes, 0, lfh, 30, nameBytes.Length);

            await output.WriteAsync(lfh, cancellationToken).ConfigureAwait(false);
            offset += (ulong)lfh.Length;

            // 2. Raw file payload (Store mode, single streaming pass computing CRC-32)
            uint crc = 0xFFFFFFFFu;
            ulong written = 0;

            int read;
            while ((read = await fs.ReadAsync(buffer, cancellationToken).ConfigureAwait(false)) > 0)
            {
                crc = UpdateCrc32(crc, buffer.AsSpan(0, read));
                await output.WriteAsync(buffer.AsMemory(0, read), cancellationToken).ConfigureAwait(false);
                written += (ulong)read;
                offset += (ulong)read;
                onBytesWritten?.Invoke(read);
            }

            crc ^= 0xFFFFFFFFu;

            // 3. Data Descriptor (16 bytes classic, or 24 bytes ZIP64 when versionNeeded == 45)
            if (useZip64Entry)
            {
                var dd64 = new byte[24];
                BinaryPrimitives.WriteUInt32LittleEndian(dd64.AsSpan(0, 4), 0x08074B50u);
                BinaryPrimitives.WriteUInt32LittleEndian(dd64.AsSpan(4, 4), crc);
                BinaryPrimitives.WriteUInt64LittleEndian(dd64.AsSpan(8, 8), written);
                BinaryPrimitives.WriteUInt64LittleEndian(dd64.AsSpan(16, 8), written);
                await output.WriteAsync(dd64, cancellationToken).ConfigureAwait(false);
                offset += (ulong)dd64.Length;
            }
            else
            {
                if (written >= 0xFFFFFFFFUL)
                {
                    throw new InvalidDataException("File grew past 4 GiB during ZIP32 streaming.");
                }

                var dd = new byte[16];
                BinaryPrimitives.WriteUInt32LittleEndian(dd.AsSpan(0, 4), 0x08074B50u);
                BinaryPrimitives.WriteUInt32LittleEndian(dd.AsSpan(4, 4), crc);
                BinaryPrimitives.WriteUInt32LittleEndian(dd.AsSpan(8, 4), (uint)written);
                BinaryPrimitives.WriteUInt32LittleEndian(dd.AsSpan(12, 4), (uint)written);
                await output.WriteAsync(dd, cancellationToken).ConfigureAwait(false);
                offset += (ulong)dd.Length;
            }

            centralDirectory.Add(new CentralEntry(nameBytes, crc, written, localOffset, dosTime, dosDate, useZip64Entry));
        }

        // 4. Central Directory Records
        var cdStartOffset = offset;
        ulong cdSize = 0;

        foreach (var ce in centralDirectory)
        {
            var needSize64 = ce.UseZip64 || ce.Size >= 0xFFFFFFFFUL;
            var needOffset64 = ce.UseZip64 || ce.LocalHeaderOffset >= 0xFFFFFFFFUL;
            var extraDataLen = (needSize64 ? 16 : 0) + (needOffset64 ? 8 : 0);
            var extraTotalLen = extraDataLen > 0 ? 4 + extraDataLen : 0;

            var cdr = new byte[46 + ce.NameBytes.Length + extraTotalLen];
            BinaryPrimitives.WriteUInt32LittleEndian(cdr.AsSpan(0, 4), 0x02014B50u);
            BinaryPrimitives.WriteUInt16LittleEndian(cdr.AsSpan(4, 2), (ushort)(extraTotalLen > 0 ? 45 : 20));
            BinaryPrimitives.WriteUInt16LittleEndian(cdr.AsSpan(6, 2), (ushort)(extraTotalLen > 0 ? 45 : 20));
            BinaryPrimitives.WriteUInt16LittleEndian(cdr.AsSpan(8, 2), FlagDataDescriptorAndUtf8);
            BinaryPrimitives.WriteUInt16LittleEndian(cdr.AsSpan(10, 2), 0); // Store
            BinaryPrimitives.WriteUInt16LittleEndian(cdr.AsSpan(12, 2), ce.DosTime);
            BinaryPrimitives.WriteUInt16LittleEndian(cdr.AsSpan(14, 2), ce.DosDate);
            BinaryPrimitives.WriteUInt32LittleEndian(cdr.AsSpan(16, 4), ce.Crc32);
            BinaryPrimitives.WriteUInt32LittleEndian(cdr.AsSpan(20, 4), needSize64 ? 0xFFFFFFFFu : (uint)ce.Size);
            BinaryPrimitives.WriteUInt32LittleEndian(cdr.AsSpan(24, 4), needSize64 ? 0xFFFFFFFFu : (uint)ce.Size);
            BinaryPrimitives.WriteUInt16LittleEndian(cdr.AsSpan(28, 2), (ushort)ce.NameBytes.Length);
            BinaryPrimitives.WriteUInt16LittleEndian(cdr.AsSpan(30, 2), (ushort)extraTotalLen);
            BinaryPrimitives.WriteUInt32LittleEndian(cdr.AsSpan(42, 4), needOffset64 ? 0xFFFFFFFFu : (uint)ce.LocalHeaderOffset);
            Buffer.BlockCopy(ce.NameBytes, 0, cdr, 46, ce.NameBytes.Length);

            if (extraTotalLen > 0)
            {
                var pos = 46 + ce.NameBytes.Length;
                BinaryPrimitives.WriteUInt16LittleEndian(cdr.AsSpan(pos, 2), 0x0001);
                BinaryPrimitives.WriteUInt16LittleEndian(cdr.AsSpan(pos + 2, 2), (ushort)extraDataLen);
                pos += 4;
                if (needSize64)
                {
                    BinaryPrimitives.WriteUInt64LittleEndian(cdr.AsSpan(pos, 8), ce.Size);
                    BinaryPrimitives.WriteUInt64LittleEndian(cdr.AsSpan(pos + 8, 8), ce.Size);
                    pos += 16;
                }

                if (needOffset64)
                {
                    BinaryPrimitives.WriteUInt64LittleEndian(cdr.AsSpan(pos, 8), ce.LocalHeaderOffset);
                }
            }

            await output.WriteAsync(cdr, cancellationToken).ConfigureAwait(false);
            cdSize += (ulong)cdr.Length;
            offset += (ulong)cdr.Length;
        }

        // 5. Optional ZIP64 EOCD + Locator when counts/sizes/offsets exceed ZIP32 limits
        var totalEntries = (ulong)centralDirectory.Count;
        var needZip64Eocd = totalEntries >= 0xFFFFUL || cdSize >= 0xFFFFFFFFUL || cdStartOffset >= 0xFFFFFFFFUL;
        if (needZip64Eocd)
        {
            var zip64EocdOffset = offset;
            var eocd64 = new byte[56];
            BinaryPrimitives.WriteUInt32LittleEndian(eocd64.AsSpan(0, 4), 0x06064B50u);
            BinaryPrimitives.WriteUInt64LittleEndian(eocd64.AsSpan(4, 8), 44);
            BinaryPrimitives.WriteUInt16LittleEndian(eocd64.AsSpan(12, 2), 45);
            BinaryPrimitives.WriteUInt16LittleEndian(eocd64.AsSpan(14, 2), 45);
            BinaryPrimitives.WriteUInt64LittleEndian(eocd64.AsSpan(24, 8), totalEntries);
            BinaryPrimitives.WriteUInt64LittleEndian(eocd64.AsSpan(32, 8), totalEntries);
            BinaryPrimitives.WriteUInt64LittleEndian(eocd64.AsSpan(40, 8), cdSize);
            BinaryPrimitives.WriteUInt64LittleEndian(eocd64.AsSpan(48, 8), cdStartOffset);
            await output.WriteAsync(eocd64, cancellationToken).ConfigureAwait(false);
            offset += (ulong)eocd64.Length;

            var loc64 = new byte[20];
            BinaryPrimitives.WriteUInt32LittleEndian(loc64.AsSpan(0, 4), 0x07064B50u);
            BinaryPrimitives.WriteUInt32LittleEndian(loc64.AsSpan(4, 4), 0);
            BinaryPrimitives.WriteUInt64LittleEndian(loc64.AsSpan(8, 8), zip64EocdOffset);
            BinaryPrimitives.WriteUInt32LittleEndian(loc64.AsSpan(16, 4), 1);
            await output.WriteAsync(loc64, cancellationToken).ConfigureAwait(false);
            offset += (ulong)loc64.Length;
        }

        // 6. End of Central Directory (22 bytes)
        var eocd = new byte[22];
        BinaryPrimitives.WriteUInt32LittleEndian(eocd.AsSpan(0, 4), 0x06054B50u);
        BinaryPrimitives.WriteUInt16LittleEndian(eocd.AsSpan(8, 2), totalEntries >= 0xFFFFUL ? (ushort)0xFFFF : (ushort)totalEntries);
        BinaryPrimitives.WriteUInt16LittleEndian(eocd.AsSpan(10, 2), totalEntries >= 0xFFFFUL ? (ushort)0xFFFF : (ushort)totalEntries);
        BinaryPrimitives.WriteUInt32LittleEndian(eocd.AsSpan(12, 4), cdSize >= 0xFFFFFFFFUL ? 0xFFFFFFFFu : (uint)cdSize);
        BinaryPrimitives.WriteUInt32LittleEndian(eocd.AsSpan(16, 4), cdStartOffset >= 0xFFFFFFFFUL ? 0xFFFFFFFFu : (uint)cdStartOffset);

        await output.WriteAsync(eocd, cancellationToken).ConfigureAwait(false);
        await output.FlushAsync(cancellationToken).ConfigureAwait(false);
    }

    private static (ushort Time, ushort Date) GetDosTimestamp(DateTime dt)
    {
        var y = Math.Clamp(dt.Year - 1980, 0, 127);
        var dosDate = (ushort)((y << 9) | (dt.Month << 5) | dt.Day);
        var dosTime = (ushort)((dt.Hour << 11) | (dt.Minute << 5) | (dt.Second / 2));
        return (dosTime, dosDate);
    }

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

    private static uint UpdateCrc32(uint crc, ReadOnlySpan<byte> data)
    {
        foreach (var b in data)
        {
            crc = CrcTable[(crc ^ b) & 0xFF] ^ (crc >> 8);
        }

        return crc;
    }
}
