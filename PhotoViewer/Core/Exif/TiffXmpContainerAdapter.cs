using Microsoft.Extensions.Logging;
using PhotoViewer.Core.Diagnostics;
using System.Buffers.Binary;
using PhotoViewer.Core.Design;
using PhotoViewer.Core.Storage;

namespace PhotoViewer.Core.Exif;

/// <summary>
/// TIFF 家族容器（TIFF / ARW / DNG 等经典 TIFF 结构）的 XMP 容器适配器。
/// 只按 TIFF 结构定位 IFD0 的 tag 700（XMP），不做任何文本扫描。
/// </summary>
/// <remarks>
/// <para>为保证 XMP 包及其后续等长原位写入不碰到别的数据，读取时严格有界遍历
/// IFD0、next IFD 链、SubIFDs、EXIF、GPS 与 Interop 目录，并收集所有“受保护范围”：
/// 目录表本身、其它 tag 的外置数据、strip/tile 数据以及 JPEG 缩略图数据。
/// tag 700 的数据范围与任一受保护范围相交时明确 <see cref="StorageError.Unsupported"/>，
/// 绝不写入共享字节。</para>
/// <para>遍历有硬上限（目录数、单目录条目数、总条目数、数组值数）并记录已访问目录偏移；
/// 循环引用、重复目录、越界目录表、未知字段类型一律 <see cref="StorageError.Unsupported"/>。</para>
/// <para>没有 tag 700 时返回 null：新增条目需要重建 IFD0，会破坏部分读取器的 IFD 链顺序，
/// 本适配器不提供该写入路径。</para>
/// </remarks>
public sealed class TiffXmpContainerAdapter : IXmpContainerAdapter
{
    private const ushort XmpTag = 0x02BC;
    private const ushort TagSubIfds = 0x014A;
    private const ushort TagExifIfd = 0x8769;
    private const ushort TagGpsIfd = 0x8825;
    private const ushort TagInteropIfd = 0xA005;
    private const ushort TagMakerNote = 0x927C;
    private const ushort TagStripOffsets = 0x0111;
    private const ushort TagStripByteCounts = 0x0117;
    private const ushort TagTileOffsets = 0x0144;
    private const ushort TagTileByteCounts = 0x0145;
    private const ushort TagJpegInterchangeFormat = 0x0201;
    private const ushort TagJpegInterchangeFormatLength = 0x0202;

    // Panasonic / Leica RW2/RWL 私有标签（IFD0）
    private const ushort TagPanasonicRawFormat = 0x002D;
    private const ushort TagPanasonicJpeg = 0x002E;
    private const ushort TagPanasonicRawOffset = 0x0118;
    private const ushort TagPanasonicCameraIfd = 0x0120;
    private const ushort TagPanasonicStripMin = 0x0040;
    private const ushort TagPanasonicStripMax = 0x0048;

    // Olympus / OM System MakerNote 私有子目录与预览标签
    private const ushort TagOlympusThumbnail = 0x0100;
    private const ushort TagOlympusEquipment = 0x2010;
    private const ushort TagOlympusCameraSettings = 0x2020;
    private const ushort TagOlympusImageProcessing = 0x2040;
    private const ushort TagOlympusRawInfo = 0x3000;
    private const ushort TagOlympusPreviewStart = 0x0101;
    private const ushort TagOlympusPreviewLength = 0x0102;

    private const ushort TiffMagic = 42;
    private const ushort BigTiffMagic = 43;
    private const ushort OrfMagicRo = 0x4F52; // "RO" (IIRO / MMOR)
    private const ushort OrfMagicRs = 0x5352; // "RS" (IIRS)
    private const ushort Rw2Magic = 0x0055;   // "IIU\0"
    private const ushort TypeByte = 1;
    private const ushort TypeUndefined = 7;
    private const int HeaderSize = 8;
    private const int EntrySize = 12;
    private const int InlineValueCapacity = 4;
    private const int MaxIfdCount = 256;
    private const int MaxDirectoryEntries = 4096;
    private const int MaxTotalEntries = 65536;
    private const int MaxArrayValues = 1 << 20;
    private const int MaxArrayBytes = 64 << 20;
    private const int MaxPacketLength = 16 * 1024 * 1024;
    private static string InvalidFileMessage => Strings.Reason.TiffInvalid;
    private static string DirectoryStructureMessage => Strings.Reason.TiffDirectoryDamaged;
    private static string XmpFormatMessage => Strings.Reason.TiffXmpInvalid;

