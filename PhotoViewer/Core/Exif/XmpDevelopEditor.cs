using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Xml;
using System.Xml.Linq;
using XmpCore;

namespace PhotoViewer.Core.Exif;

/// <summary>
/// Camera Raw sidecar 的纯内存 <c>crs</c> 标量编辑器与写前/写后共享硬自检。
/// 只按命名空间 URI 与本地名定位目标 <c>rdf:Description</c> 上的标量，保持原属性/简单元素形态；
/// 不改动其它 XML 结构，不使用 XmpCore 序列化，不扩展评分最小区间写接口。
/// </summary>
public static class XmpDevelopEditor
{
    internal static readonly XNamespace Crs = XmpDevelopNamespaces.CameraRaw;
    internal static readonly XNamespace Rdf = XmpDevelopNamespaces.Rdf;
    internal static readonly XNamespace XmpMeta = XmpDevelopNamespaces.XmpMeta;
    internal static readonly XName XmpRatingName = XNamespace.Get(XmpRatingReader.XmpNamespace) + "Rating";
    internal static readonly XName HasSettingsName = Crs + "HasSettings";
    internal static readonly XName AlreadyAppliedName = Crs + "AlreadyApplied";
    private const string PlaceholderRawFileName = "sidecar.raw";

    internal static readonly string[] HslColors =
    [
        "Red", "Orange", "Yellow", "Green", "Aqua", "Blue", "Purple", "Magenta",
    ];

    private static readonly HashSet<string> ReservedEditNames = new(StringComparer.Ordinal)
    {
        "Version",
        "HasSettings",
        "AlreadyApplied",
        "CompressedSettings",
    };

    public static XmpDevelopPackageResult ApplyEdits(
        byte[] originalPacket,
        IReadOnlyList<XmpDevelopScalarEdit> edits)
    {
        ArgumentNullException.ThrowIfNull(originalPacket);
        ArgumentNullException.ThrowIfNull(edits);

        if (originalPacket.Length == 0)
            return XmpDevelopPackageResult.Failure("原始 XMP 包为空");
        if (edits.Count == 0)
            return XmpDevelopPackageResult.Failure("编辑列表为空，不执行调色保存");

        if (!ValidateEdits(edits, out var editError))
            return XmpDevelopPackageResult.Failure(editError!);

        try
        {
            var beforeDoc = LoadDocument(originalPacket);
            var beforeTarget = FindSingleTargetDescription(beforeDoc);
            var beforeRating = ReadSidecarRating(originalPacket);

            if (beforeRating.State is not (XmpRatingState.Missing or XmpRatingState.Rated or XmpRatingState.Rejected))
                return XmpDevelopPackageResult.Failure($"sidecar Rating 状态不支持调色合并：{beforeRating.State}");

            var alreadyApplied = ResolveScalarSlot(beforeTarget, AlreadyAppliedName);
            if (GetSlotValue(alreadyApplied) is { } applied &&
                applied.Trim().Equals("True", StringComparison.OrdinalIgnoreCase))
            {
                return XmpDevelopPackageResult.Failure("输入 AlreadyApplied=True，拒绝重复应用调色设置");
            }

            var hasSettings = ResolveScalarSlot(beforeTarget, HasSettingsName);
            if (GetSlotValue(hasSettings) is { } settings &&
                settings.Trim().Equals("False", StringComparison.OrdinalIgnoreCase))
            {
                return XmpDevelopPackageResult.Failure("输入 HasSettings=False，拒绝重复应用调色设置");
            }

            var editDoc = new XDocument(beforeDoc);
            var target = FindSingleTargetDescription(editDoc);
            foreach (var edit in edits)
            {
                SetScalarPreservingForm(target, XName.Get(edit.LocalName, edit.NamespaceUri), edit.Value);
            }

            SetScalarPreservingForm(target, HasSettingsName, "True");

            var serialized = Serialize(editDoc);
            if (beforeRating.State != XmpRatingState.Missing)
            {
                if (!XmpRatingSpanLocator.TryNormalizeRatingWhitespace(serialized, out var normalized, out var normReason) ||
                    normalized == null)
                {
                    return XmpDevelopPackageResult.Failure($"Rating 邻域空白规范化失败：{normReason}");
                }

                serialized = normalized;
            }

            return VerifyEditedPacket(originalPacket, serialized, edits);
        }
        catch (Exception exception) when (IsDocumentException(exception))
        {
            return XmpDevelopPackageResult.Failure($"调色 XMP 合并失败：{exception.Message}");
        }
    }

