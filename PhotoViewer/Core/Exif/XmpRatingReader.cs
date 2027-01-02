using Microsoft.Extensions.Logging;
using PhotoViewer.Core.Diagnostics;
using System.Buffers.Binary;
using System.Globalization;
using System.Xml;
using MetadataExtractor;
using MetadataExtractor.Formats.Xmp;
using PhotoViewer.Core.Design;
using PhotoViewer.Core.Storage;
using XmpCore;
using PhotoViewer.Core.Storage.IO;

namespace PhotoViewer.Core.Exif;

public enum XmpRatingState
{
    Missing,
    Rated,
    Rejected,

    /// <summary>包可解析，但 Rating 值本身不可用（非整数、越界）或包内容损坏。</summary>
    Invalid,

    Conflict,

    /// <summary>来源根本无法读取：I/O 失败、权限被拒、容器结构不识别、包超过解析上限。</summary>
    Unreadable,
}

public enum XmpRatingSource
{
    Embedded,
    Sidecar,

    /// <summary>相机 PTP 等协议源在枚举阶段给出的只读星级。</summary>
    Protocol,

    /// <summary>本地永久资产库 <c>library.db</c> 中按确定性拍摄身份关联的星级记录。</summary>
    Database,
}

public readonly record struct XmpRatingSnapshot(
    XmpRatingState State,
    int? Value,
    XmpRatingSource Source,
    string? Error = null)
{
    /// <summary>筛选与显示用的数值：Rated 取原值、Rejected 为 -1、其余（含 Unreadable）为 0。</summary>
    public int NumericValue => State switch
    {
        XmpRatingState.Rated => Value ?? 0,
        XmpRatingState.Rejected => -1,
        _ => 0,
    };

    /// <summary>可写入/可比较的数值；Missing / Invalid / Conflict / Unreadable 为 null（不与 0 混同）。</summary>
    public int? ValueOrNull => State is XmpRatingState.Rated or XmpRatingState.Rejected
        ? State == XmpRatingState.Rejected ? -1 : Value
        : null;

    /// <summary>只要 Rated 才算有星级；Rejected 与缺失/无效/不可读都返回 0，仅用于旧调用方。</summary>
    public int ValueOrZero => State == XmpRatingState.Rated ? Value!.Value : 0;

    public static XmpRatingSnapshot Missing(XmpRatingSource source) =>
        new(XmpRatingState.Missing, null, source);

    public static XmpRatingSnapshot Unreadable(XmpRatingSource source, string error) =>
        new(XmpRatingState.Unreadable, null, source, error);
}

/// <summary>内嵌 XMP 目录写入预检结果：数量/扩展声明/空元数据与合并快照。</summary>
public sealed record EmbeddedRatingProbe(
    int XmpDirectoryCount,
    bool HasExtendedXmp,
    bool HasNullMeta,
    XmpRatingSnapshot Snapshot);

public static class XmpRatingReader
{
    private static readonly ILogger Log = AppLog.For(typeof(XmpRatingReader));

    public const string XmpNamespace = "http://ns.adobe.com/xap/1.0/";
    public const string XmpNoteNamespace = "http://ns.adobe.com/xmp/note/";

    public static XmpRatingSnapshot Read(IXmpMeta? xmp, XmpRatingSource source = XmpRatingSource.Embedded)
    {
        if (xmp == null)
        {
            return new XmpRatingSnapshot(
                XmpRatingState.Invalid, null, source, Strings.Reason.XmpEmpty);
        }

        var property = xmp.GetProperty(XmpNamespace, "Rating");
        if (property?.Value == null) return XmpRatingSnapshot.Missing(source);
        if (!int.TryParse(property.Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var value))
            return new XmpRatingSnapshot(XmpRatingState.Invalid, null, source, Strings.Reason.XmpRatingNotInteger);
        if (value == -1) return new XmpRatingSnapshot(XmpRatingState.Rejected, -1, source);
        if (value is >= 0 and <= 5) return new XmpRatingSnapshot(XmpRatingState.Rated, value, source);
        return new XmpRatingSnapshot(XmpRatingState.Invalid, null, source, Strings.Reason.XmpRatingOutOfRange);
    }