    /// <inheritdoc />
    public Task<XmpContainerPacket?> ReadCanonicalPacketAsync(
        IFileRef file,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(file);
        return GuardAsync(
            $"读取 {file.Name} 的 TIFF XMP",
            () => ReadCanonicalPacketCoreAsync(file, cancellationToken));
    }

    private static async Task<XmpContainerPacket?> ReadCanonicalPacketCoreAsync(
        IFileRef file,
        CancellationToken cancellationToken)
    {
        await using var session = await file.OpenRandomAccessAsync(StorageAccessMode.Read, cancellationToken)
            .ConfigureAwait(false);
        var read = ForSession(session);
        var layout = await ReadLayoutAsync(read, session.Length, file.Name, cancellationToken)
            .ConfigureAwait(false);
        if (layout.XmpEntry is not { } entry) return null;
        var offset = ValueOffset(layout.BigEndian, entry);
        var data = await read(offset, (int)entry.Count, cancellationToken).ConfigureAwait(false);
        return new XmpContainerPacket(offset, (int)entry.Count, data);
    }

    private static async Task<T> GuardAsync<T>(string operation, Func<Task<T>> action)
    {
        try
        {
            return await action().ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (StorageException)
        {
            throw;
        }
        catch (Exception exception)
        {
            throw StorageException.From(exception, operation);
        }
    }

    private static async Task<TiffLayout> ReadLayoutAsync(
        RangeReader read,
        long fileLength,
        string name,
        CancellationToken cancellationToken)
    {
        if (fileLength < HeaderSize) throw Unsupported(name, InvalidFileMessage);

        var header = await read(0, HeaderSize, cancellationToken).ConfigureAwait(false);
        bool bigEndian;
        if (header[0] == (byte)'I' && header[1] == (byte)'I') bigEndian = false;
        else if (header[0] == (byte)'M' && header[1] == (byte)'M') bigEndian = true;
        else throw Unsupported(name, InvalidFileMessage);

        var magic = ReadUInt16(header.AsSpan(2, 2), bigEndian);
        if (magic == BigTiffMagic) throw Unsupported(name, Strings.Reason.BigTiffUnsupported);

        TiffFlavor flavor = (bigEndian, magic) switch
        {
            (_, TiffMagic) => TiffFlavor.Standard,
            (false, OrfMagicRo or OrfMagicRs) or (true, OrfMagicRo) => TiffFlavor.OlympusOrf,
            (false, Rw2Magic) => TiffFlavor.PanasonicRw2,
            _ => throw Unsupported(name, InvalidFileMessage),
        };

        var firstIfd = ReadUInt32(header.AsSpan(4, 4), bigEndian);
        var traversal = new Traversal(read, fileLength, name, bigEndian, flavor);
        await traversal.RunAsync(firstIfd, cancellationToken).ConfigureAwait(false);
        return traversal.ToLayout();
    }

    private enum TiffFlavor
    {
        Standard,
        OlympusOrf,
        PanasonicRw2,
    }

    /// <summary>按 TIFF 结构有界遍历全部目录，并收集标准与厂商私有受保护范围。</summary>
    internal const string UnprovenVendorLayoutPrefix = "未覆盖安全证明：";

    private sealed class Traversal
    {
        private static readonly ILogger Log = AppLog.For<Traversal>();

        private readonly RangeReader _read;
        private readonly long _fileLength;
        private readonly string _name;
        private readonly bool _bigEndian;
        private readonly TiffFlavor _flavor;
        private readonly HashSet<long> _visited = [];
        private readonly List<ProtectedRange> _ranges = [];
        private TiffEntry? _xmp;
        private int _totalEntries;
        private bool _hasUnprovenVendorLayout;
        private string? _unprovenVendorReason;

        public Traversal(RangeReader read, long fileLength, string name, bool bigEndian, TiffFlavor flavor)
        {
            _read = read;
            _fileLength = fileLength;
            _name = name;
            _bigEndian = bigEndian;
            _flavor = flavor;
        }

        public async Task RunAsync(long firstIfd, CancellationToken cancellationToken)
        {
            var queue = new Queue<(long Offset, bool Root)>();
            queue.Enqueue((firstIfd, true));
            while (queue.Count > 0)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var (offset, root) = queue.Dequeue();
                if (offset == 0) continue;
                if (_visited.Count >= MaxIfdCount)
                    throw Unsupported(_name, DirectoryStructureMessage);
                if (!_visited.Add(offset))
                {
                    Log.LogError($"IFD 链存在循环或重复目录引用：{offset}");
                    throw Unsupported(_name, DirectoryStructureMessage);
                }

                var next = await ReadDirectoryAsync(offset, root, queue, cancellationToken)
                    .ConfigureAwait(false);
                if (next != 0)
                {
                    ValidateDirectoryOffset(next, "next IFD");
                    queue.Enqueue((next, false));
                }
            }
        }

        public TiffLayout ToLayout()
        {
            if (_xmp is not { } entry)
                return new TiffLayout { BigEndian = _bigEndian, XmpEntry = null };

            if (_hasUnprovenVendorLayout)
                throw Unsupported(_name, _unprovenVendorReason ?? DirectoryStructureMessage);

            if (entry.Type is not (TypeByte or TypeUndefined))
                throw Unsupported(_name, XmpFormatMessage);
            if (entry.Count == 0) throw Unsupported(_name, XmpFormatMessage);
            if (entry.Count > MaxPacketLength)
                throw Unsupported(_name, XmpFormatMessage);

            var layout = new TiffLayout { BigEndian = _bigEndian, XmpEntry = entry };

            // 内联值就在 IFD0 entry 内，不与其它数据共用。
            if (entry.Count <= InlineValueCapacity) return layout;

            var offset = ValueOffset(_bigEndian, entry);
            var end = offset + entry.Count;
            if (offset < HeaderSize || end > _fileLength)
                throw Unsupported(_name, XmpFormatMessage);

            foreach (var range in _ranges)
            {
                if (range.Start < end && range.End > offset)
                {
                    Log.LogError(
                        $"tag 700 的 XMP 数据范围 {offset}+{entry.Count} 与{range.Kind} " +
                        $"{range.Start}+{range.End - range.Start} 共用字节");
                    throw Unsupported(
                        _name,
                        Strings.Reason.TiffSharedStorage(range.Kind));
                }
            }

            return layout;
        }

        private async Task<long> ReadDirectoryAsync(
            long offset,
            bool root,
            Queue<(long, bool)> queue,
            CancellationToken cancellationToken)
        {
            ValidateDirectoryOffset(offset, root ? "IFD0" : "目录");
            var countBytes = await _read(offset, 2, cancellationToken).ConfigureAwait(false);
            var entryCount = ReadUInt16(countBytes, _bigEndian);
            if (entryCount > MaxDirectoryEntries)
                throw Unsupported(_name, DirectoryStructureMessage);
            _totalEntries += entryCount;
            if (_totalEntries > MaxTotalEntries)
                throw Unsupported(_name, DirectoryStructureMessage);

            var tableOffset = offset + 2L;
            var tableLength = entryCount * (long)EntrySize + 4;
            if (tableOffset + tableLength > _fileLength)
                throw Unsupported(_name, DirectoryStructureMessage);
            var table = await _read(tableOffset, (int)tableLength, cancellationToken).ConfigureAwait(false);
            _ranges.Add(new ProtectedRange(offset, tableOffset + tableLength, "目录表"));

            var chunkTags = new Dictionary<ushort, TiffEntry>();
            TiffEntry? panasonicRawOffset = null;
            TiffEntry? panasonicRawFormat = null;
            TiffEntry? panasonicCameraIfd = null;
            bool hasPanasonicPrivateStrips = false;
            TiffEntry? olympusMakerNote = null;

            for (var index = 0; index < entryCount; index++)
            {
                var raw = table.AsSpan(index * EntrySize, EntrySize).ToArray();
                var entry = new TiffEntry(
                    ReadUInt16(raw, _bigEndian),
                    ReadUInt16(raw.AsSpan(2), _bigEndian),
                    ReadUInt32(raw.AsSpan(4), _bigEndian),
                    tableOffset + index * (long)EntrySize,
                    raw);
                var totalSize = TypeSize(entry.Tag, entry.Type) * (long)entry.Count;
                if (entry.Tag == XmpTag)
                {
                    if (!root)
                    {
                        Log.LogError($"非 IFD0 目录 {offset} 中出现 XMP tag 700");
                        throw Unsupported(_name, DirectoryStructureMessage);
                    }

                    if (_xmp is not null)
                    {
                        Log.LogError("IFD0 含重复的 XMP tag 700");
                        throw Unsupported(_name, DirectoryStructureMessage);
                    }

                    _xmp = entry;
                    continue;
                }

                if (totalSize > InlineValueCapacity)
                    AddDataRange(entry, totalSize);

                if (_flavor == TiffFlavor.PanasonicRw2 && root)
                {
                    if (entry.Tag == TagPanasonicRawOffset) panasonicRawOffset = entry;
                    else if (entry.Tag == TagPanasonicRawFormat) panasonicRawFormat = entry;
                    else if (entry.Tag == TagPanasonicCameraIfd) panasonicCameraIfd = entry;
                    else if (entry.Tag is >= TagPanasonicStripMin and <= TagPanasonicStripMax)
                        hasPanasonicPrivateStrips = true;
                }
                else if (_flavor == TiffFlavor.OlympusOrf && entry.Tag == TagMakerNote)
                {
                    olympusMakerNote = entry;
                }

                switch (entry.Tag)
                {
                    case TagSubIfds:
                    case TagExifIfd:
                    case TagGpsIfd:
                    case TagInteropIfd:
                        foreach (var value in await ReadValuesAsync(entry, cancellationToken)
                                     .ConfigureAwait(false))
                        {
                            if (value is <= 0 or > int.MaxValue) continue;
                            ValidateDirectoryOffset(value, $"tag {entry.Tag} 指向的目录");
                            queue.Enqueue((value, false));
                        }

                        break;
                    case TagStripOffsets:
                    case TagTileOffsets:
                    case TagStripByteCounts:
                    case TagTileByteCounts:
                    case TagJpegInterchangeFormat:
                    case TagJpegInterchangeFormatLength:
                        chunkTags[entry.Tag] = entry;
                        break;
                }
            }

            if (_flavor == TiffFlavor.PanasonicRw2 && root)
            {
                await ProtectPanasonicRootAsync(
                    chunkTags, panasonicRawOffset, panasonicRawFormat, panasonicCameraIfd,
                    hasPanasonicPrivateStrips, queue, cancellationToken).ConfigureAwait(false);
            }
            else
            {
                await AddDataRangesAsync(chunkTags, TagStripOffsets, TagStripByteCounts, "strip 数据", cancellationToken)
                    .ConfigureAwait(false);
            }

            await AddDataRangesAsync(chunkTags, TagTileOffsets, TagTileByteCounts, "tile 数据", cancellationToken)
                .ConfigureAwait(false);

            bool hasJpegOff = chunkTags.TryGetValue(TagJpegInterchangeFormat, out var thumbnail);
            bool hasJpegLen = chunkTags.TryGetValue(TagJpegInterchangeFormatLength, out var thumbnailLength);
            if (hasJpegOff != hasJpegLen)
                throw Unsupported(_name, DirectoryStructureMessage);
            if (hasJpegOff && hasJpegLen)
            {
                var thumbnailOffset = await ReadValuesAsync(thumbnail!, cancellationToken).ConfigureAwait(false);
                var thumbnailBytes = await ReadValuesAsync(thumbnailLength!, cancellationToken)
                    .ConfigureAwait(false);
                if (thumbnailOffset.Count != thumbnailBytes.Count)
                    throw Unsupported(_name, DirectoryStructureMessage);
                for (var index = 0; index < thumbnailOffset.Count; index++)
                    AddValidatedRange(thumbnailOffset[index], thumbnailBytes[index], "JPEG 缩略图");
            }

            if (olympusMakerNote is not null)
                await ProtectOlympusMakerNoteAsync(olympusMakerNote, cancellationToken).ConfigureAwait(false);

            return ReadUInt32(table.AsSpan(entryCount * EntrySize), _bigEndian);
        }

        private async Task AddDataRangesAsync(
            Dictionary<ushort, TiffEntry> chunkTags,
            ushort offsetsTag,
            ushort lengthsTag,
            string kind,
            CancellationToken cancellationToken)
        {
            bool hasOffsets = chunkTags.TryGetValue(offsetsTag, out var offsets);
            bool hasLengths = chunkTags.TryGetValue(lengthsTag, out var lengths);
            if (!hasOffsets && !hasLengths)
                return;
            if (hasOffsets != hasLengths)
                throw Unsupported(_name, DirectoryStructureMessage);

            var offsetsValues = await ReadValuesAsync(offsets!, cancellationToken).ConfigureAwait(false);
            var lengthValues = await ReadValuesAsync(lengths!, cancellationToken).ConfigureAwait(false);
            if (offsetsValues.Count != lengthValues.Count)
                throw Unsupported(_name, DirectoryStructureMessage);

            for (var index = 0; index < offsetsValues.Count; index++)
                AddValidatedRange(offsetsValues[index], lengthValues[index], kind);
        }

        private async Task ProtectPanasonicRootAsync(
            Dictionary<ushort, TiffEntry> chunkTags,
            TiffEntry? rawOffsetEntry,
            TiffEntry? rawFormatEntry,
            TiffEntry? cameraIfdEntry,
            bool hasPrivateStrips,
            Queue<(long Offset, bool Root)> queue,
            CancellationToken cancellationToken)
        {
            // RW2/RWL 私有格式 8（tag 0x40–0x48 条带表）或未声明有效 RAW 偏移时无法证明独占，保守拒写。
            if (hasPrivateStrips)
            {
                MarkUnprovenVendorLayout("Panasonic RW2 私有条带布局未覆盖安全证明");
                return;
            }

            if (rawFormatEntry is not null)
            {
                var formats = await ReadValuesAsync(rawFormatEntry, cancellationToken).ConfigureAwait(false);
                if (formats.Count != 1 || formats[0] is < 2 or > 7)
                {
                    MarkUnprovenVendorLayout("Panasonic RW2 私有压缩格式未覆盖安全证明");
                    return;
                }
            }

            // CameraIFD (0x120)：外置大值（常见 UNDEFINED 块）已由 AddDataRange 整块保护；
            // 内联 4 字节 LONG/IFD 偏移则纳入有界目录队列遍历保护，其余异常内联形式标记未证明。
            if (cameraIfdEntry is not null &&
                TypeSize(cameraIfdEntry.Tag, cameraIfdEntry.Type) * (long)cameraIfdEntry.Count <= InlineValueCapacity)
            {
                if (cameraIfdEntry.Count == 1 && cameraIfdEntry.Type is 4 or 13)
                {
                    long cameraIfdOffset = ReadUInt32(cameraIfdEntry.Raw.AsSpan(8, 4), _bigEndian);
                    if (cameraIfdOffset < HeaderSize || (cameraIfdOffset & 1) != 0 || cameraIfdOffset + 2 > _fileLength)
                    {
                        MarkUnprovenVendorLayout("Panasonic RW2 CameraIFD 偏移越界");
                        return;
                    }
                    queue.Enqueue((cameraIfdOffset, false));
                }
                else
                {
                    MarkUnprovenVendorLayout("Panasonic RW2 CameraIFD 偏移结构异常");
                    return;
                }
            }

            bool protectedSensorData = false;
            if (rawOffsetEntry is not null)
            {
                var rawOffsets = await ReadValuesAsync(rawOffsetEntry, cancellationToken).ConfigureAwait(false);
                if (rawOffsets.Count != 1 || rawOffsets[0] < HeaderSize || rawOffsets[0] >= _fileLength)
                {
                    MarkUnprovenVendorLayout("Panasonic RW2 私有 RAW 偏移（0x118）非法");
                    return;
                }
                _ranges.Add(new ProtectedRange(rawOffsets[0], _fileLength, "Panasonic RAW 传感器数据"));
                protectedSensorData = true;
            }

            bool hasStripOff = chunkTags.TryGetValue(TagStripOffsets, out var stripOffsets);
            bool hasStripLen = chunkTags.TryGetValue(TagStripByteCounts, out var stripLengths);
            if (hasStripOff || hasStripLen)
            {
                if (hasStripOff != hasStripLen)
                {
                    MarkUnprovenVendorLayout("Panasonic RW2 strip 偏移与长度不配对");
                    return;
                }

                var offVals = await ReadValuesAsync(stripOffsets!, cancellationToken).ConfigureAwait(false);
                var lenVals = await ReadValuesAsync(stripLengths!, cancellationToken).ConfigureAwait(false);
                if (offVals.Count != lenVals.Count)
                {
                    MarkUnprovenVendorLayout("Panasonic RW2 strip 偏移与长度数量不等");
                    return;
                }

                for (int i = 0; i < offVals.Count; i++)
                {
                    long off = offVals[i];
                    long len = lenVals[i];
                    if (off == uint.MaxValue && len == 0 && protectedSensorData)
                        continue; // Panasonic 标准占位：由 0x118 承载传感器偏移
                    if (off >= HeaderSize && off < _fileLength && len == 0)
                    {
                        _ranges.Add(new ProtectedRange(off, _fileLength, "Panasonic strip 传感器数据"));
                        protectedSensorData = true;
                        continue;
                    }
                    AddValidatedRange(off, len, "strip 数据");
                    if (len > 0) protectedSensorData = true;
                }
            }

            if (!protectedSensorData)
                MarkUnprovenVendorLayout("Panasonic RW2 缺少可验证的传感器数据范围");
        }

        private async Task ProtectOlympusMakerNoteAsync(TiffEntry makerNote, CancellationToken cancellationToken)
        {
            long totalSize = TypeSize(makerNote.Tag, makerNote.Type) * (long)makerNote.Count;
            if (totalSize <= InlineValueCapacity)
            {
                MarkUnprovenVendorLayout("Olympus MakerNote 布局异常");
                return;
            }

            long mnStart = ValueOffset(_bigEndian, makerNote);
            if (mnStart < HeaderSize || totalSize > _fileLength - mnStart)
            {
                MarkUnprovenVendorLayout("Olympus MakerNote 越界");
                return;
            }

            int probeLen = (int)Math.Min(totalSize, 24);
            if (probeLen < 12)
            {
                MarkUnprovenVendorLayout("Olympus MakerNote 头部过短");
                return;
            }

            var header = await _read(mnStart, probeLen, cancellationToken).ConfigureAwait(false);
            long baseOffset;
            long ifdOffset;
            bool mnBigEndian;

            if (StartsWith(header, "OLYMPUS\0"u8) && probeLen >= 12)
            {
                mnBigEndian = ParseOrder(header.AsSpan(8, 2), out bool valid);
                if (!valid) { MarkUnprovenVendorLayout("Olympus MakerNote 字节序非法"); return; }
                baseOffset = mnStart;
                ifdOffset = mnStart + 12;
            }
            else if (StartsWith(header, "OM SYSTEM\0\0\0"u8) && probeLen >= 16)
            {
                mnBigEndian = ParseOrder(header.AsSpan(12, 2), out bool valid);
                if (!valid) { MarkUnprovenVendorLayout("OM SYSTEM MakerNote 字节序非法"); return; }
                baseOffset = mnStart;
                ifdOffset = mnStart + 16;
            }
            else if (StartsWith(header, "OLYMP\0"u8) && probeLen >= 8)
            {
                mnBigEndian = _bigEndian;
                baseOffset = 0;
                ifdOffset = mnStart + 8;
            }
            else
            {
                MarkUnprovenVendorLayout("未识别的 Olympus/OM MakerNote 头");
                return;
            }

            await ProtectOlympusSubTreeAsync(ifdOffset, baseOffset, mnBigEndian, depth: 0, cancellationToken)
                .ConfigureAwait(false);
        }

        private async Task ProtectOlympusSubTreeAsync(
            long ifdOffset,
            long baseOffset,
            bool bigEndian,
            int depth,
            CancellationToken cancellationToken)
        {
            if (depth > 3 || ifdOffset < HeaderSize || ifdOffset + 2 > _fileLength)
            {
                MarkUnprovenVendorLayout("Olympus 私有目录越界或嵌套过深");
                return;
            }

            if (!_visited.Add(ifdOffset))
            {
                MarkUnprovenVendorLayout("Olympus 私有目录存在循环引用");
                return;
            }

            var countBytes = await _read(ifdOffset, 2, cancellationToken).ConfigureAwait(false);
            ushort count = ReadUInt16(countBytes, bigEndian);
            if (count > MaxDirectoryEntries)
            {
                MarkUnprovenVendorLayout("Olympus 私有目录条目数超限");
                return;
            }

            long tableStart = ifdOffset + 2L;
            long tableLen = count * (long)EntrySize;
            if (tableLen > _fileLength - tableStart)
            {
                MarkUnprovenVendorLayout("Olympus 私有目录表越界");
                return;
            }

            var table = await _read(tableStart, (int)tableLen, cancellationToken).ConfigureAwait(false);
            _ranges.Add(new ProtectedRange(ifdOffset, tableStart + tableLen, "Olympus 私有目录"));

            long? previewStart = null;
            long? previewLength = null;

            for (int i = 0; i < count; i++)
            {
                var raw = table.AsSpan(i * EntrySize, EntrySize);
                ushort tag = ReadUInt16(raw, bigEndian);
                ushort type = ReadUInt16(raw.Slice(2, 2), bigEndian);
                uint cnt = ReadUInt32(raw.Slice(4, 4), bigEndian);
                uint rawVal = ReadUInt32(raw.Slice(8, 4), bigEndian);

                int elemSize = TryTypeSize(type);
                if (elemSize <= 0)
                {
                    MarkUnprovenVendorLayout($"Olympus 私有目录含未识别数据类型（tag=0x{tag:X4}, type={type}）");
                    return;
                }

                long byteLen = elemSize * (long)cnt;
                if (byteLen > InlineValueCapacity)
                {
                    long extStart = baseOffset + rawVal;
                    if (extStart < HeaderSize || byteLen > _fileLength - extStart)
                    {
                        MarkUnprovenVendorLayout($"Olympus 私有数据越界（tag=0x{tag:X4}）");
                        return;
                    }

                    _ranges.Add(new ProtectedRange(extStart, extStart + byteLen, "Olympus 私有数据"));
                }

                if (depth == 0 && tag is TagOlympusEquipment or TagOlympusCameraSettings or 0x2030 or 0x2031
                    or TagOlympusImageProcessing or 0x2050 or TagOlympusRawInfo or 0x4000)
                {
                    if (cnt == 1 && type is 4 or 13)
                    {
                        await ProtectOlympusSubTreeAsync(baseOffset + rawVal, baseOffset, bigEndian, depth + 1, cancellationToken)
                            .ConfigureAwait(false);
                        if (_hasUnprovenVendorLayout) return;
                    }
                    else
                    {
                        MarkUnprovenVendorLayout($"Olympus 私有子目录编码未覆盖（tag=0x{tag:X4}, type={type}, count={cnt}）");
                        return;
                    }
                }
                else if (depth == 0 && tag == TagOlympusThumbnail && byteLen > InlineValueCapacity)
                {
                    long thumbOff = baseOffset + rawVal;
                    if (thumbOff < HeaderSize || byteLen > _fileLength - thumbOff)
                    {
                        MarkUnprovenVendorLayout("Olympus 私有缩略图越界");
                        return;
                    }

                    _ranges.Add(new ProtectedRange(thumbOff, thumbOff + byteLen, "Olympus 私有缩略图"));
                }
                else if (depth == 1)
                {
                    if (tag == TagOlympusPreviewStart && cnt == 1 && type == 4) previewStart = rawVal;
                    else if (tag == TagOlympusPreviewLength && cnt == 1 && type == 4) previewLength = rawVal;
                }
            }

            if (previewStart.HasValue != previewLength.HasValue)
            {
                MarkUnprovenVendorLayout("Olympus 预览图偏移与长度配对缺失");
                return;
            }

            if (previewStart is { } pStart && previewLength is { } pLen && pLen > 0)
            {
                // 按 MakerNote 头部确定的真实基址（OLYMPUS/OM SYSTEM 为 mnStart，旧 OLYMP 为 0）保护预览 JPEG。
                long relStart = baseOffset + pStart;
                if (relStart < HeaderSize || pLen > _fileLength - relStart)
                {
                    MarkUnprovenVendorLayout("Olympus 预览图偏移越界");
                    return;
                }
                _ranges.Add(new ProtectedRange(relStart, relStart + pLen, "Olympus 预览图"));
            }
        }

        private void MarkUnprovenVendorLayout(string reason)
        {
            _hasUnprovenVendorLayout = true;
            _unprovenVendorReason ??= reason.StartsWith(UnprovenVendorLayoutPrefix, StringComparison.Ordinal)
                ? reason
                : UnprovenVendorLayoutPrefix + reason;
        }

        private void AddDataRange(TiffEntry entry, long totalSize)
        {
            var start = ReadUInt32(entry.Raw.AsSpan(8, 4), _bigEndian);
            AddValidatedRange(start, totalSize, "其它元数据");
        }

        private void AddValidatedRange(long start, long length, string kind)
        {
            if (length == 0) return;
            if (start < HeaderSize || length < 0 || start >= _fileLength || length > _fileLength - start)
                throw Unsupported(_name, DirectoryStructureMessage);
            _ranges.Add(new ProtectedRange(start, start + length, kind));
        }

        private async Task<List<long>> ReadValuesAsync(
            TiffEntry entry,
            CancellationToken cancellationToken)
        {
            if (entry.Count > MaxArrayValues)
                throw Unsupported(_name, DirectoryStructureMessage);
            var values = new List<long>();
            if (entry.Count == 0) return values;

            var entrySize = TypeSize(entry.Tag, entry.Type);
            var totalSize = entrySize * (long)entry.Count;
            if (totalSize is <= 0 or > int.MaxValue || totalSize > MaxArrayBytes)
                throw Unsupported(_name, DirectoryStructureMessage);
            var baseOffset = ValueOffset(_bigEndian, entry);
            if (baseOffset < HeaderSize || totalSize > _fileLength - baseOffset)
                throw Unsupported(_name, DirectoryStructureMessage);

            var bytes = await _read(baseOffset, (int)totalSize, cancellationToken).ConfigureAwait(false);
            for (var index = 0; index < entry.Count; index++)
            {
                values.Add(entrySize switch
                {
                    1 => bytes[index],
                    2 => ReadUInt16(bytes.AsSpan(index * 2, 2), _bigEndian),
                    _ => ReadUInt32(bytes.AsSpan(index * 4, 4), _bigEndian),
                });
            }

            return values;
        }

        private void ValidateDirectoryOffset(long offset, string what)
        {
            if (offset < HeaderSize || (offset & 1) != 0 || offset + 2 > _fileLength)
            {
                Log.LogError($"{what}偏移无效：{offset}");
                throw Unsupported(_name, DirectoryStructureMessage);
            }
        }
    }