    /// <summary>
    /// 受控 XML 侧车评分写核心：只插入或更新唯一目标 <c>rdf:Description</c> 上的 <c>xmp:Rating</c>
    /// （缺失时以属性形态写入，已存在时保持属性/简单元素形态），保留其它 XML 语义与 <c>Table_*</c> 负载，
    /// 并保证 <c>xmp:Rating</c> 后至少两个 XML 空白以维持最小区间原位写能力。
    /// 不申请物理写锁，供外层评分事务在已持 STOR-09 物理锁时调用。
    /// </summary>
    public static XmpDevelopPackageResult ApplySidecarRatingEdit(byte[] originalPacket, int rating)
    {
        ArgumentNullException.ThrowIfNull(originalPacket);
        if (rating is < -1 or > 5)
            return XmpDevelopPackageResult.Failure("Rating 必须位于 -1..5");
        if (originalPacket.Length == 0)
            return XmpDevelopPackageResult.Failure("原始 XMP 包为空");

        try
        {
            var beforeDoc = LoadDocument(originalPacket);
            var beforeTarget = FindSingleTargetDescription(beforeDoc);
            var beforeRating = ReadSidecarRating(originalPacket);
            if (beforeRating.State is not (XmpRatingState.Missing or XmpRatingState.Rated or XmpRatingState.Rejected))
                return XmpDevelopPackageResult.Failure($"sidecar Rating 状态不支持评分整包写：{beforeRating.State}");

            var beforeSlot = ResolveScalarSlot(beforeTarget, XmpRatingName);
            if (beforeSlot.Kind == ScalarSlotKind.Missing && beforeRating.State != XmpRatingState.Missing)
                return XmpDevelopPackageResult.Failure("目标 Description 缺少直接 xmp:Rating，但包内存在无法唯一归属的 Rating");

            var editDoc = new XDocument(beforeDoc);
            var target = FindSingleTargetDescription(editDoc);
            if (beforeSlot.Kind == ScalarSlotKind.Missing)
            {
                var declared = target.GetNamespaceOfPrefix("xmp");
                if (declared == null)
                {
                    target.Add(new XAttribute(XNamespace.Xmlns + "xmp", XmpRatingReader.XmpNamespace));
                }
                else if (declared != XmpRatingReader.XmpNamespace)
                {
                    return XmpDevelopPackageResult.Failure("xmp 前缀已绑定到不同命名空间");
                }
            }

            SetScalarPreservingForm(target, XmpRatingName, FormatInvariant(rating));
            var serialized = Serialize(editDoc);
            if (!XmpRatingSpanLocator.TryNormalizeRatingWhitespace(serialized, out var normalized, out var normReason) ||
                normalized == null)
            {
                return XmpDevelopPackageResult.Failure($"Rating 邻域空白规范化失败：{normReason}");
            }

            return VerifySidecarRatingPacket(originalPacket, normalized, rating);
        }
        catch (Exception exception) when (IsDocumentException(exception))
        {
            return XmpDevelopPackageResult.Failure($"侧车评分包合并失败：{exception.Message}");
        }
    }

    /// <summary>
    /// 侧车评分整包写后的硬自检：只放行目标 <c>xmp:Rating</c>（并保持属性/简单元素形态），
    /// 非目标 XML 结构语义与 <c>Table_*</c> SHA-256 全部不变，Rating 语义严格匹配目标值，
    /// 且 <c>xmp:Rating</c> 邻域空白与 <c>-1 ↔ 5</c> 双向原位写预演通过。
    /// </summary>
    public static XmpDevelopPackageResult VerifySidecarRatingPacket(
        byte[] originalPacket,
        byte[] candidatePacket,
        int expectedRating)
    {
        ArgumentNullException.ThrowIfNull(originalPacket);
        ArgumentNullException.ThrowIfNull(candidatePacket);
        if (expectedRating is < -1 or > 5)
            return XmpDevelopPackageResult.Failure("Rating 必须位于 -1..5");

        try
        {
            var beforeDoc = LoadDocument(originalPacket);
            var afterDoc = LoadDocument(candidatePacket);
            var beforeTarget = FindSingleTargetDescription(beforeDoc);
            var afterTarget = FindSingleTargetDescription(afterDoc);

            var beforeSlot = ResolveScalarSlot(beforeTarget, XmpRatingName);
            var afterSlot = ResolveScalarSlot(afterTarget, XmpRatingName);
            var expectedKind = beforeSlot.Kind == ScalarSlotKind.Missing
                ? ScalarSlotKind.Attribute
                : beforeSlot.Kind;
            if (afterSlot.Kind != expectedKind ||
                GetSlotValue(afterSlot) != FormatInvariant(expectedRating))
            {
                return XmpDevelopPackageResult.Failure("目标 xmp:Rating 值或属性/元素形态不符合预期");
            }

            if (beforeSlot.Kind == ScalarSlotKind.Missing &&
                ReadSidecarRating(originalPacket).State != XmpRatingState.Missing)
            {
                return XmpDevelopPackageResult.Failure("原始包已存在非直接 xmp:Rating，拒绝重复插入");
            }

            var allowedNames = new HashSet<XName> { XmpRatingName };
            if (!AreStructurallyEqualOutsideTargets(
                    beforeDoc, afterDoc, beforeTarget, afterTarget, allowedNames))
            {
                return XmpDevelopPackageResult.Failure("非目标 XML 结构或属性语义发生变化");
            }

            if (!CollectTableDigests(beforeDoc).SequenceEqual(CollectTableDigests(afterDoc)))
                return XmpDevelopPackageResult.Failure("Table_* 负载 SHA-256 发生变化");

            var afterRating = ReadSidecarRating(candidatePacket);
            var expectedState = expectedRating == -1 ? XmpRatingState.Rejected : XmpRatingState.Rated;
            if (afterRating.State != expectedState || afterRating.Value != expectedRating)
            {
                return XmpDevelopPackageResult.Failure(
                    $"Rating 语义不符合预期：{afterRating.State}/{afterRating.Value}");
            }

            return VerifyRatingNeighborhoodAndRehearsal(candidatePacket, expectRating: true)
                ? XmpDevelopPackageResult.Success(candidatePacket)
                : XmpDevelopPackageResult.Failure("Rating 空白余量不足或 -1 ↔ 5 双向原位写预演失败");
        }
        catch (Exception exception) when (IsDocumentException(exception))
        {
            return XmpDevelopPackageResult.Failure($"侧车评分包自检失败：{exception.Message}");
        }
    }

    /// <summary>
    /// 目标 <c>rdf:Description</c> 是否已具备 Camera Raw 调色基线：已含 <c>crs:ProcessVersion</c>
    /// 或 <c>crs:HasSettings</c> 视为已有调色数据；主屏评分创建的最小纯评分 sidecar 返回 <c>false</c>。
    /// </summary>
    public static bool HasDevelopBaseline(byte[] packet)
    {
        ArgumentNullException.ThrowIfNull(packet);
        if (packet.Length == 0) return false;
        try
        {
            var document = LoadDocument(packet);
            var target = FindSingleTargetDescription(document);
            return HasDevelopBaselineCore(target);
        }
        catch (Exception exception) when (IsDocumentException(exception))
        {
            return false;
        }
    }