    private static readonly byte[] XpacketEndSingle = "<?xpacket end='w'?>"u8.ToArray();
    private static readonly byte[] XpacketEndSingleReadOnly = "<?xpacket end='r'?>"u8.ToArray();
    private static readonly byte[] XpacketEndDouble = "<?xpacket end=\"w\"?>"u8.ToArray();
    private static readonly byte[] XpacketEndDoubleReadOnly = "<?xpacket end=\"r\"?>"u8.ToArray();

    public static XmpRatingSnapshot ReadPacket(byte[] packet, XmpRatingSource source)
    {
        ArgumentNullException.ThrowIfNull(packet);
        byte[] normalized = TrimTrailingNulAfterXpacketEnd(packet);
        return Read(XmpMetaFactory.ParseFromBuffer(normalized), source);
    }

    /// <summary>
    /// 仅裁去标准 <c>&lt;?xpacket end='w|r'?&gt;</c>（含其后可选 ASCII 空白）之后紧跟的 NUL 填充字节
    /// （如 Fujifilm RAF APP1 与 OM System ORF IFD0 tag 700 偶字节/C 串对齐产生的尾随 0x00）；
    /// 若尾随存在非零字符或缺少合法结束标记，则原样交给 XmpCore 严格报错，绝不掩盖损坏 XML。
    /// </summary>
    internal static byte[] TrimTrailingNulAfterXpacketEnd(byte[] packet)
    {
        if (packet.Length == 0 || packet[^1] != 0)
            return packet;

        int end = packet.Length;
        while (end > 0 && packet[end - 1] == 0)
            end--;

        if (end == 0)
            return packet;

        int nonWsEnd = end;
        while (nonWsEnd > 0 && packet[nonWsEnd - 1] is (byte)' ' or (byte)'\t' or (byte)'\r' or (byte)'\n')
            nonWsEnd--;

        ReadOnlySpan<byte> beforeWs = packet.AsSpan(0, nonWsEnd);
        if (EndsWithToken(beforeWs, XpacketEndSingle) ||
            EndsWithToken(beforeWs, XpacketEndSingleReadOnly) ||
            EndsWithToken(beforeWs, XpacketEndDouble) ||
            EndsWithToken(beforeWs, XpacketEndDoubleReadOnly))
        {
            return packet.AsSpan(0, end).ToArray();
        }

        return packet;
    }

    private static bool EndsWithToken(ReadOnlySpan<byte> span, ReadOnlySpan<byte> token) =>
        span.Length >= token.Length && span[^token.Length..].SequenceEqual(token);

    /// <summary>
    /// 合并同一文件的多份 XMP 目录。每个目录各自独立判定（Missing 也参与比较）：
    /// 任一份不可读/无效先返回该状态；否则全部目录必须状态与取值一致，
    /// 一份 Rated 另一份 Missing（或取值不同）判 <see cref="XmpRatingState.Conflict"/>。
    /// </summary>
    public static XmpRatingSnapshot ReadDirectories(
        IEnumerable<XmpDirectory> directories,
        XmpRatingSource source = XmpRatingSource.Embedded)
    {
        var snapshots = directories
            .Select(directory => ReadSafely(directory.XmpMeta, source))
            .ToArray();
        if (snapshots.Length == 0) return XmpRatingSnapshot.Missing(source);
        var brokenIndex = Array.FindIndex(snapshots, snapshot =>
            snapshot.State is XmpRatingState.Invalid or XmpRatingState.Unreadable);
        if (brokenIndex >= 0) return snapshots[brokenIndex];
        var first = snapshots[0];
        return snapshots.All(snapshot => snapshot.State == first.State && snapshot.Value == first.Value)
            ? first
            : new XmpRatingSnapshot(XmpRatingState.Conflict, null, source, Strings.Reason.XmpConflictInFile);
    }