    private static long ValueOffset(bool bigEndian, TiffEntry entry) =>
        TypeSize(entry.Tag, entry.Type) * (long)entry.Count <= InlineValueCapacity
            ? entry.Offset + 8
            : ReadUInt32(entry.Raw.AsSpan(8, 4), bigEndian);

    private static int TypeSize(ushort tag, ushort type)
    {
        int size = TryTypeSize(type);
        return size > 0 ? size : throw new StorageException(StorageError.Unsupported, DirectoryStructureMessage);
    }

    private static int TryTypeSize(ushort type) => type switch
    {
        1 or 2 or 6 or 7 => 1,
        3 or 8 => 2,
        4 or 9 or 11 or 13 => 4,
        5 or 10 or 12 => 8,
        16 or 17 or 18 => 8,
        _ => 0,
    };

    private static bool StartsWith(ReadOnlySpan<byte> data, ReadOnlySpan<byte> prefix) =>
        data.Length >= prefix.Length && data[..prefix.Length].SequenceEqual(prefix);

    private static bool ParseOrder(ReadOnlySpan<byte> bytes, out bool valid)
    {
        if (bytes.Length >= 2 && bytes[0] == (byte)'I' && bytes[1] == (byte)'I')
        {
            valid = true;
            return false;
        }
        if (bytes.Length >= 2 && bytes[0] == (byte)'M' && bytes[1] == (byte)'M')
        {
            valid = true;
            return true;
        }
        valid = false;
        return false;
    }