    /// <summary>
    /// 已有 sidecar 尚无调色基线时，以调用方提供的完整确定性 <see cref="XmpDevelopBaseline"/>
    /// 叠加显式 <paramref name="edits"/> 建立首次 Camera Raw 调色基线，并保留原有 <c>xmp:Rating</c>、
    /// 其它非冲突未知节点、非目标 XML 语义与 <c>Table_*</c> 负载。
    /// </summary>
    public static XmpDevelopPackageResult ApplyFirstDevelopBaseline(
        byte[] originalPacket,
        XmpDevelopBaseline baseline,
        IReadOnlyList<XmpDevelopScalarEdit> edits) =>
        ApplyFirstDevelopBaseline(originalPacket, baseline, edits, rawFileName: null);

    internal static XmpDevelopPackageResult ApplyFirstDevelopBaseline(
        byte[] originalPacket,
        XmpDevelopBaseline baseline,
        IReadOnlyList<XmpDevelopScalarEdit> edits,
        string? rawFileName)
    {
        ArgumentNullException.ThrowIfNull(originalPacket);
        ArgumentNullException.ThrowIfNull(baseline);
        ArgumentNullException.ThrowIfNull(edits);

        if (originalPacket.Length == 0)
            return XmpDevelopPackageResult.Failure("原始 XMP 包为空");
        if (!ValidateEdits(edits, out var editError))
            return XmpDevelopPackageResult.Failure(editError!);

        try
        {
            var beforeDoc = LoadDocument(originalPacket);
            var beforeTarget = FindSingleTargetDescription(beforeDoc);
            if (HasDevelopBaselineCore(beforeTarget))
                return XmpDevelopPackageResult.Failure("输入已有调色基线，拒绝重复初始化");

            var beforeRating = ReadSidecarRating(originalPacket);
            if (beforeRating.State is not (XmpRatingState.Missing or XmpRatingState.Rated or XmpRatingState.Rejected))
                return XmpDevelopPackageResult.Failure($"sidecar Rating 状态不支持首次调色基线写入：{beforeRating.State}");

            var alreadyApplied = ResolveScalarSlot(beforeTarget, AlreadyAppliedName);
            if (GetSlotValue(alreadyApplied) is { } applied &&
                applied.Trim().Equals("True", StringComparison.OrdinalIgnoreCase))
            {
                return XmpDevelopPackageResult.Failure("输入 AlreadyApplied=True，拒绝初始化调色基线");
            }

            string? resolvedRawFileName = ResolveRawFileName(beforeTarget, edits, rawFileName);
            string templateRawFileName = resolvedRawFileName ?? PlaceholderRawFileName;
            var templateDoc = LoadDocument(
                XmpDevelopBaselineBuilder.BuildPacket(templateRawFileName, null, baseline));
            var templateTarget = FindSingleTargetDescription(templateDoc);

            var editDoc = new XDocument(beforeDoc);
            var target = FindSingleTargetDescription(editDoc);
            var declaredCrs = target.GetNamespaceOfPrefix("crs");
            if (declaredCrs == null)
                target.Add(new XAttribute(XNamespace.Xmlns + "crs", XmpDevelopNamespaces.CameraRaw));
            else if (declaredCrs != XmpDevelopNamespaces.CameraRaw)
                return XmpDevelopPackageResult.Failure("crs 前缀已绑定到不同命名空间");

            foreach (var (name, value) in BuildExpectedBaselineScalars(baseline, resolvedRawFileName))
            {
                SetScalarPreservingForm(target, Crs + name, value);
            }

            foreach (var templateElement in templateTarget.Elements())
            {
                var baselineElement = new XElement(templateElement);
                var existing = target.Elements(baselineElement.Name).ToList();
                if (existing.Count == 0)
                {
                    target.Add(baselineElement);
                }
                else
                {
                    existing[0].ReplaceWith(baselineElement);
                    for (int index = 1; index < existing.Count; index++) existing[index].Remove();
                }
            }

            foreach (var edit in edits)
            {
                SetScalarPreservingForm(target, XName.Get(edit.LocalName, edit.NamespaceUri), edit.Value);
            }

            var serialized = Serialize(editDoc);
            if (beforeRating.State != XmpRatingState.Missing)
            {
                if (!XmpRatingSpanLocator.TryNormalizeRatingWhitespace(serialized, out var normalized, out var normReason) ||
                    normalized == null)
                {
                    return XmpDevelopPackageResult.Failure($"Rating 邻域空白规范化失败：{normReason}");
                }

                serialized = normalized;
            }

            return VerifyFirstDevelopBaseline(originalPacket, serialized, baseline, edits, resolvedRawFileName);
        }
        catch (Exception exception) when (IsDocumentException(exception))
        {
            return XmpDevelopPackageResult.Failure($"首次调色基线合并失败：{exception.Message}");
        }
    }

    public static XmpDevelopPackageResult VerifyFirstDevelopBaseline(
        byte[] originalPacket,
        byte[] candidatePacket,
        XmpDevelopBaseline baseline,
        IReadOnlyList<XmpDevelopScalarEdit> edits) =>
        VerifyFirstDevelopBaseline(originalPacket, candidatePacket, baseline, edits, rawFileName: null);

