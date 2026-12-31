using System.Runtime.InteropServices;
using Microsoft.Extensions.Logging;
using PhotoViewer.Core.Diagnostics;
using PhotoViewer.Core.Platform;

namespace PhotoViewer.Core.RawDevelop;

/// <summary>
/// RAW 兜底能力静态门面（B1）：向 B2 <c>ThumbnailService</c> 与 B4 展示解码器提供
/// <see cref="IRawSparsePreviewProvider"/> 与 <see cref="IRawFallbackDecoder"/> 窄端口，并负责原生库自动寻址。
/// </summary>
public static class RawFallbackServices
{
    private static readonly object Gate = new();
    private static readonly ILogger Log = AppLog.For(typeof(RawFallbackServices));

    private static IRawSparsePreviewProvider? _sparsePreview;
    private static IRawFallbackDecoder? _fallbackDecoder;

    /// <summary>当前稀疏预览端口；未初始化时为 null。</summary>
    public static IRawSparsePreviewProvider? SparsePreview
    {
        get { lock (Gate) return _sparsePreview; }
    }

    /// <summary>当前单帧兜底解码端口；未初始化时为 null。</summary>
    public static IRawFallbackDecoder? FallbackDecoder
    {
        get { lock (Gate) return _fallbackDecoder; }
    }

    /// <summary>显式注入或覆盖两个 B1 端口（测试替身与自动发现共用）。</summary>
    /// <param name="sparsePreview">稀疏预览端口；null 表示不可用。</param>
    /// <param name="fallbackDecoder">单帧兜底端口；null 表示不可用。</param>
    public static void Initialize(IRawSparsePreviewProvider? sparsePreview, IRawFallbackDecoder? fallbackDecoder)
    {
        lock (Gate)
        {
            _sparsePreview = sparsePreview;
            _fallbackDecoder = fallbackDecoder;
        }
    }

    /// <summary>
    /// 按「显式路径 → 环境变量 <c>PV_RAWDEVELOP_LIB</c> → 应用目录 / <c>runtimes/&lt;rid&gt;/native/</c> / macOS
    /// <c>.app/Contents/Frameworks/</c>」探测并注册 <c>pvrawdevelop</c> 原生库。
    /// 缺库或加载失败时只记一条诊断日志并优雅降级为不可用端口，绝不抛异常。
    /// </summary>
    /// <param name="explicitLibraryPath">可选显式原生库路径；提供时只尝试该路径。</param>
    /// <returns>成功加载并启用原生端口时为 true。</returns>
    public static bool TryInitializeNative(string? explicitLibraryPath = null)
    {
        try
        {
            string? libraryPath = ProbeLibraryPath(explicitLibraryPath, out var searched);
            if (libraryPath is null)
            {
                Log.LogWarning(
                    "未找到 RAW 开发原生库 {LibraryName}（已探测 {Count} 个候选路径：{Searched}），稀疏预览与单帧 RAW 兜底保持不可用。" +
                    "请先使用 Rust 1.98+ 构建：cargo build --release --manifest-path PhotoViewer.RawDevelop.Native/pvrawdevelop/Cargo.toml（或通过环境变量 PV_RAWDEVELOP_LIB 指定路径）。",
                    PvNative.LibraryName,
                    searched.Count,
                    string.Join("; ", searched));
                Initialize(new RawDevelopNativeSparsePreviewProvider(), new RawDevelopNativeFallbackDecoder());
                return false;
            }

            NativeLibraryResolver.RegisterPath(PvNative.LibraryName, libraryPath);
            Initialize(new RawDevelopNativeSparsePreviewProvider(libraryPath), new RawDevelopNativeFallbackDecoder(libraryPath));
            Log.LogInformation("RAW 开发原生库已加载：{Path}", libraryPath);
            return true;
        }
        catch (Exception exception)
        {
            Log.LogWarning(
                exception,
                "RAW 开发原生库初始化失败（{LibraryName}），稀疏预览与单帧 RAW 兜底已优雅降级为不可用。",
                PvNative.LibraryName);
            Initialize(new RawDevelopNativeSparsePreviewProvider(), new RawDevelopNativeFallbackDecoder());
            return false;
        }
    }

    private static string? ProbeLibraryPath(string? explicitLibraryPath, out List<string> searched)
    {
        searched = new List<string>();
        string fileName = LibraryFileName();

        if (!string.IsNullOrWhiteSpace(explicitLibraryPath))
        {
            AddCandidate(explicitLibraryPath, searched);
            return FirstExisting(searched);
        }

        AddCandidate(Environment.GetEnvironmentVariable("PV_RAWDEVELOP_LIB"), searched);

        string baseDirectory = AppContext.BaseDirectory;
        AddCandidate(Path.Combine(baseDirectory, fileName), searched);

        string runtimeIdentifier = RuntimeInformation.RuntimeIdentifier;
        if (!string.IsNullOrWhiteSpace(runtimeIdentifier))
            AddCandidate(Path.Combine(baseDirectory, "runtimes", runtimeIdentifier, "native", fileName), searched);

        if (RuntimeInformation.IsOSPlatform(OSPlatform.OSX))
        {
            foreach (string candidate in EnumerateMacFrameworkCandidates(baseDirectory, fileName))
                AddCandidate(candidate, searched);
        }

        return FirstExisting(searched);
    }

    private static void AddCandidate(string? path, List<string> candidates)
    {
        if (string.IsNullOrWhiteSpace(path)) return;
        try
        {
            string fullPath = Path.GetFullPath(path);
            if (!candidates.Contains(fullPath, StringComparer.Ordinal)) candidates.Add(fullPath);
        }
        catch
        {
            // 非法路径候选直接忽略，继续探测其它位置。
        }
    }

    private static string? FirstExisting(List<string> candidates)
    {
        foreach (string candidate in candidates)
        {
            try
            {
                if (File.Exists(candidate)) return candidate;
            }
            catch
            {
                // 单个候选不可访问不影响其它候选。
            }
        }

        return null;
    }

    private static string LibraryFileName()
    {
        if (RuntimeInformation.IsOSPlatform(OSPlatform.Windows)) return "pvrawdevelop.dll";
        if (RuntimeInformation.IsOSPlatform(OSPlatform.OSX)) return "libpvrawdevelop.dylib";
        return "libpvrawdevelop.so";
    }

    private static IEnumerable<string> EnumerateMacFrameworkCandidates(string baseDirectory, string fileName)
    {
        DirectoryInfo? directory;
        try
        {
            directory = new DirectoryInfo(baseDirectory);
        }
        catch
        {
            yield break;
        }

        for (int depth = 0; directory is not null && depth < 12; directory = directory.Parent, depth++)
        {
            if (directory.Name.EndsWith(".app", StringComparison.OrdinalIgnoreCase))
                yield return Path.Combine(directory.FullName, "Contents", "Frameworks", fileName);
            else if (string.Equals(directory.Name, "Contents", StringComparison.Ordinal))
                yield return Path.Combine(directory.FullName, "Frameworks", fileName);
            else if (string.Equals(directory.Name, "MacOS", StringComparison.Ordinal) &&
                     string.Equals(directory.Parent?.Name, "Contents", StringComparison.Ordinal))
                yield return Path.Combine(directory.Parent!.FullName, "Frameworks", fileName);
        }
    }
}
