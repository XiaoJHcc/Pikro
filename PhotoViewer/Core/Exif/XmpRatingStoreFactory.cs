using PhotoViewer.Core.Imaging;
using PhotoViewer.Core.Storage;

namespace PhotoViewer.Core.Exif;

/// <summary>
/// 按文件扩展名拆分「容器只读」与「内嵌安全可写」两类能力（EXIF-02）。
/// RAW 内嵌写入仅覆盖完成独占性证明的 TIFF 家族（ARW/SR2/CR2/NEF/NRW/DNG/ORF/ORI/RW2/RWL/PEF/3FR/IIQ/SRW）
/// 与 Canon CR3（ISOBMFF）；Fujifilm <c>.raf</c> 与 <c>.png</c> 仅允许只读读取，绝不注册可写适配器。
/// </summary>
/// <remarks>
/// <para>不支持写入的格式明确抛出 <see cref="StorageError.Unsupported"/>，绝不返回 null 或静默假成功。</para>
/// <para><c>.xmp</c> 文件本身是一个已存在的评分来源；<see cref="CreateSidecar"/> 供同名 sidecar 使用，
/// 两者都不创建文件。</para>
/// </remarks>
public static class XmpRatingStoreFactory
{
    /// <summary>照片自身的内嵌 XMP 来源；<c>.xmp</c> 文件返回该文件自身。</summary>
    public static IXmpRatingStore Create(IFileRef file)
    {
        ArgumentNullException.ThrowIfNull(file);

        var extension = Path.GetExtension(file.Name);
        if (HasExtension(extension, ".xmp"))
            return new ContainerRatingStore(file, new XmpFileContainerAdapter(), XmpRatingSource.Sidecar);
        if (HasExtension(extension, ".png"))
            throw Unsupported(file.Name, extension, "PNG 格式暂不支持直接写入内嵌 XMP");
        if (RafReadOnlyXmpReader.IsRafFile(file.Name))
            throw Unsupported(file.Name, extension, "Fujifilm RAF 暂不支持直接写入内嵌 XMP");

        var adapter = TryCreateEmbeddedAdapter(file.Name)
            ?? throw Unsupported(file.Name, extension);
        return new ContainerRatingStore(file, adapter);
    }

    /// <summary>一个已存在的 <c>&lt;stem&gt;.xmp</c> 作为独立来源。</summary>
    public static IXmpRatingStore CreateSidecar(IFileRef sidecar)
    {
        ArgumentNullException.ThrowIfNull(sidecar);
        if (!HasExtension(Path.GetExtension(sidecar.Name), ".xmp"))
            throw new ArgumentException($"{sidecar.Name} 不是 .xmp 文件", nameof(sidecar));
        return new ContainerRatingStore(sidecar, new XmpFileContainerAdapter(), XmpRatingSource.Sidecar);
    }

    public static bool IsSupported(string fileName)
    {
        if (string.IsNullOrWhiteSpace(fileName)) return false;
        var extension = Path.GetExtension(fileName);
        return HasExtension(extension, ".xmp") || CanWriteEmbedded(fileName);
    }

    /// <summary>该扩展名是否支持通过容器只读解析内嵌 XMP（包含只读的 <c>.raf</c> 与 <c>.png</c>）。</summary>
    public static bool CanReadEmbedded(string fileName)
    {
        if (string.IsNullOrWhiteSpace(fileName)) return false;
        if (CanWriteEmbedded(fileName)) return true;
        return RafReadOnlyXmpReader.IsRafFile(fileName) ||
               HasExtension(Path.GetExtension(fileName), ".png");
    }

    /// <summary>该扩展名是否有受支持的内嵌 XMP 可写容器适配器（<c>.raf</c> 与 <c>.png</c> 恒返回 false）。</summary>
    public static bool CanWriteEmbedded(string fileName) =>
        TryCreateEmbeddedAdapter(fileName) != null;

    /// <summary>与 <see cref="CanWriteEmbedded"/> 同义，供既有调用方判断是否存在可写内嵌容器适配器。</summary>
    public static bool HasEmbeddedAdapter(string fileName) =>
        CanWriteEmbedded(fileName);

    /// <summary>按文件名选择可写内嵌 XMP 容器适配器；不支持写入的格式（含 <c>.raf</c> / <c>.png</c>）返回 null。</summary>
    internal static IXmpContainerAdapter? TryCreateEmbeddedAdapter(string fileName)
    {
        var extension = Path.GetExtension(fileName);
        if (HasExtension(extension, ".jpg", ".jpeg", ".jpe", ".jfif"))
            return new JpegXmpContainerAdapter();
        if (HasExtension(extension, ".heic", ".heif", ".hif", ".avif", ".cr3"))
            return new HeifXmpContainerAdapter();
        if (HasExtension(extension, ".webp"))
            return new WebpXmpContainerAdapter();
        if (HasExtension(extension, ".tif", ".tiff") || RawFormatCatalog.IsTiffFamilyRawExtension(extension))
            return new TiffXmpContainerAdapter();
        return null;
    }

    private static bool HasExtension(string extension, params string[] candidates) =>
        candidates.Any(candidate => string.Equals(extension, candidate, StringComparison.OrdinalIgnoreCase));

    private static StorageException Unsupported(string name, string extension, string? reason = null) =>
        new(
            StorageError.Unsupported,
            reason ??
            (string.IsNullOrEmpty(extension)
                ? $"{name}：没有扩展名，无法判断文件格式，暂不支持写入 XMP"
                : $"{name}：格式 {extension} 暂不支持写入 XMP"));
}