    internal static XmpDevelopPackageResult VerifyFirstDevelopBaseline(
        byte[] originalPacket,
        byte[] candidatePacket,
        XmpDevelopBaseline baseline,
        IReadOnlyList<XmpDevelopScalarEdit> edits,
        string? rawFileName)
    {
        ArgumentNullException.ThrowIfNull(originalPacket);
        ArgumentNullException.ThrowIfNull(candidatePacket);
        ArgumentNullException.ThrowIfNull(baseline);
        ArgumentNullException.ThrowIfNull(edits);

        if (!ValidateEdits(edits, out var editError))
            return XmpDevelopPackageResult.Failure(editError!);

        try
        {
            var beforeDoc = LoadDocument(originalPacket);
            var afterDoc = LoadDocument(candidatePacket);
            var beforeTarget = FindSingleTargetDescription(beforeDoc);
            var afterTarget = FindSingleTargetDescription(afterDoc);
            if (HasDevelopBaselineCore(beforeTarget))
                return XmpDevelopPackageResult.Failure("原始包已含调色基线，不是首次基线写入");

            var beforeRating = ReadSidecarRating(originalPacket);
            if (beforeRating.State is not (XmpRatingState.Missing or XmpRatingState.Rated or XmpRatingState.Rejected))
                return XmpDevelopPackageResult.Failure($"sidecar Rating 状态不支持首次调色基线校验：{beforeRating.State}");

            string? resolvedRawFileName = ResolveRawFileName(beforeTarget, edits, rawFileName);
            string templateRawFileName = resolvedRawFileName ?? PlaceholderRawFileName;
            var templateDoc = LoadDocument(
                XmpDevelopBaselineBuilder.BuildPacket(templateRawFileName, null, baseline));
            var templateTarget = FindSingleTargetDescription(templateDoc);

            var expectedScalars = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var pair in BuildExpectedBaselineScalars(baseline, resolvedRawFileName))
                expectedScalars[pair.Key] = pair.Value;
            foreach (var edit in edits)
                expectedScalars[edit.LocalName] = edit.Value;

            foreach (var pair in expectedScalars)
            {
                var name = Crs + pair.Key;
                var beforeSlot = ResolveScalarSlot(beforeTarget, name);
                var expectedKind = beforeSlot.Kind == ScalarSlotKind.Missing
                    ? ScalarSlotKind.Attribute
                    : beforeSlot.Kind;
                var afterSlot = ResolveScalarSlot(afterTarget, name);
                if (afterSlot.Kind != expectedKind || GetSlotValue(afterSlot) != pair.Value)
                {
                    return XmpDevelopPackageResult.Failure(
                        $"首次调色基线标量 crs:{pair.Key} 缺失、形态或值不符合预期");
                }
            }

            var templateElements = templateTarget.Elements().ToList();
            foreach (var templateElement in templateElements)
            {
                var matches = afterTarget.Elements(templateElement.Name).ToList();
                if (matches.Count != 1 || !AreSubtreesSemanticallyEqual(templateElement, matches[0]))
                {
                    return XmpDevelopPackageResult.Failure(
                        $"首次调色基线结构 crs:{templateElement.Name.LocalName} 不符合预期");
                }
            }

            var allowedAttributes = new HashSet<XName>(expectedScalars.Keys.Select(name => Crs + name));
            var allowedChildren = new HashSet<XName>(templateElements.Select(element => element.Name));
            foreach (var name in expectedScalars.Keys) allowedChildren.Add(Crs + name);

            if (!AreDocumentsEqualOutsideTarget(beforeDoc, afterDoc, beforeTarget, afterTarget))
                return XmpDevelopPackageResult.Failure("非目标 XML 结构或属性语义发生变化");
            if (!AreTargetContentsPreservedWithBaseline(
                    beforeTarget, afterTarget, allowedAttributes, allowedChildren))
            {
                return XmpDevelopPackageResult.Failure("目标 Description 原有非基线节点未完整保留");
            }

            if (!CollectTableDigests(beforeDoc).SequenceEqual(CollectTableDigests(afterDoc)))
                return XmpDevelopPackageResult.Failure("Table_* 负载 SHA-256 发生变化");

            var afterRating = ReadSidecarRating(candidatePacket);
            if (beforeRating.State != afterRating.State || beforeRating.Value != afterRating.Value)
            {
                return XmpDevelopPackageResult.Failure(
                    $"Rating 语义改变：{beforeRating.State}/{beforeRating.Value} -> {afterRating.State}/{afterRating.Value}");
            }

            return VerifyRatingNeighborhoodAndRehearsal(candidatePacket, beforeRating.State != XmpRatingState.Missing)
                ? XmpDevelopPackageResult.Success(candidatePacket)
                : XmpDevelopPackageResult.Failure("Rating 空白余量不足或 -1 ↔ 5 双向原位写预演失败");
        }
        catch (Exception exception) when (IsDocumentException(exception))
        {
            return XmpDevelopPackageResult.Failure($"首次调色基线自检失败：{exception.Message}");
        }
    }

    /// <summary>
    /// 写前与写后共用的硬自检：目标标量生效且形态保持、非目标 XML 结构语义全等、
    /// <c>Table_*</c> UTF-8 值 SHA-256 不变、<see cref="XmpRatingReader"/> 状态与值不变，
    /// 以及 Rating 邻域空白余量与 -1 ↔ 5 双向原位写预演。
    /// </summary>
    public static XmpDevelopPackageResult VerifyEditedPacket(
        byte[] originalPacket,
        byte[] candidatePacket,
        IReadOnlyList<XmpDevelopScalarEdit> expectedEdits)
    {
        ArgumentNullException.ThrowIfNull(originalPacket);
        ArgumentNullException.ThrowIfNull(candidatePacket);
        ArgumentNullException.ThrowIfNull(expectedEdits);

        if (!ValidateEdits(expectedEdits, out var editError))
            return XmpDevelopPackageResult.Failure(editError!);

        try
        {
            var beforeDoc = LoadDocument(originalPacket);
            var afterDoc = LoadDocument(candidatePacket);
            var beforeTarget = FindSingleTargetDescription(beforeDoc);
            var afterTarget = FindSingleTargetDescription(afterDoc);

            var allowedNames = new HashSet<XName>();
            foreach (var edit in expectedEdits)
            {
                var name = XName.Get(edit.LocalName, edit.NamespaceUri);
                allowedNames.Add(name);
                var beforeSlot = ResolveScalarSlot(beforeTarget, name);
                var afterSlot = ResolveScalarSlot(afterTarget, name);
                var expectedKind = beforeSlot.Kind == ScalarSlotKind.Missing
                    ? ScalarSlotKind.Attribute
                    : beforeSlot.Kind;
                if (afterSlot.Kind != expectedKind || GetSlotValue(afterSlot) != edit.Value)
                {
                    return XmpDevelopPackageResult.Failure(
                        $"目标 crs:{edit.LocalName} 值或属性/元素形态不符合预期");
                }
            }

            var hasSettingsAfter = ResolveScalarSlot(afterTarget, HasSettingsName);
            if (GetSlotValue(hasSettingsAfter) != "True")
                return XmpDevelopPackageResult.Failure("编辑保存后 HasSettings 必须为 True");

            allowedNames.Add(HasSettingsName);
            if (!AreStructurallyEqualOutsideTargets(
                    beforeDoc, afterDoc, beforeTarget, afterTarget, allowedNames))
            {
                return XmpDevelopPackageResult.Failure("非目标 XML 结构或属性语义发生变化");
            }

            if (!CollectTableDigests(beforeDoc).SequenceEqual(CollectTableDigests(afterDoc)))
                return XmpDevelopPackageResult.Failure("Table_* 负载 SHA-256 发生变化");

            var beforeRating = ReadSidecarRating(originalPacket);
            var afterRating = ReadSidecarRating(candidatePacket);
            if (beforeRating.State != afterRating.State || beforeRating.Value != afterRating.Value)
            {
                return XmpDevelopPackageResult.Failure(
                    $"Rating 语义改变：{beforeRating.State}/{beforeRating.Value} -> {afterRating.State}/{afterRating.Value}");
            }

            return VerifyRatingNeighborhoodAndRehearsal(candidatePacket, beforeRating.State != XmpRatingState.Missing)
                ? XmpDevelopPackageResult.Success(candidatePacket)
                : XmpDevelopPackageResult.Failure("Rating 空白余量不足或 -1 ↔ 5 双向原位写预演失败");
        }
        catch (Exception exception) when (IsDocumentException(exception))
        {
            return XmpDevelopPackageResult.Failure($"调色 XMP 自检失败：{exception.Message}");
        }
    }

    internal static bool VerifyRatingNeighborhoodAndRehearsal(byte[] packet, bool expectRating)
    {
        var snapshot = ReadSidecarRating(packet);
        if (!expectRating)
        {
            if (snapshot.State != XmpRatingState.Missing ||
                XmpRatingSpanLocator.TryLocate(packet, out _, out _))
            {
                return false;
            }

            return true;
        }

        if (snapshot.State is not (XmpRatingState.Rated or XmpRatingState.Rejected) ||
            !XmpRatingSpanLocator.TryLocate(packet, out var span, out _) ||
            CountXmlWhitespace(packet, span.MarkupEnd) < 2)
        {
            return false;
        }

        return XmpRatingSpanLocator.TrySetValue(packet, -1, out var toNegative, out _) &&
            toNegative != null &&
            XmpRatingSpanLocator.TrySetValue(toNegative, 5, out _, out _) &&
            XmpRatingSpanLocator.TrySetValue(packet, 5, out var toFive, out _) &&
            toFive != null &&
            XmpRatingSpanLocator.TrySetValue(toFive, -1, out _, out _);
    }

    internal static XDocument LoadDocument(byte[] packet)
    {
        if (packet.Length == 0) throw new XmlException("空 XML 包");
        if (packet.Length >= 2 &&
            ((packet[0] == 0xFF && packet[1] == 0xFE) || (packet[0] == 0xFE && packet[1] == 0xFF)))
        {
            throw new XmlException("只支持 UTF-8 XMP 包");
        }

        var settings = new XmlReaderSettings
        {
            DtdProcessing = DtdProcessing.Prohibit,
            XmlResolver = null,
            IgnoreComments = false,
            IgnoreProcessingInstructions = false,
            IgnoreWhitespace = false,
        };
        using var stream = new MemoryStream(packet, writable: false);
        using var reader = XmlReader.Create(stream, settings);
        return XDocument.Load(reader, LoadOptions.PreserveWhitespace | LoadOptions.SetLineInfo);
    }

    internal static byte[] Serialize(XDocument document)
    {
        var settings = new XmlWriterSettings
        {
            Encoding = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false),
            OmitXmlDeclaration = document.Declaration is null,
            Indent = false,
            NewLineHandling = NewLineHandling.None,
            CloseOutput = false,
        };
        using var stream = new MemoryStream();
        using (var writer = XmlWriter.Create(stream, settings))
        {
            document.Save(writer);
        }

        return stream.ToArray();
    }

    internal static XElement FindSingleTargetDescription(XDocument document)
    {
        var rdfs = document.Descendants(Rdf + "RDF").ToList();
        if (rdfs.Count != 1)
            throw new InvalidDataException($"XMP 必须包含唯一 rdf:RDF（实际 {rdfs.Count}）");

        var descriptions = rdfs[0].Elements(Rdf + "Description").ToList();
        if (descriptions.Count != 1)
            throw new InvalidDataException($"rdf:RDF 必须包含唯一顶层 rdf:Description（实际 {descriptions.Count}）");

        return descriptions[0];
    }

    internal enum ScalarSlotKind
    {
        Missing,
        Attribute,
        SimpleElement,
    }

    internal readonly record struct ScalarSlot(ScalarSlotKind Kind, XAttribute? Attribute, XElement? Element);

    internal static ScalarSlot ResolveScalarSlot(XElement description, XName name)
    {
        var attribute = description.Attribute(name);
        var elements = description.Elements(name).ToList();
        if (attribute != null && elements.Count > 0)
            throw new InvalidDataException($"{name.LocalName} 同时以属性和子元素出现");
        if (elements.Count > 1)
            throw new InvalidDataException($"{name.LocalName} 子元素重复（{elements.Count}）");

        if (attribute != null) return new ScalarSlot(ScalarSlotKind.Attribute, attribute, null);
        if (elements.Count == 1)
        {
            var element = elements[0];
            if (!IsSimpleElement(element))
                throw new InvalidDataException($"{name.LocalName} 不是简单标量元素");
            return new ScalarSlot(ScalarSlotKind.SimpleElement, null, element);
        }

        return new ScalarSlot(ScalarSlotKind.Missing, null, null);
    }

    internal static string? GetSlotValue(ScalarSlot slot) => slot.Kind switch
    {
        ScalarSlotKind.Attribute => slot.Attribute!.Value,
        ScalarSlotKind.SimpleElement => slot.Element!.Value,
        _ => null,
    };

    internal static void SetScalarPreservingForm(XElement description, XName name, string value)
    {
        var slot = ResolveScalarSlot(description, name);
        switch (slot.Kind)
        {
            case ScalarSlotKind.Attribute:
                slot.Attribute!.Value = value;
                break;
            case ScalarSlotKind.SimpleElement:
                slot.Element!.Value = value;
                break;
            default:
                description.SetAttributeValue(name, value);
                break;
        }
    }

    internal static XmpRatingSnapshot ReadSidecarRating(byte[] packet) =>
        XmpRatingReader.ReadPacket(packet, XmpRatingSource.Sidecar);

    private static bool HasDevelopBaselineCore(XElement target) =>
        ResolveScalarSlot(target, Crs + "ProcessVersion").Kind != ScalarSlotKind.Missing ||
        ResolveScalarSlot(target, HasSettingsName).Kind != ScalarSlotKind.Missing;

    private static string? ResolveRawFileName(
        XElement beforeTarget,
        IReadOnlyList<XmpDevelopScalarEdit> edits,
        string? rawFileName)
    {
        if (!string.IsNullOrWhiteSpace(rawFileName)) return rawFileName;
        string? existing = GetSlotValue(ResolveScalarSlot(beforeTarget, Crs + "RawFileName"));
        if (!string.IsNullOrWhiteSpace(existing)) return existing;
        foreach (var edit in edits)
        {
            if (string.Equals(edit.NamespaceUri, XmpDevelopNamespaces.CameraRaw, StringComparison.Ordinal) &&
                string.Equals(edit.LocalName, "RawFileName", StringComparison.Ordinal) &&
                !string.IsNullOrWhiteSpace(edit.Value))
            {
                return edit.Value;
            }
        }

        return null;
    }

    private static List<KeyValuePair<string, string>> BuildExpectedBaselineScalars(
        XmpDevelopBaseline baseline,
        string? resolvedRawFileName)
    {
        var scalars = XmpDevelopBaselineBuilder.BuildExpectedScalars(
            resolvedRawFileName ?? PlaceholderRawFileName,
            baseline);
        if (resolvedRawFileName == null)
            scalars.RemoveAll(pair => string.Equals(pair.Key, "RawFileName", StringComparison.Ordinal));
        return scalars;
    }

    private static bool ValidateEdits(IReadOnlyList<XmpDevelopScalarEdit> edits, out string? error)
    {
        var seen = new HashSet<XName>();
        foreach (var edit in edits)
        {
            if (edit == null || edit.Value == null)
            {
                error = "编辑项或编辑值不能为 null";
                return false;
            }

            if (!string.Equals(edit.NamespaceUri, XmpDevelopNamespaces.CameraRaw, StringComparison.Ordinal))
            {
                error = $"产品调色写器只接受 crs 命名空间（拒绝 {edit.NamespaceUri}）";
                return false;
            }

            if (string.IsNullOrEmpty(edit.LocalName) || !IsValidNcName(edit.LocalName))
            {
                error = "编辑项 localName 不是合法 XML 本地名";
                return false;
            }

            if (edit.LocalName.StartsWith("Table_", StringComparison.Ordinal) ||
                ReservedEditNames.Contains(edit.LocalName))
            {
                error = $"crs:{edit.LocalName} 属受保护结构/记账字段，不允许作为显式标量编辑目标";
                return false;
            }

            var name = XName.Get(edit.LocalName, edit.NamespaceUri);
            if (!seen.Add(name))
            {
                error = $"重复声明编辑目标 crs:{edit.LocalName}";
                return false;
            }
        }

        error = null;
        return true;
    }

    private static bool IsSimpleElement(XElement element)
    {
        if (element.Attributes().Any(attribute => !attribute.IsNamespaceDeclaration)) return false;
        foreach (var node in element.Nodes())
        {
            if (node.GetType() != typeof(XText)) return false;
        }

        return true;
    }

    private static bool AreStructurallyEqualOutsideTargets(
        XNode before,
        XNode after,
        XElement beforeTarget,
        XElement afterTarget,
        HashSet<XName> allowedNames)
    {
        if (before.GetType() != after.GetType()) return false;

        switch (before)
        {
            case XDocument beforeDocument:
            {
                var beforeChildren = SignificantChildren(beforeDocument.Nodes());
                var afterChildren = SignificantChildren(((XDocument)after).Nodes());
                return CompareChildList(beforeChildren, afterChildren);
            }
            case XElement beforeElement:
            {
                var afterElement = (XElement)after;
                if (beforeElement.Name != afterElement.Name) return false;

                bool isTarget = ReferenceEquals(beforeElement, beforeTarget) &&
                    ReferenceEquals(afterElement, afterTarget);
                var beforeAttributes = NonNamespaceAttributes(beforeElement, isTarget ? allowedNames : null);
                var afterAttributes = NonNamespaceAttributes(afterElement, isTarget ? allowedNames : null);
                if (beforeAttributes.Count != afterAttributes.Count ||
                    beforeAttributes.Any(pair =>
                        !afterAttributes.TryGetValue(pair.Key, out var value) ||
                        !string.Equals(pair.Value, value, StringComparison.Ordinal)))
                {
                    return false;
                }

                var beforeChildren = SignificantChildren(beforeElement.Nodes());
                var afterChildren = SignificantChildren(afterElement.Nodes());
                if (beforeChildren.Count != afterChildren.Count) return false;

                for (int index = 0; index < beforeChildren.Count; index++)
                {
                    if (isTarget &&
                        beforeChildren[index] is XElement beforeChild &&
                        afterChildren[index] is XElement afterChild &&
                        allowedNames.Contains(beforeChild.Name) &&
                        beforeChild.Name == afterChild.Name)
                    {
                        if (IsSimpleElement(beforeChild) != IsSimpleElement(afterChild)) return false;
                        continue;
                    }

                    if (!AreStructurallyEqualOutsideTargets(
                            beforeChildren[index], afterChildren[index], beforeTarget, afterTarget, allowedNames))
                    {
                        return false;
                    }
                }

                return true;
            }
            case XProcessingInstruction beforePi:
                var afterPi = (XProcessingInstruction)after;
                return string.Equals(beforePi.Target, afterPi.Target, StringComparison.Ordinal) &&
                    string.Equals(beforePi.Data, afterPi.Data, StringComparison.Ordinal);
            case XComment beforeComment:
                return string.Equals(beforeComment.Value, ((XComment)after).Value, StringComparison.Ordinal);
            case XText beforeText:
                return string.Equals(beforeText.Value, ((XText)after).Value, StringComparison.Ordinal);
            default:
                return false;
        }

        bool CompareChildList(List<XNode> left, List<XNode> right)
        {
            if (left.Count != right.Count) return false;
            for (int index = 0; index < left.Count; index++)
            {
                if (!AreStructurallyEqualOutsideTargets(
                        left[index], right[index], beforeTarget, afterTarget, allowedNames))
                {
                    return false;
                }
            }

            return true;
        }
    }

    private static Dictionary<XName, string> NonNamespaceAttributes(XElement element, HashSet<XName>? excluded)
    {
        var result = new Dictionary<XName, string>();
        foreach (var attribute in element.Attributes())
        {
            if (attribute.IsNamespaceDeclaration) continue;
            if (excluded != null && excluded.Contains(attribute.Name)) continue;
            result[attribute.Name] = attribute.Value;
        }

        return result;
    }

    private static List<XNode> SignificantChildren(IEnumerable<XNode> nodes) =>
        nodes.Where(node => node.GetType() != typeof(XText) || !string.IsNullOrWhiteSpace(((XText)node).Value))
            .ToList();

    private static bool AreDocumentsEqualOutsideTarget(
        XDocument beforeDocument,
        XDocument afterDocument,
        XElement beforeTarget,
        XElement afterTarget)
    {
        return CompareNodes(beforeDocument, afterDocument);

        bool CompareNodes(XNode before, XNode after)
        {
        if (before.GetType() != after.GetType()) return false;
        if (before is XElement beforeElement && after is XElement afterElement &&
            ReferenceEquals(beforeElement, beforeTarget) &&
            ReferenceEquals(afterElement, afterTarget))
        {
            return true;
        }

        switch (before)
        {
            case XDocument beforeDoc:
            {
                var beforeChildren = SignificantChildren(beforeDoc.Nodes());
                var afterChildren = SignificantChildren(((XDocument)after).Nodes());
                if (beforeChildren.Count != afterChildren.Count) return false;
                for (int index = 0; index < beforeChildren.Count; index++)
                {
                    if (!CompareNodes(beforeChildren[index], afterChildren[index])) return false;
                }

                return true;
            }
            case XElement beforeNode:
            {
                var afterNode = (XElement)after;
                if (beforeNode.Name != afterNode.Name) return false;
                if (!AttributesEqual(
                        NonNamespaceAttributes(beforeNode, null),
                        NonNamespaceAttributes(afterNode, null)))
                {
                    return false;
                }

                var beforeChildren = SignificantChildren(beforeNode.Nodes());
                var afterChildren = SignificantChildren(afterNode.Nodes());
                if (beforeChildren.Count != afterChildren.Count) return false;
                for (int index = 0; index < beforeChildren.Count; index++)
                {
                    if (!CompareNodes(beforeChildren[index], afterChildren[index])) return false;
                }

                return true;
            }
            case XProcessingInstruction beforePi:
                var afterPi = (XProcessingInstruction)after;
                return string.Equals(beforePi.Target, afterPi.Target, StringComparison.Ordinal) &&
                    string.Equals(beforePi.Data, afterPi.Data, StringComparison.Ordinal);
            case XComment beforeComment:
                return string.Equals(beforeComment.Value, ((XComment)after).Value, StringComparison.Ordinal);
            case XText beforeText:
                return string.Equals(beforeText.Value, ((XText)after).Value, StringComparison.Ordinal);
            default:
                return false;
        }
        }
    }

    private static bool AreSubtreesSemanticallyEqual(XNode before, XNode after)
    {
        if (before.GetType() != after.GetType()) return false;
        switch (before)
        {
            case XDocument beforeDocument:
            {
                var beforeChildren = SignificantChildren(beforeDocument.Nodes());
                var afterChildren = SignificantChildren(((XDocument)after).Nodes());
                if (beforeChildren.Count != afterChildren.Count) return false;
                for (int index = 0; index < beforeChildren.Count; index++)
                {
                    if (!AreSubtreesSemanticallyEqual(beforeChildren[index], afterChildren[index])) return false;
                }

                return true;
            }
            case XElement beforeElement:
            {
                var afterElement = (XElement)after;
                if (beforeElement.Name != afterElement.Name) return false;
                if (!AttributesEqual(
                        NonNamespaceAttributes(beforeElement, null),
                        NonNamespaceAttributes(afterElement, null)))
                {
                    return false;
                }

                var beforeChildren = SignificantChildren(beforeElement.Nodes());
                var afterChildren = SignificantChildren(afterElement.Nodes());
                if (beforeChildren.Count != afterChildren.Count) return false;
                for (int index = 0; index < beforeChildren.Count; index++)
                {
                    if (!AreSubtreesSemanticallyEqual(beforeChildren[index], afterChildren[index])) return false;
                }

                return true;
            }
            case XProcessingInstruction beforePi:
                var afterPi = (XProcessingInstruction)after;
                return string.Equals(beforePi.Target, afterPi.Target, StringComparison.Ordinal) &&
                    string.Equals(beforePi.Data, afterPi.Data, StringComparison.Ordinal);
            case XComment beforeComment:
                return string.Equals(beforeComment.Value, ((XComment)after).Value, StringComparison.Ordinal);
            case XText beforeText:
                return string.Equals(beforeText.Value, ((XText)after).Value, StringComparison.Ordinal);
            default:
                return false;
        }
    }

    private static bool AreTargetContentsPreservedWithBaseline(
        XElement beforeTarget,
        XElement afterTarget,
        HashSet<XName> allowedAttributes,
        HashSet<XName> allowedChildren)
    {
        var beforeAttributes = NonNamespaceAttributes(beforeTarget, null);
        var afterAttributes = NonNamespaceAttributes(afterTarget, null);
        foreach (var pair in beforeAttributes)
        {
            if (allowedAttributes.Contains(pair.Key)) continue;
            if (!afterAttributes.TryGetValue(pair.Key, out var value) ||
                !string.Equals(pair.Value, value, StringComparison.Ordinal))
            {
                return false;
            }
        }

        foreach (var pair in afterAttributes)
        {
            if (allowedAttributes.Contains(pair.Key)) continue;
            if (!beforeAttributes.TryGetValue(pair.Key, out var value) ||
                !string.Equals(pair.Value, value, StringComparison.Ordinal))
            {
                return false;
            }
        }

        var beforeChildren = SignificantChildren(beforeTarget.Nodes())
            .Where(node => !(node is XElement element && allowedChildren.Contains(element.Name)))
            .ToList();
        var afterChildren = SignificantChildren(afterTarget.Nodes())
            .Where(node => !(node is XElement element && allowedChildren.Contains(element.Name)))
            .ToList();
        if (beforeChildren.Count != afterChildren.Count) return false;
        for (int index = 0; index < beforeChildren.Count; index++)
        {
            if (!AreSubtreesSemanticallyEqual(beforeChildren[index], afterChildren[index])) return false;
        }

        return true;
    }

    private static bool AttributesEqual(Dictionary<XName, string> left, Dictionary<XName, string> right)
    {
        if (left.Count != right.Count) return false;
        foreach (var pair in left)
        {
            if (!right.TryGetValue(pair.Key, out var value) ||
                !string.Equals(pair.Value, value, StringComparison.Ordinal))
            {
                return false;
            }
        }

        return true;
    }

    private static List<string> CollectTableDigests(XDocument document)
    {
        var items = new List<string>();
        foreach (var element in document.Descendants())
        {
            foreach (var attribute in element.Attributes())
            {
                if (!attribute.IsNamespaceDeclaration &&
                    attribute.Name.LocalName.StartsWith("Table_", StringComparison.Ordinal))
                {
                    items.Add($"A|{attribute.Name.NamespaceName}|{attribute.Name.LocalName}|{Sha256Hex(attribute.Value)}");
                }
            }

            if (element.Name.LocalName.StartsWith("Table_", StringComparison.Ordinal) && !element.HasElements)
            {
                items.Add($"E|{element.Name.NamespaceName}|{element.Name.LocalName}|{Sha256Hex(element.Value)}");
            }
        }

        items.Sort(StringComparer.Ordinal);
        return items;
    }

    private static string Sha256Hex(string value) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value)));

    private static int CountXmlWhitespace(byte[] packet, int start)
    {
        var count = 0;
        for (int index = start; index < packet.Length; index++)
        {
            byte value = packet[index];
            if (value is (byte)' ' or (byte)'\t' or (byte)'\r' or (byte)'\n') count++;
            else break;
        }

        return count;
    }

    private static bool IsValidNcName(string localName)
    {
        try
        {
            XmlConvert.VerifyNCName(localName);
            return true;
        }
        catch (XmlException)
        {
            return false;
        }
    }

    private static bool IsDocumentException(Exception exception) =>
        exception is XmlException or InvalidDataException or XmpException or ArgumentException or InvalidOperationException;

    internal static string FormatInvariant(int value) => value.ToString(CultureInfo.InvariantCulture);
}