    /// <summary>单个目录的读取：包内容损坏（XML/XMP 解析失败）判 Invalid，不让一个坏目录吞掉其余信息。</summary>
    private static XmpRatingSnapshot ReadSafely(IXmpMeta? xmp, XmpRatingSource source)
    {
        try
        {
            return Read(xmp, source);
        }
        catch (Exception exception) when (exception is XmpException or XmlException)
        {
            Log.LogError(exception, "XMP 解析失败：");
            return new XmpRatingSnapshot(
                XmpRatingState.Invalid, null, source, Strings.Reason.XmpInvalid);
        }
    }

    public static async Task<XmpRatingSnapshot> ReadEmbeddedAsync(
        IFileRef file,
        CancellationToken cancellationToken = default)
        => (await ReadEmbeddedDetailedAsync(file, cancellationToken).ConfigureAwait(false)).Snapshot;

    /// <summary>
    /// 读取内嵌评分并报告是否存在 canonical XMP 包目录；供稳定不支持判定使用。
    /// </summary>
    internal static async Task<(XmpRatingSnapshot Snapshot, bool HasCanonicalPackage)> ReadEmbeddedDetailedAsync(
        IFileRef file,
        CancellationToken cancellationToken = default)
    {
        if (RafReadOnlyXmpReader.IsRafFile(file.Name))
        {
            return (
                await RafReadOnlyXmpReader.ReadEmbeddedAsync(file, cancellationToken).ConfigureAwait(false),
                true);
        }

        await using var stream = await file.OpenMetadataReadAsync(cancellationToken).ConfigureAwait(false);
        var directories = ImageMetadataReader.ReadMetadata(stream);
        var xmpDirectories = directories.OfType<XmpDirectory>().ToArray();
        return (ReadEmbeddedDirectoriesWithNulFallback(stream, xmpDirectories), xmpDirectories.Length > 0);
    }

    /// <summary>
    /// 统一解析已打开元数据流的内嵌评分快照：Fujifilm <c>.raf</c> 走容器级只读 APP1 解析，
    /// 其余格式从已解析目录读取并在 TIFF tag 700 尾随 NUL 导致 XmpMeta 为空时做一致归一化。
    /// </summary>
    internal static XmpRatingSnapshot ReadEmbeddedFromStream(
        string fileName,
        Stream stream,
        IReadOnlyList<MetadataExtractor.Directory> directories,
        CancellationToken cancellationToken = default)
    {
        if (RafReadOnlyXmpReader.IsRafFile(fileName) && stream.CanSeek)
            return RafReadOnlyXmpReader.ReadFromStream(stream, cancellationToken);
        return ReadEmbeddedDirectoriesWithNulFallback(stream, directories.OfType<XmpDirectory>().ToArray());
    }

    /// <summary>
    /// 写入预检用：重新读取文件的内嵌 XMP 目录，返回目录数量、是否含 extended XMP、
    /// 是否有无法解析的目录以及合并后的星级快照。调用方据此拒绝多目标/扩展 XMP。
    /// </summary>
    public static async Task<EmbeddedRatingProbe> ProbeEmbeddedAsync(
        IFileRef file,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(file);
        await using var stream = await file.OpenMetadataReadAsync(cancellationToken).ConfigureAwait(false);
        var directories = ImageMetadataReader
            .ReadMetadata(stream)
            .OfType<XmpDirectory>()
            .ToArray();

        IXmpMeta? singleRecoveredMeta = null;
        if (directories.Length == 1 && directories[0].XmpMeta == null && stream.CanSeek)
            singleRecoveredMeta = TryParseTiffTag700AfterNulTrim(stream);

        var hasNullMeta = singleRecoveredMeta == null && directories.Any(directory => directory.XmpMeta == null);
        var hasExtended = singleRecoveredMeta != null
            ? singleRecoveredMeta.GetProperty(XmpNoteNamespace, "HasExtendedXMP")?.Value != null
            : directories.Any(directory =>
                directory.XmpMeta?.GetProperty(XmpNoteNamespace, "HasExtendedXMP")?.Value != null);

        XmpRatingSnapshot snapshot;
        if (directories.Length == 0)
        {
            snapshot = XmpRatingSnapshot.Missing(XmpRatingSource.Embedded);
        }
        else if (directories.Length > 1)
        {
            snapshot = new XmpRatingSnapshot(
                XmpRatingState.Conflict,
                null,
                XmpRatingSource.Embedded,
                Strings.Reason.XmpMultiplePackets);
        }
        else if (hasNullMeta)
        {
            snapshot = new XmpRatingSnapshot(
                XmpRatingState.Invalid,
                null,
                XmpRatingSource.Embedded,
                Strings.Reason.XmpEmpty);
        }
        else
        {
            snapshot = Read(singleRecoveredMeta ?? directories[0].XmpMeta);
        }

        return new EmbeddedRatingProbe(directories.Length, hasExtended, hasNullMeta, snapshot);
    }

