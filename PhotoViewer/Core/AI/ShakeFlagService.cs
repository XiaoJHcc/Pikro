using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using PhotoViewer.Core.Database;
using PhotoViewer.Core.Diagnostics;
using PhotoViewer.Core.Library;
using PhotoViewer.Core.Memory;
using PhotoViewer.Core.Platform;

namespace PhotoViewer.Core.AI;

/// <summary>
/// 抖动/失焦徽标判定服务（AI-06 / FILM-05）：
/// 按 <see cref="BlurAnalyzerRegistry.ActiveBackend"/> 只读对应特征表——
/// 保守默认 <see cref="BlurAnalysisBackend.LegacyCv"/> 读 <c>photos.cv_grid</c> 并现算
/// <see cref="CvHeatmap.FitRigidMotion"/> + <see cref="ShakeClassifier"/>；
/// <see cref="BlurAnalysisBackend.PhotoBlur"/> 通道读 <c>photo_blur</c>（匹配当前活跃引擎）并现算
/// <see cref="BlurVerdictEvaluator.Evaluate"/>——回填 <see cref="ImageFile.IsShake"/> 与 <see cref="ImageFile.ShakeLabel"/>。
/// 全程零图像解码、零模型推理；空库或无匹配记录时直接短路。
/// </summary>
public static class ShakeFlagService
{
    private static readonly ILogger Log = AppLog.For(typeof(ShakeFlagService));

    private readonly record struct CachedFlag(
        string EngineId,
        ShakeVerdict? LegacyVerdict,
        BlurVerdict? BlurVerdict);

    /// <summary>指纹 → 派生判定（附 EngineId 隔离通道切换）。指纹相同的 RAW/HEIF/JPG 共享同一判定。</summary>
    private static readonly ConcurrentDictionary<string, CachedFlag> _cache = new();

    /// <summary>判定缓存写入锁：代际检查与写入在同一把锁内完成，避免清库瞬间回填旧判定。</summary>
    private static readonly object _cacheLock = new();

    /// <summary>缓存代际，每次全量失效递增；评估方携带捕获值，锁内不一致即丢弃。</summary>
    private static long _cacheEpoch;

    /// <summary>
    /// 通知订阅者（FolderViewModel）对当前 AllFiles 重新评估。
    /// 库被清空后触发，让缩略图徽标在不重开文件夹的情况下立即消失。
    /// </summary>
    public static event Action? RecheckRequested;

    /// <summary>特征写入后按受影响指纹通知重判；与批量索引解耦，标准版同样可用。</summary>
    public static event Action<string>? FingerprintRecheckRequested;

