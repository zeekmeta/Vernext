using System.Buffers.Binary;
using System.Globalization;
using System.IO.Compression;
using System.Text;
using static Vernext.Directory.Internal.HelperProtocol;

namespace Vernext.Directory.Internal;

/// <summary>
/// 在标准解析器分配条目或扩展头前检查结构预算；解压、路径及 CRC 仍由归档实现负责。
/// </summary>
/// <remarks>使用已验证摘要的同一句柄顺序预读，再回到起点解压，不生成另一份完整归档。</remarks>
internal static class ArchiveLimits
{
    /// <summary>
    /// 单个 tar 扩展头的字节上限，足以容纳长路径及普通发行元数据。
    /// </summary>
    internal const int MetadataBlockBytes = 1024 * 1024;
    /// <summary>
    /// 一份归档中 tar 扩展头或 ZIP 中央目录与 ZIP64 扩展区的累计字节上限。
    /// </summary>
    internal const int MetadataTotalBytes = 16 * 1024 * 1024;

    /// <summary>
    /// 根据格式检查解析资源，完成后复位借用文件；失败发生在创建暂存树之前。
    /// </summary>
    internal static void Validate(FileStream input, DirectoryPackage package)
    {
        if (package.Format == "zip") ValidateZip(input, package.MaxEntries);
        else
        {
            using var gzip = new GZipStream(input, CompressionMode.Decompress, leaveOpen: true);
            ValidateTar(gzip, package);
        }
        input.Position = 0;
    }

    /// <summary>
    /// 按物理头逐项计数，扩展头先限制再读取；PAX size 覆盖参与后续数据块定位。
    /// </summary>
    private static void ValidateTar(Stream input, DirectoryPackage package)
    {
        var header = new byte[512];
        var buffer = new byte[64 * 1024];
        long metadata = 0, content = 0, records = 0;
        long? globalSize = null, localSize = null;
        while (true)
        {
            input.ReadExactly(header);
            if (header.AsSpan().IndexOfAnyExcept((byte)0) < 0)
            {
                var trailing = new byte[64 * 1024 + 1];
                var read = input.ReadAtLeast(trailing, trailing.Length, throwOnEndOfStream: false);
                Require(read <= 64 * 1024 && trailing.AsSpan(0, read).IndexOfAnyExcept((byte)0) < 0, "Invalid tar padding.");
                return;
            }
            Require(++records <= (long)package.MaxEntries * 4 + 2, "Archive contains too many structural records.");
            var length = TarNumber(header.AsSpan(124, 12));
            var kind = header[156];
            if (kind is (byte)'x' or (byte)'g' or (byte)'L' or (byte)'K')
            {
                Require(length <= MetadataBlockBytes && length <= MetadataTotalBytes - metadata, "Archive metadata exceeds its size limit.");
                metadata += length;
                var bytes = new byte[(int)length];
                input.ReadExactly(bytes);
                if (kind is (byte)'x' or (byte)'g')
                {
                    var size = PaxSize(bytes);
                    if (kind == (byte)'g' && size is not null) globalSize = size;
                    if (kind == (byte)'x') localSize = size;
                }
            }
            else
            {
                length = localSize ?? globalSize ?? length;
                localSize = null;
                Require(length <= package.MaxExpandedBytes - content, "Archive exceeds the expanded size limit.");
                content += length;
                Skip(input, length, buffer);
            }
            Skip(input, (512 - length % 512) % 512, buffer);
        }
    }

    /// <summary>
    /// 读取 tar 的非负八进制或 GNU base-256 长度，拒绝溢出后再进入解析器。
    /// </summary>
    private static long TarNumber(ReadOnlySpan<byte> field)
    {
        if ((field[0] & 0x80) != 0)
        {
            Require((field[0] & 0x40) == 0, "Negative tar size.");
            ulong value = (uint)(field[0] & 0x7f);
            foreach (var digit in field[1..])
            {
                Require(value <= ((ulong)long.MaxValue - digit) / 256, "Tar size overflow.");
                value = value * 256 + digit;
            }
            return (long)value;
        }
        long result = 0;
        var text = Encoding.ASCII.GetString(field).Trim('\0', ' ');
        foreach (var digit in text)
        {
            Require(digit is >= '0' and <= '7' && result <= (long.MaxValue - (digit - '0')) / 8, "Invalid tar size.");
            result = result * 8 + digit - '0';
        }
        return result;
    }

    /// <summary>
    /// 从已受限的 PAX 字节读取 size；按记录字节长度定位，避免 UTF-8 路径改变结构位置。
    /// </summary>
    private static long? PaxSize(ReadOnlySpan<byte> bytes)
    {
        long? size = null;
        while (!bytes.IsEmpty)
        {
            var separator = bytes.IndexOf((byte)' ');
            Require(separator > 0 && separator < 12, "Invalid PAX record length.");
            Require(int.TryParse(Encoding.ASCII.GetString(bytes[..separator]), NumberStyles.None, CultureInfo.InvariantCulture, out var count) &&
                count > separator + 1 && count <= bytes.Length && bytes[count - 1] == (byte)'\n', "Invalid PAX record.");
            var pair = bytes.Slice(separator + 1, count - separator - 2);
            if (pair.StartsWith("size="u8))
            {
                Require(size is null && long.TryParse(Encoding.ASCII.GetString(pair[5..]), NumberStyles.None, CultureInfo.InvariantCulture, out _), "Invalid PAX size.");
                size = long.Parse(Encoding.ASCII.GetString(pair[5..]), CultureInfo.InvariantCulture);
            }
            bytes = bytes[count..];
        }
        return size;
    }