    private static RangeReader ForSession(IStorageRandomAccessSession session) =>
        (offset, length, cancellationToken) =>
            XmpContainerIO.ReadExactlyAsync(session, offset, length, cancellationToken);

    private static ushort ReadUInt16(ReadOnlySpan<byte> source, bool bigEndian) =>
        bigEndian
            ? BinaryPrimitives.ReadUInt16BigEndian(source)
            : BinaryPrimitives.ReadUInt16LittleEndian(source);

    private static uint ReadUInt32(ReadOnlySpan<byte> source, bool bigEndian) =>
        bigEndian
            ? BinaryPrimitives.ReadUInt32BigEndian(source)
            : BinaryPrimitives.ReadUInt32LittleEndian(source);

    private static StorageException Unsupported(string name, string reason) =>
        new(StorageError.Unsupported, Strings.Pattern.ItemDetail(name, reason));

    private delegate Task<byte[]> RangeReader(long offset, int length, CancellationToken cancellationToken);

    private readonly record struct ProtectedRange(long Start, long End, string Kind);

    private sealed record TiffEntry(ushort Tag, ushort Type, uint Count, long Offset, byte[] Raw);

    private sealed class TiffLayout
    {
        public required bool BigEndian { get; init; }
        public required TiffEntry? XmpEntry { get; init; }
    }
}