    /// <summary>
    /// 批量评估文件列表：按指纹分组、查 <c>photo_blur</c>、回填 <see cref="ImageFile.IsShake"/> 与 <see cref="ImageFile.ShakeLabel"/>。
    /// 主要触发点：文件夹加载完成、批量索引结束、单图模糊回写完成。多次调用幂等。
    /// </summary>
    public static async Task EvaluateAsync(IReadOnlyList<ImageFile> files, CancellationToken ct = default)
    {
        if (files == null || files.Count == 0) return;

        // 同步前导段先做快照，避免后续枚举触碰可能被改写的活动集合
        files = files.ToArray();
        ct.ThrowIfCancellationRequested();

        bool useLegacyCv = BlurAnalyzerRegistry.UsesLegacyCv;
        string engineId = BlurAnalyzerRegistry.ActiveDescriptor.EngineId;

        // 空库/引擎不匹配短路：无任何活跃引擎记录时全部归为未判定，不做指纹分组、不开文件
        bool hasAnyData;
        try
        {
            hasAnyData = useLegacyCv
                ? await PhotoDatabase.HasAnyCvGridAsync().ConfigureAwait(false)
                : await PhotoDatabase.HasAnyBlurAsync(engineId).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            Log.LogWarning(ex, "[ShakeFlagService] feature table probe failed");
            hasAnyData = false;
        }
        if (!hasAnyData)
        {
            await ApplyFlagAsync(files, null).ConfigureAwait(false);
            return;
        }

        IReadOnlyList<FingerprintGroup> groups;
        try
        {
            groups = await FingerprintGrouping.GroupByFingerprintAsync(files, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            return;
        }
        catch (Exception ex)
        {
            Log.LogWarning(ex, "[ShakeFlagService] group failed");
            return;
        }

        foreach (var group in groups)
        {
            ct.ThrowIfCancellationRequested();

            if (string.IsNullOrEmpty(group.Fingerprint))
            {
                await ApplyFlagAsync(group.Files, null).ConfigureAwait(false);
                continue;
            }

            try
            {
                long cacheEpoch = CaptureCacheEpoch();
                CachedFlag? decision = null;
                if (TryGetCached(group.Fingerprint, engineId, out var cached))
                {
                    decision = cached;
                }
                else if (useLegacyCv)
                {
                    var cvRec = await PhotoDatabase.ReadCvGridAsync(group.Fingerprint).ConfigureAwait(false);
                    if (cvRec is { } rec
                        && string.Equals(rec.Spec, CvGridResult.CurrentVersion, StringComparison.Ordinal)
                        && rec.ImageWidth > 0 && rec.ImageHeight > 0)
                    {
                        var cvGrid = CvGridResult.Decode(rec.Blob, rec.Spec);
                        if (cvGrid != null)
                        {
                            float diag = MathF.Sqrt((float)rec.ImageWidth * rec.ImageWidth + (float)rec.ImageHeight * rec.ImageHeight);
                            var field = CvHeatmap.BuildShakeField(cvGrid, diag);
                            var rigid = CvHeatmap.FitRigidMotion(field);
                            var legacyVerdict = ShakeClassifier.Classify(rigid, diag);
                            decision = new CachedFlag(engineId, legacyVerdict, null);
                            TryPutCacheCore(group.Fingerprint, decision.Value, cacheEpoch);
                        }
                    }
                }
                else
                {
                    var record = await PhotoDatabase.ReadBlurAsync(group.Fingerprint, engineId).ConfigureAwait(false);
                    if (record is { } rec && string.Equals(rec.EngineId, engineId, StringComparison.Ordinal))
                    {
                        var blur = BlurAnalysisResult.Decode(rec.Blob);
                        if (blur != null)
                        {
                            var focus = ResolveFocusHint(group.Files);
                            var eval = BlurVerdictEvaluator.Evaluate(blur, focus);
                            decision = new CachedFlag(engineId, null, eval.Verdict);
                            TryPutCacheCore(group.Fingerprint, decision.Value, cacheEpoch);
                        }
                    }
                }

                await ApplyFlagAsync(group.Files, decision).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                Log.LogWarning(ex, "[ShakeFlagService] evaluate failed for {GroupRepresentativeName}", group.Representative.Name);
                await ApplyFlagAsync(group.Files, null).ConfigureAwait(false);
            }
        }
    }

    private static BlurFocusHint? ResolveFocusHint(IReadOnlyList<ImageFile> files)
    {
        for (int i = 0; i < files.Count; i++)
        {
            var hint = AnalysisDataReader.ExtractFocusHint(files[i].ExifData);
            if (hint.HasValue) return hint;
        }
        return null;
    }

    /// <summary>清空进程缓存，并广播重新评估请求。</summary>
    public static void InvalidateAll()
    {
        lock (_cacheLock)
        {
            Interlocked.Increment(ref _cacheEpoch);
            _cache.Clear();
        }
        RecheckRequested?.Invoke();
    }

    /// <summary>取得当前缓存代际；评估任务在查库前捕获，回填时校验。</summary>
    internal static long CaptureCacheEpoch()
    {
        lock (_cacheLock) return _cacheEpoch;
    }

    /// <summary>锁内校验代际后回填判定；清库后旧代际结果返回 false 且不写入。</summary>
    internal static bool TryPutCache(string fingerprint, BlurVerdict verdict, long capturedEpoch)
    {
        return TryPutCacheCore(
            fingerprint,
            new CachedFlag(BlurAnalyzerRegistry.ActiveDescriptor.EngineId, null, verdict),
            capturedEpoch);
    }

    /// <summary>锁内校验代际后回填保守通道判定；清库后旧代际结果返回 false 且不写入。</summary>
    internal static bool TryPutLegacyCache(string fingerprint, ShakeVerdict verdict, long capturedEpoch)
    {
        return TryPutCacheCore(
            fingerprint,
            new CachedFlag(BlurAnalyzerRegistry.ActiveDescriptor.EngineId, verdict, null),
            capturedEpoch);
    }

    private static bool TryPutCacheCore(string fingerprint, CachedFlag flag, long capturedEpoch)
    {
        lock (_cacheLock)
        {
            if (_cacheEpoch != capturedEpoch) return false;
            _cache[fingerprint] = flag;
            return true;
        }
    }

    /// <summary>契约自检：检查指定指纹是否仍在判定缓存中。</summary>
    internal static bool ContainsCacheForTest(string fingerprint)
        => _cache.ContainsKey(fingerprint);

    private static bool TryGetCached(string fingerprint, string engineId, out CachedFlag flag)
    {
        lock (_cacheLock)
        {
            if (_cache.TryGetValue(fingerprint, out flag)
                && string.Equals(flag.EngineId, engineId, StringComparison.Ordinal))
                return true;
            flag = default;
            return false;
        }
    }

    static ShakeFlagService()
    {
        PhotoDatabase.DatabaseReset += InvalidateAll;
        PhotoDatabase.FeatureWritten += OnFeatureWritten;
        MemoryGovernor.Register(new CacheMemoryClient());
    }

    private static void OnFeatureWritten(PhotoFeatureWriteNotice notice)
    {
        if (string.IsNullOrEmpty(notice.Fingerprint)) return;
        lock (_cacheLock)
        {
            _cache.TryRemove(notice.Fingerprint, out _);
            Interlocked.Increment(ref _cacheEpoch);
        }
        try
        {
            FingerprintRecheckRequested?.Invoke(notice.Fingerprint);
        }
        catch (Exception ex)
        {
            Log.LogWarning(ex, "[ShakeFlagService] fingerprint recheck handler failed");
        }
    }

    private sealed class CacheMemoryClient : IMemoryClient
    {
        public string Name => "ShakeFlagService";
        public long FootprintBytes => _cache.Count * 512L;
        public void Trim(PressureLevel level)
        {
            if (level < PressureLevel.Warning) return;
            lock (_cacheLock)
            {
                _cache.Clear();
                Interlocked.Increment(ref _cacheEpoch);
            }
        }
    }

    private static async Task ApplyFlagAsync(IReadOnlyList<ImageFile> files, CachedFlag? flag)
    {
        bool? isShake = null;
        string? shakeLabel = null;
        if (flag is { } f)
        {
            if (f.BlurVerdict is { } blurVerdict)
            {
                bool flagged = BlurVerdictEvaluator.ShouldFlagBadge(blurVerdict);
                isShake = flagged;
                shakeLabel = flagged ? BlurVerdictEvaluator.FormatVerdictLabel(blurVerdict) : null;
            }
            else if (f.LegacyVerdict is { } legacyVerdict)
            {
                bool flagged = ShakeClassifier.IsShake(legacyVerdict);
                isShake = flagged;
                shakeLabel = flagged ? ShakeClassifier.FormatLabel(legacyVerdict) : null;
            }
        }
        if (UiDispatcher.CurrentOrNull is { } dispatcher && !dispatcher.CheckAccess())
        {
            await dispatcher.InvokeAsync(() => ApplyVerdictCore(files, isShake, shakeLabel)).ConfigureAwait(false);
            return;
        }
        ApplyVerdictCore(files, isShake, shakeLabel);
    }

    private static void ApplyVerdictCore(IReadOnlyList<ImageFile> files, bool? isShake, string? shakeLabel)
    {
        foreach (var file in files)
        {
            file.ShakeLabel = shakeLabel;
            file.IsShake = isShake;
        }
    }
}