    /// <summary>
    /// 用固定缓冲区消费内容及填充，提前截断不被解释为正常结束。
    /// </summary>
    private static void Skip(Stream input, long count, byte[] buffer)
    {
        while (count > 0)
        {
            var size = (int)Math.Min(buffer.Length, count);
            input.ReadExactly(buffer.AsSpan(0, size));
            count -= size;
        }
    }

    /// <summary>
    /// 预读 EOCD/ZIP64 与中央目录记录，限制目录物化的数量和总字节，不解压文件。
    /// </summary>
    private static void ValidateZip(FileStream input, int maxEntries)
    {
        var tail = new byte[(int)Math.Min(input.Length, 65557)];
        input.Position = input.Length - tail.Length;
        input.ReadExactly(tail);
        var end = -1;
        for (var index = tail.Length - 22; index >= 0; index--)
            if (BinaryPrimitives.ReadUInt32LittleEndian(tail.AsSpan(index)) == 0x06054b50)
            { end = index; break; }
        Require(end >= 0, "Invalid ZIP end record.");
        Require(end + 22 + BinaryPrimitives.ReadUInt16LittleEndian(tail.AsSpan(end + 20)) == tail.Length,
            "Ambiguous ZIP end record.");
        ulong entries = BinaryPrimitives.ReadUInt16LittleEndian(tail.AsSpan(end + 10));
        ulong bytes = BinaryPrimitives.ReadUInt32LittleEndian(tail.AsSpan(end + 12));
        ulong offset = BinaryPrimitives.ReadUInt32LittleEndian(tail.AsSpan(end + 16));
        var directoryEnd = (ulong)(input.Length - tail.Length + end);
        ulong metadata = 0;
        Require(BinaryPrimitives.ReadUInt16LittleEndian(tail.AsSpan(end + 4)) == 0 &&
            BinaryPrimitives.ReadUInt16LittleEndian(tail.AsSpan(end + 6)) == 0 &&
            BinaryPrimitives.ReadUInt16LittleEndian(tail.AsSpan(end + 8)) == entries, "Multi-disk ZIP archives are not supported.");
        if (entries == ushort.MaxValue || bytes == uint.MaxValue || offset == uint.MaxValue)
        {
            var endPosition = directoryEnd;
            Require(endPosition >= 20, "Invalid ZIP64 locator.");
            input.Position = (long)(endPosition - 20);
            Span<byte> locator = stackalloc byte[20]; input.ReadExactly(locator);
            Require(BinaryPrimitives.ReadUInt32LittleEndian(locator) == 0x07064b50, "Missing ZIP64 locator.");
            Require(BinaryPrimitives.ReadUInt32LittleEndian(locator[4..]) == 0 &&
                BinaryPrimitives.ReadUInt32LittleEndian(locator[16..]) == 1, "Multi-disk ZIP archives are not supported.");
            var zip64 = BinaryPrimitives.ReadUInt64LittleEndian(locator[8..]);
            Require(zip64 <= endPosition - 20 && endPosition - 20 - zip64 >= 56, "Invalid ZIP64 position.");
            input.Position = (long)zip64;
            Span<byte> record = stackalloc byte[56]; input.ReadExactly(record);
            Require(BinaryPrimitives.ReadUInt32LittleEndian(record) == 0x06064b50, "Invalid ZIP64 end record.");
            var recordSize = BinaryPrimitives.ReadUInt64LittleEndian(record[4..]);
            Require(recordSize >= 44 && recordSize == endPosition - 20 - zip64 - 12, "Invalid ZIP64 record size or boundary.");
            // recordSize 不含签名和长度字段，44 字节固定内容之后是可变扩展区。
            metadata = recordSize - 44;
            directoryEnd = zip64;
            entries = BinaryPrimitives.ReadUInt64LittleEndian(record[32..]);
            bytes = BinaryPrimitives.ReadUInt64LittleEndian(record[40..]);
            offset = BinaryPrimitives.ReadUInt64LittleEndian(record[48..]);
            Require(BinaryPrimitives.ReadUInt32LittleEndian(record[16..]) == 0 &&
                BinaryPrimitives.ReadUInt32LittleEndian(record[20..]) == 0 &&
                BinaryPrimitives.ReadUInt64LittleEndian(record[24..]) == entries, "Multi-disk ZIP archives are not supported.");
        }
        Require(entries <= (ulong)maxEntries && metadata <= MetadataTotalBytes && bytes <= MetadataTotalBytes - metadata &&
            offset <= directoryEnd && bytes <= directoryEnd - offset, "ZIP directory exceeds its resource limit.");
        input.Position = (long)offset;
        ulong consumed = 0;
        Span<byte> entry = stackalloc byte[46];
        for (ulong index = 0; index < entries; index++)
        {
            Require(bytes - consumed >= 46, "Incomplete ZIP directory.");
            input.ReadExactly(entry);
            Require(BinaryPrimitives.ReadUInt32LittleEndian(entry) == 0x02014b50, "Invalid ZIP directory entry.");
            var extra = (uint)BinaryPrimitives.ReadUInt16LittleEndian(entry[28..]) +
                BinaryPrimitives.ReadUInt16LittleEndian(entry[30..]) + BinaryPrimitives.ReadUInt16LittleEndian(entry[32..]);
            consumed += 46;
            Require(extra <= bytes - consumed, "ZIP directory length mismatch.");
            input.Position += extra;
            consumed += extra;
        }
        Require(consumed == bytes, "ZIP directory length mismatch.");
    }
}