    private static XmpRatingSnapshot ReadEmbeddedDirectoriesWithNulFallback(
        Stream stream,
        XmpDirectory[] xmpDirectories)
    {
        if (xmpDirectories.Length == 1 && xmpDirectories[0].XmpMeta == null && stream.CanSeek)
        {
            var recovered = TryParseTiffTag700AfterNulTrim(stream);
            if (recovered != null)
                return ReadSafely(recovered, XmpRatingSource.Embedded);
        }

        return ReadDirectories(xmpDirectories);
    }

    /// <summary>
    /// 仅当 TIFF 家族（含 ORF/RW2）IFD0 tag 700 存在合法 <c>&lt;?xpacket end='w|r'?&gt;</c>
    /// 之后的尾随 NUL 填充且 MetadataExtractor 留下空 <c>XmpMeta</c> 时，裁去尾随 NUL 并重新解析；
    /// 其它任意格式错误或无尾随 NUL 一律返回 null，绝不掩盖真实损坏包。
    /// </summary>
    private static IXmpMeta? TryParseTiffTag700AfterNulTrim(Stream stream)
    {
        long savedPos = stream.Position;
        try
        {
            long length = stream.Length;
            if (length < 8) return null;
            stream.Position = 0;
            Span<byte> header = stackalloc byte[8];
            if (!TryReadExact(stream, header)) return null;

            bool bigEndian;
            if (header[0] == (byte)'I' && header[1] == (byte)'I') bigEndian = false;
            else if (header[0] == (byte)'M' && header[1] == (byte)'M') bigEndian = true;
            else return null;

            ushort magic = bigEndian
                ? BinaryPrimitives.ReadUInt16BigEndian(header.Slice(2, 2))
                : BinaryPrimitives.ReadUInt16LittleEndian(header.Slice(2, 2));
            if (magic is not (42 or 0x4F52 or 0x5352 or 0x0055)) return null;

            uint ifd0Offset = bigEndian
                ? BinaryPrimitives.ReadUInt32BigEndian(header.Slice(4, 4))
                : BinaryPrimitives.ReadUInt32LittleEndian(header.Slice(4, 4));
            if (ifd0Offset < 8 || ifd0Offset + 2L > length) return null;

            stream.Position = ifd0Offset;
            Span<byte> countBuf = stackalloc byte[2];
            if (!TryReadExact(stream, countBuf)) return null;
            ushort entryCount = bigEndian
                ? BinaryPrimitives.ReadUInt16BigEndian(countBuf)
                : BinaryPrimitives.ReadUInt16LittleEndian(countBuf);
            if (entryCount == 0 || entryCount > 4096) return null;

            long tableBytes = entryCount * 12L;
            if (ifd0Offset + 2L + tableBytes > length) return null;
            byte[] table = new byte[tableBytes];
            if (!TryReadExact(stream, table)) return null;

            bool found = false;
            long packetOffset = 0;
            int packetLength = 0;
            for (int i = 0; i < entryCount; i++)
            {
                var entry = table.AsSpan(i * 12, 12);
                ushort tag = bigEndian
                    ? BinaryPrimitives.ReadUInt16BigEndian(entry)
                    : BinaryPrimitives.ReadUInt16LittleEndian(entry);
                if (tag != 0x02BC) continue;
                if (found) return null; // 多 tag 700 交给原始路径报错

                ushort type = bigEndian
                    ? BinaryPrimitives.ReadUInt16BigEndian(entry.Slice(2, 2))
                    : BinaryPrimitives.ReadUInt16LittleEndian(entry.Slice(2, 2));
                uint count = bigEndian
                    ? BinaryPrimitives.ReadUInt32BigEndian(entry.Slice(4, 4))
                    : BinaryPrimitives.ReadUInt32LittleEndian(entry.Slice(4, 4));
                if (type is not (1 or 7) || count == 0 || count > 16 * 1024 * 1024) return null;

                long offset = count <= 4
                    ? ifd0Offset + 2L + i * 12L + 8L
                    : (bigEndian
                        ? BinaryPrimitives.ReadUInt32BigEndian(entry.Slice(8, 4))
                        : BinaryPrimitives.ReadUInt32LittleEndian(entry.Slice(8, 4)));
                if (offset < 8 || offset + count > length) return null;

                found = true;
                packetOffset = offset;
                packetLength = (int)count;
            }

            if (!found) return null;

            byte[] packet = new byte[packetLength];
            stream.Position = packetOffset;
            if (!TryReadExact(stream, packet)) return null;

            byte[] trimmed = TrimTrailingNulAfterXpacketEnd(packet);
            if (trimmed.Length == packet.Length) return null;

            return XmpMetaFactory.ParseFromBuffer(trimmed);
        }
        catch
        {
            return null;
        }
        finally
        {
            if (stream.CanSeek) stream.Position = savedPos;
        }
    }

