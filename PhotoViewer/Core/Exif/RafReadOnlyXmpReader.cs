using System.Buffers.Binary;
using System.Text;
using System.Xml;
using PhotoViewer.Core.Design;
using PhotoViewer.Core.Storage;
using PhotoViewer.Core.Storage.IO;
using XmpCore;

namespace PhotoViewer.Core.Exif;

/// <summary>
/// Fujifilm <c>.raf</c> 容器级只读 XMP 读取器（EXIF-02）。
/// 严格按 RAF 头部大端偏移解析内嵌 JPEG 的标准 APP1 canonical XMP 段；
/// 仅支持只读解析，绝不向 <see cref="XmpRatingStoreFactory"/> 注册可写适配器。
/// </summary>
internal static class RafReadOnlyXmpReader
{
    private static readonly byte[] RafMagic = "FUJIFILMCCD-RAW "u8.ToArray();
    private static readonly byte[] XmpApp1Header = "http://ns.adobe.com/xap/1.0/\0"u8.ToArray();

    private const int MinRafHeaderLength = 92;
    private const int MaxJpegHeaderScanBytes = 4 * 1024 * 1024;
    private const int MaxPacketCount = 16;

    /// <summary>判断文件名或路径是否为 Fujifilm <c>.raf</c>。</summary>
    public static bool IsRafFile(string? fileName) =>
        !string.IsNullOrEmpty(fileName) &&
        string.Equals(Path.GetExtension(fileName), ".raf", StringComparison.OrdinalIgnoreCase);

    /// <summary>通过元数据只读通道解析 <c>.raf</c> 内嵌 JPEG 的 canonical XMP 评分快照。</summary>
    public static async Task<XmpRatingSnapshot> ReadEmbeddedAsync(
        IFileRef file,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(file);
        await using var stream = await file.OpenMetadataReadAsync(cancellationToken).ConfigureAwait(false);
        return ReadFromStream(stream, cancellationToken);
    }

