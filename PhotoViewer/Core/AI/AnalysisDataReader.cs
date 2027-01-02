using System;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using PhotoViewer.Core.Database;
using PhotoViewer.Core.Diagnostics;
using PhotoViewer.Core.Exif;
using PhotoViewer.Core.Identity;
using PhotoViewer.Core.Library;

namespace PhotoViewer.Core.AI;

/// <summary>
/// 分析栏只读门面：从 <see cref="ImageFile"/> 出发计算指纹，按当前活跃模糊后端通道读库
/// （保守默认 <see cref="BlurAnalysisBackend.LegacyCv"/> 读 <c>photos.cv_grid</c>；
/// <see cref="BlurAnalysisBackend.PhotoBlur"/> 读 <c>photo_blur</c>），AI 版并行读 <c>photo_patches</c>。
/// 仅做读库，不触发任何解码、推理或模糊计算——缺失即为缺失，由调用方呈现「未提取」占位。
/// </summary>
public static class AnalysisDataReader
{
    private static readonly ILogger Log = AppLog.For(typeof(AnalysisDataReader));

    /// <summary>
    /// 已成功读到的部分缓存。任一字段可能为 null，代表对应数据不在库或引擎/模型不匹配。
    /// </summary>
    public sealed class Result
    {
        /// <summary>视觉空间 patch token（长度 = PatchGridWidth × PatchGridHeight × PatchFeatureDim），null 表示未入库或模型无 patch。</summary>
        public float[]? Patches { get; init; }

        /// <summary>patch 网格宽度（列数）；无 patch 时为 0。</summary>
        public int PatchGridWidth { get; init; }

        /// <summary>patch 网格高度（行数）；无 patch 时为 0。</summary>
        public int PatchGridHeight { get; init; }

        /// <summary>每个 patch token 的特征维度；无 patch 时为 0。</summary>
        public int PatchFeatureDim { get; init; }

        /// <summary>保守通道 32×32 CV 网格原始结果（LegacyCv 模式），null 表示未入库或版本不匹配。</summary>
        public CvGridResult? CvGrid { get; init; }

        /// <summary>版本化 BLR1 模糊/抖动原始分析结果（PhotoBlur 模式），null 表示未入库或引擎不匹配。</summary>
        public BlurAnalysisResult? Blur { get; init; }

        /// <summary>产出 <see cref="Blur"/> 或 <see cref="CvGrid"/> 的引擎/规格标识。</summary>
        public string? BlurEngineId { get; init; }

        /// <summary>提取时源图显示朝向宽度（像素）；用于热力图 letterbox 长宽比与保守通道刚体拟合对角线。</summary>
        public int ImageWidth { get; init; }

        /// <summary>提取时源图显示朝向高度（像素）；用于热力图 letterbox 长宽比与保守通道刚体拟合对角线。</summary>
        public int ImageHeight { get; init; }

        /// <summary>可选 Sony 对焦点归一化提示（现算派生判定时加权主体区域，不入库）。</summary>
        public BlurFocusHint? FocusHint { get; init; }

        /// <summary>所有数据都缺失。</summary>
        public bool IsEmpty => Patches == null && Blur == null && CvGrid == null;
    }

    /// <summary>从已加载的 <see cref="ExifData"/> 提取归一化 Sony 对焦点提示（无效或缺失返回 null）。</summary>
    public static BlurFocusHint? ExtractFocusHint(ExifData? exif)
    {
        if (exif?.SonyFocusPosition is not { } pos || pos.ImageWidth <= 0 || pos.ImageHeight <= 0)
            return null;
        return new BlurFocusHint(
            Math.Clamp(pos.FocusX / (double)pos.ImageWidth, 0.0, 1.0),
            Math.Clamp(pos.FocusY / (double)pos.ImageHeight, 0.0, 1.0));
    }

    /// <summary>
    /// 计算指纹：依赖 EXIF + 修改时间；无法取到稳定时间戳时返回 null。
    /// 与 <see cref="DinoFeatureCache"/> 内部使用的指纹算法一致（同次曝光的 RAW/HEIF/JPG 共享指纹）。
    /// </summary>
    public static async Task<string?> ComputeFingerprintAsync(ImageFile file, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var exif = await file.LoadExifDataAsync().ConfigureAwait(false);
        if (!file.ModifiedDate.HasValue)
            await file.LoadBasicPropertiesAsync().ConfigureAwait(false);

        var input = ExifFingerprintFactory.BuildInput(file.Name, exif, file.ModifiedDate?.UtcDateTime);
        return input is null ? null : PhotoFingerprint.Compute(input);
    }