    private static bool TryReadExact(Stream stream, Span<byte> buffer)
    {
        int readTotal = 0;
        while (readTotal < buffer.Length)
        {
            int n = stream.Read(buffer[readTotal..]);
            if (n <= 0) return false;
            readTotal += n;
        }
        return true;
    }

    /// <summary>
    /// 读取文件自身的内嵌星级。内嵌是独立来源：sidecar 存在时也不会遮蔽这里的结果。
    /// </summary>
    public static async Task<XmpRatingSnapshot> ReadAsync(
        IFileRef file,
        CancellationToken cancellationToken = default)
    {
        return await ReadEmbeddedAsync(file, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// 读取已存在的同名 sidecar（扩展名忽略大小写，统一目录发现口径）；不存在返回 null，绝不创建。
    /// 存在多个无法唯一归属的候选时返回带歧义原因的 <see cref="XmpRatingState.Conflict"/>，不猜测挑选；
    /// 目录访问被拒绝或授权被撤销时按存储错误上抛，不伪装成 sidecar 不存在。
    /// </summary>
    public static async Task<XmpRatingSnapshot?> ReadSidecarAsync(
        IFileRef file,
        CancellationToken cancellationToken = default)
    {
        var sidecars = await RatingSourceReader.FindSidecarsAsync(file, cancellationToken).ConfigureAwait(false);
        if (sidecars.Count == 0) return null;
        if (sidecars.Count > 1)
            return new XmpRatingSnapshot(
                XmpRatingState.Conflict,
                null,
                XmpRatingSource.Sidecar,
                XmpSidecarDiscovery.AmbiguousSidecarReason);
        var sidecar = sidecars[0];
        await using var stream = await sidecar.OpenMetadataReadAsync(cancellationToken).ConfigureAwait(false);
        using var packet = new MemoryStream();
        await stream.CopyToAsync(packet, cancellationToken).ConfigureAwait(false);
        return ReadPacket(packet.ToArray(), XmpRatingSource.Sidecar);
    }

    public static string SidecarName(string fileName) =>
        Path.GetFileNameWithoutExtension(fileName) + ".xmp";
}
