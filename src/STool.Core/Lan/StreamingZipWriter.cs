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
        uint Size,
        uint LocalHeaderOffset,
        ushort DosTime,
        ushort DosDate);

    public static async Task WriteStoreZipAsync(
        Stream output,
        IReadOnlyList<LanSendEntry> entries,
        Action<long>? onBytesWritten = null,
        CancellationToken cancellationToken = default)
    {
        var centralDirectory = new List<CentralEntry>(entries.Count);
        long offset = 0;
        var buffer = new byte[128 * 1024];

        foreach (var entry in entries)
        {
            cancellationToken.ThrowIfCancellationRequested();

            var nameBytes = Encoding.UTF8.GetBytes(entry.RelativeArchivePath.Replace('\\', '/'));
            var (dosTime, dosDate) = GetDosTimestamp(File.Exists(entry.FullPath) ? File.GetLastWriteTime(entry.FullPath) : DateTime.Now);
            var localOffset = (uint)offset;

            // 1. Local File Header (30 + nameLen bytes)
            var lfh = new byte[30 + nameBytes.Length];
            BinaryPrimitives.WriteUInt32LittleEndian(lfh.AsSpan(0, 4), 0x04034B50u); // signature
            BinaryPrimitives.WriteUInt16LittleEndian(lfh.AsSpan(4, 2), 20);          // version needed 2.0
            BinaryPrimitives.WriteUInt16LittleEndian(lfh.AsSpan(6, 2), FlagDataDescriptorAndUtf8);
            BinaryPrimitives.WriteUInt16LittleEndian(lfh.AsSpan(8, 2), 0);           // compression = Store (0)
            BinaryPrimitives.WriteUInt16LittleEndian(lfh.AsSpan(10, 2), dosTime);
            BinaryPrimitives.WriteUInt16LittleEndian(lfh.AsSpan(12, 2), dosDate);
            // crc32, compressedSize, uncompressedSize = 0 (supplied in Data Descriptor)
            BinaryPrimitives.WriteUInt16LittleEndian(lfh.AsSpan(26, 2), (ushort)nameBytes.Length);
            BinaryPrimitives.WriteUInt16LittleEndian(lfh.AsSpan(28, 2), 0);
            Buffer.BlockCopy(nameBytes, 0, lfh, 30, nameBytes.Length);

            await output.WriteAsync(lfh, cancellationToken);
            offset += lfh.Length;

            // 2. Raw file payload (Store mode, single streaming pass computing CRC-32)
            uint crc = 0xFFFFFFFFu;
            uint written = 0;

            await using (var fs = new FileStream(entry.FullPath, FileMode.Open, FileAccess.Read, FileShare.Read, 128 * 1024, useAsync: true))
            {
                int read;
                while ((read = await fs.ReadAsync(buffer, cancellationToken)) > 0)
                {
                    crc = UpdateCrc32(crc, buffer.AsSpan(0, read));
                    await output.WriteAsync(buffer.AsMemory(0, read), cancellationToken);
                    written += (uint)read;
                    offset += read;
                    onBytesWritten?.Invoke(read);
                }
            }

            crc ^= 0xFFFFFFFFu;

            // 3. Data Descriptor (16 bytes with optional signature 0x08074B50)
            var dd = new byte[16];
            BinaryPrimitives.WriteUInt32LittleEndian(dd.AsSpan(0, 4), 0x08074B50u);
            BinaryPrimitives.WriteUInt32LittleEndian(dd.AsSpan(4, 4), crc);
            BinaryPrimitives.WriteUInt32LittleEndian(dd.AsSpan(8, 4), written);
            BinaryPrimitives.WriteUInt32LittleEndian(dd.AsSpan(12, 4), written);

            await output.WriteAsync(dd, cancellationToken);
            offset += dd.Length;

            centralDirectory.Add(new CentralEntry(nameBytes, crc, written, localOffset, dosTime, dosDate));
        }

        // 4. Central Directory Records
        var cdStartOffset = (uint)offset;
        long cdSize = 0;

        foreach (var ce in centralDirectory)
        {
            var cdr = new byte[46 + ce.NameBytes.Length];
            BinaryPrimitives.WriteUInt32LittleEndian(cdr.AsSpan(0, 4), 0x02014B50u);
            BinaryPrimitives.WriteUInt16LittleEndian(cdr.AsSpan(4, 2), 20);
            BinaryPrimitives.WriteUInt16LittleEndian(cdr.AsSpan(6, 2), 20);
            BinaryPrimitives.WriteUInt16LittleEndian(cdr.AsSpan(8, 2), FlagDataDescriptorAndUtf8);
            BinaryPrimitives.WriteUInt16LittleEndian(cdr.AsSpan(10, 2), 0); // Store
            BinaryPrimitives.WriteUInt16LittleEndian(cdr.AsSpan(12, 2), ce.DosTime);
            BinaryPrimitives.WriteUInt16LittleEndian(cdr.AsSpan(14, 2), ce.DosDate);
            BinaryPrimitives.WriteUInt32LittleEndian(cdr.AsSpan(16, 4), ce.Crc32);
            BinaryPrimitives.WriteUInt32LittleEndian(cdr.AsSpan(20, 4), ce.Size);
            BinaryPrimitives.WriteUInt32LittleEndian(cdr.AsSpan(24, 4), ce.Size);
            BinaryPrimitives.WriteUInt16LittleEndian(cdr.AsSpan(28, 2), (ushort)ce.NameBytes.Length);
            BinaryPrimitives.WriteUInt32LittleEndian(cdr.AsSpan(42, 4), ce.LocalHeaderOffset);
            Buffer.BlockCopy(ce.NameBytes, 0, cdr, 46, ce.NameBytes.Length);

            await output.WriteAsync(cdr, cancellationToken);
            cdSize += cdr.Length;
            offset += cdr.Length;
        }

        // 5. End of Central Directory (22 bytes)
        var eocd = new byte[22];
        BinaryPrimitives.WriteUInt32LittleEndian(eocd.AsSpan(0, 4), 0x06054B50u);
        BinaryPrimitives.WriteUInt16LittleEndian(eocd.AsSpan(8, 2), (ushort)centralDirectory.Count);
        BinaryPrimitives.WriteUInt16LittleEndian(eocd.AsSpan(10, 2), (ushort)centralDirectory.Count);
        BinaryPrimitives.WriteUInt32LittleEndian(eocd.AsSpan(12, 4), (uint)cdSize);
        BinaryPrimitives.WriteUInt32LittleEndian(eocd.AsSpan(16, 4), cdStartOffset);

        await output.WriteAsync(eocd, cancellationToken);
        await output.FlushAsync(cancellationToken);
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