    /// <summary>从可读流开头（或当前可寻址流重置到 0 后）解析 <c>.raf</c> 内嵌 canonical XMP。</summary>
    public static XmpRatingSnapshot ReadFromStream(Stream stream, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(stream);
        if (stream.CanSeek && stream.Position != 0)
            stream.Position = 0;

        Span<byte> header = stackalloc byte[MinRafHeaderLength];
        if (!TryReadExact(stream, header))
            return XmpRatingSnapshot.Unreadable(XmpRatingSource.Embedded, Strings.Reason.XmpUnreadable);

        if (!header[..RafMagic.Length].SequenceEqual(RafMagic))
            return XmpRatingSnapshot.Unreadable(XmpRatingSource.Embedded, Strings.Reason.XmpUnreadable);

        uint jpegOffset = BinaryPrimitives.ReadUInt32BigEndian(header.Slice(84, 4));
        uint jpegLength = BinaryPrimitives.ReadUInt32BigEndian(header.Slice(88, 4));
        if (jpegOffset < MinRafHeaderLength || jpegLength < 4)
            return XmpRatingSnapshot.Missing(XmpRatingSource.Embedded);

        if (!TrySeekOrSkip(stream, jpegOffset, MinRafHeaderLength, cancellationToken))
            return XmpRatingSnapshot.Unreadable(XmpRatingSource.Embedded, Strings.Reason.XmpUnreadable);

        Span<byte> soi = stackalloc byte[2];
        if (!TryReadExact(stream, soi) || soi[0] != 0xFF || soi[1] != 0xD8)
            return XmpRatingSnapshot.Missing(XmpRatingSource.Embedded);

        var packets = new List<byte[]>();
        long scanned = 2;
        long maxScan = Math.Min((long)jpegLength, MaxJpegHeaderScanBytes);
        Span<byte> lenBytes = stackalloc byte[2];

        while (scanned + 2 <= maxScan)
        {
            cancellationToken.ThrowIfCancellationRequested();

            int b = stream.ReadByte();
            if (b < 0) break;
            scanned++;
            if (b != 0xFF) break;

            int marker;
            do
            {
                marker = stream.ReadByte();
                if (marker < 0) break;
                scanned++;
            } while (marker == 0xFF);

            if (marker < 0) break;
            if (marker is 0xDA or 0xD9) break; // SOS / EOI
            if (marker is 0x01 or (>= 0xD0 and <= 0xD7)) continue; // 独立无长度标记

            if (!TryReadExact(stream, lenBytes)) break;
            scanned += 2;
            int segLen = BinaryPrimitives.ReadUInt16BigEndian(lenBytes);
            if (segLen < 2)
                return new XmpRatingSnapshot(XmpRatingState.Invalid, null, XmpRatingSource.Embedded, Strings.Reason.XmpInvalid);

            int payloadLen = segLen - 2;
            if (scanned + payloadLen > maxScan) break;

            if (marker == 0xE1 && payloadLen >= XmpApp1Header.Length)
            {
                var payload = new byte[payloadLen];
                if (!TryReadExact(stream, payload))
                    return XmpRatingSnapshot.Unreadable(XmpRatingSource.Embedded, Strings.Reason.XmpUnreadable);
                scanned += payloadLen;

                if (payload.AsSpan(0, XmpApp1Header.Length).SequenceEqual(XmpApp1Header))
                {
                    if (packets.Count >= MaxPacketCount)
                        return new XmpRatingSnapshot(XmpRatingState.Invalid, null, XmpRatingSource.Embedded, Strings.Reason.XmpInvalid);

                    var xmpBytes = payload.AsSpan(XmpApp1Header.Length).ToArray();
                    packets.Add(xmpBytes);
                }
            }
            else
            {
                if (!TrySkipBytes(stream, payloadLen, cancellationToken)) break;
                scanned += payloadLen;
            }
        }

        if (packets.Count == 0)
            return XmpRatingSnapshot.Missing(XmpRatingSource.Embedded);

        var snapshots = new XmpRatingSnapshot[packets.Count];
        for (int i = 0; i < packets.Count; i++)
            snapshots[i] = ParsePacketSafely(packets[i]);

        int brokenIndex = Array.FindIndex(snapshots, s => s.State is XmpRatingState.Invalid or XmpRatingState.Unreadable);
        if (brokenIndex >= 0) return snapshots[brokenIndex];

        var first = snapshots[0];
        return snapshots.All(s => s.State == first.State && s.Value == first.Value)
            ? first
            : new XmpRatingSnapshot(XmpRatingState.Conflict, null, XmpRatingSource.Embedded, Strings.Reason.XmpConflictInFile);
    }

    private static XmpRatingSnapshot ParsePacketSafely(byte[] packet)
    {
        try
        {
            return XmpRatingReader.ReadPacket(packet, XmpRatingSource.Embedded);
        }
        catch (Exception exception) when (exception is XmpException or XmlException)
        {
            return new XmpRatingSnapshot(XmpRatingState.Invalid, null, XmpRatingSource.Embedded, Strings.Reason.XmpInvalid);
        }
    }

    private static bool TryReadExact(Stream stream, Span<byte> destination)
    {
        int readTotal = 0;
        while (readTotal < destination.Length)
        {
            int n = stream.Read(destination[readTotal..]);
            if (n <= 0) return false;
            readTotal += n;
        }
        return true;
    }

    private static bool TrySeekOrSkip(Stream stream, long targetOffset, long currentOffset, CancellationToken cancellationToken)
    {
        if (targetOffset < currentOffset) return false;
        if (stream.CanSeek)
        {
            if (targetOffset > stream.Length) return false;
            stream.Position = targetOffset;
            return true;
        }
        return TrySkipBytes(stream, targetOffset - currentOffset, cancellationToken);
    }

    private static bool TrySkipBytes(Stream stream, long count, CancellationToken cancellationToken)
    {
        if (count <= 0) return true;
        if (stream.CanSeek)
        {
            long target = stream.Position + count;
            if (target > stream.Length) return false;
            stream.Position = target;
            return true;
        }

        byte[] scratch = new byte[(int)Math.Min(count, 4096)];
        long remaining = count;
        while (remaining > 0)
        {
            cancellationToken.ThrowIfCancellationRequested();
            int toRead = (int)Math.Min(remaining, scratch.Length);
            int n = stream.Read(scratch, 0, toRead);
            if (n <= 0) return false;
            remaining -= n;
        }
        return true;
    }
}