    /// <summary>
    /// 给定指纹，按当前活跃视觉模型与模糊后端通道并行读库并反序列化。
    /// </summary>
    public static async Task<Result> ReadByFingerprintAsync(
        string fingerprint,
        CancellationToken ct,
        BlurFocusHint? focusHint = null)
    {
        try
        {
            ct.ThrowIfCancellationRequested();
            bool useLegacyCv = BlurAnalyzerRegistry.UsesLegacyCv;
            string engineId = BlurAnalyzerRegistry.ActiveDescriptor.EngineId;
            float[]? patches = null;
            int patchW = 0;
            int patchH = 0;
            int patchDim = 0;
            CvGridResult? cvGrid = null;
            BlurAnalysisResult? blur = null;
            int imgW = 0;
            int imgH = 0;
            string? resolvedEngine = null;

            Task<CvGridRecord?>? cvTask = useLegacyCv ? PhotoDatabase.ReadCvGridAsync(fingerprint) : null;
            Task<BlurAnalysisRecord?>? blurTask = useLegacyCv ? null : PhotoDatabase.ReadBlurAsync(fingerprint, engineId);
#if PHOTOVIEWER_DINO
            var spec = VisionModelRegistry.ActiveSpec;
            Task<byte[]?>? patchTask = spec.HasPatches ? PhotoDatabase.ReadPatchesAsync(fingerprint, spec.ModelId) : null;
            if (patchTask != null)
            {
                if (cvTask != null) await Task.WhenAll(patchTask, cvTask).ConfigureAwait(false);
                else await Task.WhenAll(patchTask, blurTask!).ConfigureAwait(false);

                if (patchTask.Result is byte[] pBlob)
                {
                    patches = spec.DecodePatches(pBlob);
                    if (patches != null)
                    {
                        patchW = spec.PatchGridWidth;
                        patchH = spec.PatchGridHeight;
                        patchDim = spec.FeatureDim;
                    }
                }
            }
            else
            {
                if (cvTask != null) await cvTask.ConfigureAwait(false);
                else await blurTask!.ConfigureAwait(false);
            }
#else
            if (cvTask != null) await cvTask.ConfigureAwait(false);
            else await blurTask!.ConfigureAwait(false);
#endif
            if (cvTask != null)
            {
                if (cvTask.Result is { Blob: var cvBlob, Spec: var cvSpec, ImageWidth: var w, ImageHeight: var h }
                    && string.Equals(cvSpec, CvGridResult.CurrentVersion, StringComparison.Ordinal))
                {
                    cvGrid = CvGridResult.Decode(cvBlob, cvSpec);
                    if (cvGrid != null)
                    {
                        imgW = w;
                        imgH = h;
                        resolvedEngine = cvSpec;
                    }
                }
            }
            else if (blurTask!.Result is { Blob: var blurBlob, EngineId: var recEngine, ImageWidth: var w, ImageHeight: var h }
                && string.Equals(recEngine, engineId, StringComparison.Ordinal))
            {
                blur = BlurAnalysisResult.Decode(blurBlob);
                if (blur != null)
                {
                    imgW = w;
                    imgH = h;
                    resolvedEngine = recEngine;
                }
            }

            return new Result
            {
                Patches = patches,
                PatchGridWidth = patchW,
                PatchGridHeight = patchH,
                PatchFeatureDim = patchDim,
                CvGrid = cvGrid,
                Blur = blur,
                BlurEngineId = resolvedEngine,
                ImageWidth = imgW,
                ImageHeight = imgH,
                FocusHint = focusHint,
            };
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            Log.LogWarning(ex, "[AnalysisDataReader] read failed for {Fingerprint}", fingerprint);
            return new Result();
        }
    }

    /// <summary>两步合一：计算指纹 → 读库。指纹失败时返回空 <see cref="Result"/>。</summary>
    public static async Task<Result> TryReadAsync(ImageFile file, CancellationToken ct)
    {
        var fp = await ComputeFingerprintAsync(file, ct).ConfigureAwait(false);
        if (fp == null) return new Result();
        return await ReadByFingerprintAsync(fp, ct, ExtractFocusHint(file.ExifData)).ConfigureAwait(false);
    }
}
