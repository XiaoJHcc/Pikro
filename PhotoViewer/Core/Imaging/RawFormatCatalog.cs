using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.IO;

namespace PhotoViewer.Core.Imaging;

/// <summary>
/// 共享核心 RAW 与可写常规图片格式的单一扩展名真源（B0）。
/// 解码门面、设置目录、容器读写工厂、星级同步、分享菜单与平台选择器统一消费本目录。
/// </summary>
public static class RawFormatCatalog
{
    /// <summary>设置页与全链路登记的 16 个 RAW 扩展名（含前导点，小写，固定顺序）。</summary>
    public static ImmutableArray<string> Extensions { get; } =
    [
        ".cr2", ".cr3", ".nef", ".nrw", ".arw", ".sr2", ".dng", ".raf",
        ".orf", ".ori", ".rw2", ".rwl", ".pef", ".3fr", ".iiq", ".srw",
    ];

    /// <summary>TIFF 容器家族 RAW 扩展名（不含 ISOBMFF 的 .cr3 与专有容器 .raf）。</summary>
    public static ImmutableArray<string> TiffFamilyRawExtensions { get; } =
    [
        ".cr2", ".nef", ".nrw", ".arw", ".sr2", ".dng",
        ".orf", ".ori", ".rw2", ".rwl", ".pef", ".3fr", ".iiq", ".srw",
    ];

    /// <summary>本地专有 RAW 扩展名（全部已登记 RAW 中排除开放标准 .dng，供调色侧车写边界消费）。</summary>
    public static ImmutableArray<string> ProprietaryRawExtensions { get; } =
    [
        ".cr2", ".cr3", ".nef", ".nrw", ".arw", ".sr2", ".raf",
        ".orf", ".ori", ".rw2", ".rwl", ".pef", ".3fr", ".iiq", ".srw",
    ];

    /// <summary>常规（非 RAW）支持内嵌 XMP 写回的扩展名集合。</summary>
    public static ImmutableArray<string> StandardEmbeddedWritableExtensions { get; } =
    [
        ".jpg", ".jpeg", ".jpe", ".jfif",
        ".heic", ".heif", ".hif", ".avif",
        ".webp",
        ".tif", ".tiff",
    ];

    private static readonly HashSet<string> ExtensionSet =
        new(Extensions, StringComparer.OrdinalIgnoreCase);

    private static readonly HashSet<string> TiffFamilyRawSet =
        new(TiffFamilyRawExtensions, StringComparer.OrdinalIgnoreCase);

    private static readonly HashSet<string> ProprietaryRawSet =
        new(ProprietaryRawExtensions, StringComparer.OrdinalIgnoreCase);

    private static readonly HashSet<string> StandardEmbeddedWritableSet =
        new(StandardEmbeddedWritableExtensions, StringComparer.OrdinalIgnoreCase);

    /// <summary>规范化扩展名为带前导点的小写形式；空串或无内容返回空串。</summary>
    public static string NormalizeExtension(string? extensionOrName)
    {
        if (string.IsNullOrWhiteSpace(extensionOrName)) return string.Empty;
        string trimmed = extensionOrName.Trim();
        string ext = trimmed.Contains('.') || trimmed.Contains('/') || trimmed.Contains('\\')
            ? Path.GetExtension(trimmed)
            : "." + trimmed;
        return string.IsNullOrEmpty(ext) ? string.Empty : ext.ToLowerInvariant();
    }

    /// <summary>判断文件名、路径或扩展名是否属于已登记的 RAW 格式。</summary>
    public static bool IsRawFileName(string? filePathOrName)
    {
        if (string.IsNullOrWhiteSpace(filePathOrName)) return false;
        string ext = Path.GetExtension(filePathOrName);
        return !string.IsNullOrEmpty(ext) && ExtensionSet.Contains(ext);
    }

    /// <summary>判断扩展名（可带或不带前导点）是否属于已登记的 RAW 格式。</summary>
    public static bool IsRawExtension(string? extension)
    {
        string normalized = NormalizeExtension(extension);
        return normalized.Length > 0 && ExtensionSet.Contains(normalized);
    }

    /// <summary>判断扩展名或文件名是否属于 TIFF 容器家族 RAW。</summary>
    public static bool IsTiffFamilyRawExtension(string? extensionOrName)
    {
        string normalized = NormalizeExtension(extensionOrName);
        return normalized.Length > 0 && TiffFamilyRawSet.Contains(normalized);
    }

    /// <summary>判断文件名或路径是否属于专有 RAW（排除 DNG）。</summary>
    public static bool IsProprietaryRawFileName(string? filePathOrName)
    {
        if (string.IsNullOrWhiteSpace(filePathOrName)) return false;
        string ext = Path.GetExtension(filePathOrName);
        return !string.IsNullOrEmpty(ext) && ProprietaryRawSet.Contains(ext);
    }

    /// <summary>判断文件名或路径是否属于支持内嵌 XMP 写回的常规（非 RAW）图片格式。</summary>
    public static bool IsStandardEmbeddedWritableFileName(string? filePathOrName)
    {
        if (string.IsNullOrWhiteSpace(filePathOrName)) return false;
        string ext = Path.GetExtension(filePathOrName);
        return !string.IsNullOrEmpty(ext) && StandardEmbeddedWritableSet.Contains(ext);
    }

    /// <summary>查询已登记 RAW 扩展名的标准/厂商 MIME 类型；非 RAW 返回 null。</summary>
    public static string? TryGetMimeType(string? extensionOrName) =>
        NormalizeExtension(extensionOrName) switch
        {
            ".dng" => "image/x-adobe-dng",
            ".arw" => "image/x-sony-arw",
            ".sr2" => "image/x-sony-sr2",
            ".cr2" => "image/x-canon-cr2",
            ".cr3" => "image/x-canon-cr3",
            ".nef" => "image/x-nikon-nef",
            ".nrw" => "image/x-nikon-nrw",
            ".raf" => "image/x-fuji-raf",
            ".orf" or ".ori" => "image/x-olympus-orf",
            ".rw2" or ".rwl" => "image/x-panasonic-rw2",
            ".pef" => "image/x-pentax-pef",
            ".3fr" => "image/x-hasselblad-3fr",
            ".iiq" => "image/x-phaseone-iiq",
            ".srw" => "image/x-samsung-srw",
            _ => null,
        };
}
