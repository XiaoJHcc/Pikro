using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using PhotoViewer.Core.AI;
using PhotoViewer.Core.Design;
using PhotoViewer.Core.Diagnostics;
using PhotoViewer.Core.Exif;
using PhotoViewer.Core.Image;
using PhotoViewer.Core.Imaging;
using PhotoViewer.Core.Library;
using PhotoViewer.Core.Platform;

namespace PhotoViewer.ViewModels.Analysis;

/// <summary>
/// 平台中立的 DINO 诊断页状态机（工具窗口的「DINO 诊断」页，TOOLS-05 / TOOLS-06）。
/// 优先读库快路径（并行取 <c>photo_patches</c> 与 <c>photo_blur</c>），缺失时显式现算；诊断页不回写库。
/// </summary>
public sealed class DinoDiagnosticPresenter : IDisposable
{
    private static readonly ILogger Log = AppLog.For<DinoDiagnosticPresenter>();

    /// <summary>默认 patch 网格边长（仅兼容旧常量；实际网格随特征动态确定）。</summary>
    public const int PatchGridPixels = PatchHeatmap.Grid;

    private readonly List<AnalysisTile> _tiles;
    private readonly AnalysisTile _thumbnailTile;
    private readonly AnalysisTile _pcaTile;
    private readonly AnalysisTile _cosineTile;
    private readonly AnalysisTile _sharpnessTile;
    private readonly AnalysisTile _shakeTile;

    private CancellationTokenSource? _cts;
    private float[]? _patchTokens;
    private int _patchGridWidth;
    private int _patchGridHeight;
    private int _patchFeatureDim;
    private DecodedImage? _thumbnail;
    private DecodedImage? _sharpness;
    private DecodedImage? _blur;
    private DecodedImage? _pca;
    private DecodedImage? _cosine;
    private (BlurEvaluation Eval, ExifData? Exif, string EngineId)? _lastBlurInfo;
    private (RigidMotionResult Rigid, float Diagonal)? _lastRigidInfo;
    private bool _hasLoadedFile;
    private bool _disposed;

    /// <summary>瓦片列表：原图缩略图 / PCA-RGB / Cosine 相似度 / 锐度 / 抖动拖影。</summary>
    public IReadOnlyList<AnalysisTile> Tiles => _tiles;

    public AnalysisTile ThumbnailTile => _thumbnailTile;
    public AnalysisTile PcaTile => _pcaTile;
    public AnalysisTile CosineTile => _cosineTile;
    public AnalysisTile SharpnessTile => _sharpnessTile;
    public AnalysisTile ShakeTile => _shakeTile;

    public string Status { get; private set; } = Strings.Tools.DiagStatusNotLoaded;
    public bool IsBusy { get; private set; }
    public double AspectRatio { get; private set; } = 1.0;
    public double? CrosshairU { get; private set; }
    public double? CrosshairV { get; private set; }
    public int PatchGridWidth => _patchGridWidth;
    public int PatchGridHeight => _patchGridHeight;

    public int RefGridX { get; private set; } = VisionModelRegistry.ActiveSpec.HasPatches
        ? VisionModelRegistry.ActiveSpec.PatchGridWidth / 2
        : 0;

    public int RefGridY { get; private set; } = VisionModelRegistry.ActiveSpec.HasPatches
        ? VisionModelRegistry.ActiveSpec.PatchGridHeight / 2
        : 0;

    /// <summary>结构化模糊分析多行文本（8 行标签：数值，TOOLS-05）。</summary>
    public string BlurAnalysisText { get; private set; } = Strings.Tools.DiagStatusNotLoaded;

    public event Action? Changed;
    public event Action? CrosshairChanged;

    public DinoDiagnosticPresenter()
    {
        _thumbnailTile = new AnalysisTile(AnalysisTileKind.Diagnostic, Strings.Tools.DiagTileThumbnail) { Caption = Strings.Tools.DiagTileThumbnail, Placeholder = null };
        _pcaTile = new AnalysisTile(AnalysisTileKind.Diagnostic, Strings.Tools.DiagTilePca) { Caption = Strings.Tools.DiagTilePca, Placeholder = null };
        _cosineTile = new AnalysisTile(AnalysisTileKind.Diagnostic, Strings.Tools.DiagTileCosine(RefGridX, RefGridY)) { Caption = Strings.Tools.DiagTileCosine(RefGridX, RefGridY), Placeholder = null };
        _sharpnessTile = new AnalysisTile(AnalysisTileKind.Diagnostic, Strings.Tools.DiagTileSharpness) { Caption = Strings.Tools.DiagTileSharpness, Placeholder = null };
        _shakeTile = new AnalysisTile(AnalysisTileKind.Diagnostic, Strings.Tools.DiagTileShake) { Caption = Strings.Tools.DiagTileShake, Placeholder = null };
        _tiles = [_thumbnailTile, _pcaTile, _cosineTile, _sharpnessTile, _shakeTile];
    }

    public void SetSource(ImageFile? file)
    {
        var previous = _cts;
        previous?.Cancel();
        previous?.Dispose();
        var cts = new CancellationTokenSource();
        _cts = cts;
        _ = LoadAsync(file, cts.Token);
    }

    public void Cancel()
    {
        var cts = _cts;
        _cts = null;
        cts?.Cancel();
        cts?.Dispose();

        if (UiDispatcher.CheckAccess())
            ClearAll(Strings.Tools.DiagStatusNotLoaded);
        else
            UiDispatcher.Post(() => ClearAll(Strings.Tools.DiagStatusNotLoaded));
    }

    public void OnTileClicked(double u, double v)
    {
        u = Math.Clamp(u, 0, 1);
        v = Math.Clamp(v, 0, 1);
        CrosshairU = u;
        CrosshairV = v;
        CrosshairChanged?.Invoke();

        if (_patchTokens == null || _patchGridWidth <= 0 || _patchGridHeight <= 0 || _patchFeatureDim <= 0) return;
        int gx = Math.Clamp((int)(u * _patchGridWidth), 0, _patchGridWidth - 1);
        int gy = Math.Clamp((int)(v * _patchGridHeight), 0, _patchGridHeight - 1);
        if (gx == RefGridX && gy == RefGridY && _cosineTile.Source != null) return;

        RefGridX = gx;
        RefGridY = gy;

        var cos = PatchHeatmap.ComputeRefCosine(_patchTokens, _patchGridWidth, _patchGridHeight, _patchFeatureDim, gx, gy);
        var old = _cosine;
        _cosine = HeatmapBitmapBuilder.BuildViridis(cos, _patchGridWidth, _patchGridHeight);
        _cosineTile.Source = _cosine;
        _cosineTile.Caption = Strings.Tools.DiagTileCosine(gx, gy);
        old?.Dispose();
        Changed?.Invoke();
    }

    public void ClearCrosshair()
    {
        if (CrosshairU == null && CrosshairV == null) return;
        CrosshairU = null;
        CrosshairV = null;
        CrosshairChanged?.Invoke();
    }

    private async Task LoadAsync(ImageFile? file, CancellationToken ct)
    {
        if (file == null)
        {
            Post(() => ClearAll(Strings.Tools.DiagStatusNotLoaded), ct);
            return;
        }

        UiDispatcher.Post(() =>
        {
            if (ct.IsCancellationRequested) return;
            IsBusy = true;
            Status = Strings.Tools.DiagStatusComputing(file.Name);
            Changed?.Invoke();
        });

        DecodedImage? dinoBitmap = null;
        DecodedImage? sharpness = null;
        DecodedImage? blurBmp = null;
        DecodedImage? pca = null;
        DecodedImage? cosine = null;
        bool handedOff = false;
        try
        {
            var spec = VisionModelRegistry.ActiveSpec;
            bool useLegacyCv = BlurAnalyzerRegistry.UsesLegacyCv;
            var cached = await AnalysisDataReader.TryReadAsync(file, ct).ConfigureAwait(false);
            dinoBitmap = await ThumbnailService.GetThumbnailAsync(file.File, spec.DecodeShortSide).ConfigureAwait(false);
            if (dinoBitmap == null)
            {
                Post(() => ClearAll(Strings.Tools.DiagStatusUndecodable), ct);
                return;
            }

            ct.ThrowIfCancellationRequested();

            int bw = dinoBitmap.Width;
            int bh = dinoBitmap.Height;
            double ratio = bh > 0 ? (double)bw / bh : 1.0;

            var exif = file.ExifData;
            (BlurEvaluation Eval, ExifData? Exif, string EngineId)? blurInfo = null;
            (RigidMotionResult Rigid, float Diagonal)? rigidInfo = null;
            string blurText;
            if (useLegacyCv)
            {
                CvGridResult cvGrid;
                int imgW;
                int imgH;
                if (cached.CvGrid != null && cached.ImageWidth > 0 && cached.ImageHeight > 0)
                {
                    cvGrid = cached.CvGrid;
                    imgW = cached.ImageWidth;
                    imgH = cached.ImageHeight;
                }
                else
                {
                    using var lease = await BitmapLoader.AcquireAnalysisImageAsync(file.File, ct).ConfigureAwait(false);
                    imgW = lease.Image.Width;
                    imgH = lease.Image.Height;
                    cvGrid = await CvGridExtractor.ExtractAsync(lease.Image, ct).ConfigureAwait(false);
                }

                float diagonal = MathF.Sqrt((float)imgW * imgW + (float)imgH * imgH);
                sharpness = HeatmapBitmapBuilder.BuildViridis(
                    CvHeatmap.BuildSharpness(cvGrid), CvGridResult.GridSize, CvGridResult.GridSize);
                var shakeField = CvHeatmap.BuildShakeField(cvGrid, diagonal);
                blurBmp = CvHeatmap.BuildShakeHeatmap(shakeField);
                var rigid = CvHeatmap.FitRigidMotion(shakeField);
                rigidInfo = (rigid, diagonal);
                blurText = DiagnosticTextFormatter.FormatRigidMotion(rigid, diagonal);
            }
            else
            {
                var analyzer = BlurAnalyzerRegistry.ActiveAnalyzer;
                BlurAnalysisResult blur;
                string engineId;
                if (cached.Blur != null)
                {
                    blur = cached.Blur;
                    engineId = cached.BlurEngineId ?? analyzer.Descriptor.EngineId;
                }
                else
                {
                    BlurPatchBatch batch;
                    using (var lease = await BitmapLoader.AcquireAnalysisImageAsync(file.File, ct).ConfigureAwait(false))
                    {
                        batch = BlurPatchSampler.Sample(lease.Image, analyzer.SamplerOptions);
                    }
                    blur = await analyzer.AnalyzeAsync(batch, ct).ConfigureAwait(false);
                    engineId = analyzer.Descriptor.EngineId;
                }

                var focusHint = AnalysisDataReader.ExtractFocusHint(exif);
                var blurEval = BlurVerdictEvaluator.Evaluate(blur, focusHint);
                sharpness = BlurHeatmap.BuildSharpnessMap(blur);
                blurBmp = BlurHeatmap.BuildBlurMap(blur);
                blurInfo = (blurEval, exif, engineId);
                blurText = DiagnosticTextFormatter.FormatBlurAnalysis(blurEval, exif, engineId);
            }

            float[]? patches = cached.Patches;
            int patchW = cached.PatchGridWidth;
            int patchH = cached.PatchGridHeight;
            int patchDim = cached.PatchFeatureDim;
            if (patches == null && spec.HasPatches)
            {
                var extracted = await DinoFeatureExtractor.ExtractWithMetadataAsync(dinoBitmap, includePatches: true, ct: ct).ConfigureAwait(false);
                if (extracted.HasPatches)
                {
                    patches = extracted.Patches;
                    patchW = extracted.PatchGridWidth;
                    patchH = extracted.PatchGridHeight;
                    patchDim = extracted.FeatureDim;
                }
            }

            ct.ThrowIfCancellationRequested();

            int rx = patchW > 0 ? patchW / 2 : (spec.HasPatches ? spec.PatchGridWidth / 2 : 0);
            int ry = patchH > 0 ? patchH / 2 : (spec.HasPatches ? spec.PatchGridHeight / 2 : 0);
            if (patches != null && patchW > 0 && patchH > 0 && patchDim > 0)
            {
                pca = HeatmapBitmapBuilder.BuildRgb(PatchHeatmap.ComputePcaRgb(patches, patchW, patchH, patchDim), patchW, patchH);
                cosine = HeatmapBitmapBuilder.BuildViridis(PatchHeatmap.ComputeRefCosine(patches, patchW, patchH, patchDim, rx, ry), patchW, patchH);
            }

            var thumbnail = dinoBitmap;
            handedOff = true;

            Post(() =>
            {
                if (ct.IsCancellationRequested)
                {
                    thumbnail.Dispose();
                    sharpness?.Dispose();
                    blurBmp?.Dispose();
                    pca?.Dispose();
                    cosine?.Dispose();
                    return;
                }
                _patchTokens = patches;
                _patchGridWidth = patches != null ? patchW : 0;
                _patchGridHeight = patches != null ? patchH : 0;
                _patchFeatureDim = patches != null ? patchDim : 0;
                SwapThumbnail(thumbnail);
                AspectRatio = ratio > 0 ? ratio : 1.0;
                CrosshairU = null;
                CrosshairV = null;
                RefGridX = rx;
                RefGridY = ry;
                SwapSharpness(sharpness);
                SwapBlur(blurBmp);
                SwapPca(pca);
                SwapCosine(cosine);
                _cosineTile.Caption = Strings.Tools.DiagTileCosine(rx, ry);
                _cosineTile.ShortLabel = _cosineTile.Caption;
                _lastBlurInfo = blurInfo;
                _lastRigidInfo = rigidInfo;
                _hasLoadedFile = true;
                BlurAnalysisText = blurText;
                Status = file.Name;
                IsBusy = false;
                Changed?.Invoke();
                CrosshairChanged?.Invoke();
            }, CancellationToken.None);
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            Log.LogError(ex, "[DinoDiagnosticPresenter] 诊断计算失败");
            Post(() => ClearAll(Strings.Tools.DiagStatusFailed(StatusMessages.ReasonFor(ex))), ct);
        }
        finally
        {
            if (!handedOff)
            {
                dinoBitmap?.Dispose();
                sharpness?.Dispose();
                blurBmp?.Dispose();
                pca?.Dispose();
                cosine?.Dispose();
            }
        }
    }

    private void SwapThumbnail(DecodedImage next)
    {
        var old = _thumbnail;
        _thumbnail = next;
        _thumbnailTile.Source = next;
        if (old != null) UiDispatcher.Post(old.Dispose);
    }

    private void SwapSharpness(DecodedImage? next)
    {
        var old = _sharpness;
        _sharpness = next;
        _sharpnessTile.Source = next;
        _sharpnessTile.Placeholder = next == null ? Strings.Analysis.StateNotExtracted : null;
        if (old != null) UiDispatcher.Post(old.Dispose);
    }

    private void SwapBlur(DecodedImage? next)
    {
        var old = _blur;
        _blur = next;
        _shakeTile.Source = next;
        _shakeTile.Placeholder = next == null ? Strings.Analysis.StateNotExtracted : null;
        if (old != null) UiDispatcher.Post(old.Dispose);
    }

    private void SwapPca(DecodedImage? next)
    {
        var old = _pca;
        _pca = next;
        _pcaTile.Source = next;
        _pcaTile.Placeholder = next == null ? Strings.Analysis.StateNotExtracted : null;
        if (old != null) UiDispatcher.Post(old.Dispose);
    }

    private void SwapCosine(DecodedImage? next)
    {
        var old = _cosine;
        _cosine = next;
        _cosineTile.Source = next;
        _cosineTile.Placeholder = next == null ? Strings.Analysis.StateNotExtracted : null;
        if (old != null) UiDispatcher.Post(old.Dispose);
    }

    public void RefreshLocalization()
    {
        if (_disposed) return;
        _thumbnailTile.ShortLabel = _thumbnailTile.Caption = Strings.Tools.DiagTileThumbnail;
        _pcaTile.ShortLabel = _pcaTile.Caption = Strings.Tools.DiagTilePca;
        _cosineTile.ShortLabel = _cosineTile.Caption = Strings.Tools.DiagTileCosine(RefGridX, RefGridY);
        _sharpnessTile.ShortLabel = _sharpnessTile.Caption = Strings.Tools.DiagTileSharpness;
        _shakeTile.ShortLabel = _shakeTile.Caption = Strings.Tools.DiagTileShake;
        if (_sharpnessTile.Source == null) _sharpnessTile.Placeholder = Strings.Analysis.StateNotExtracted;
        if (_shakeTile.Source == null) _shakeTile.Placeholder = Strings.Analysis.StateNotExtracted;
        if (_pcaTile.Source == null) _pcaTile.Placeholder = Strings.Analysis.StateNotExtracted;
        if (_cosineTile.Source == null) _cosineTile.Placeholder = Strings.Analysis.StateNotExtracted;
        BlurAnalysisText = _lastBlurInfo is { } info
            ? DiagnosticTextFormatter.FormatBlurAnalysis(info.Eval, info.Exif, info.EngineId)
            : _lastRigidInfo is { } rigidInfo
                ? DiagnosticTextFormatter.FormatRigidMotion(rigidInfo.Rigid, rigidInfo.Diagonal)
                : Strings.Tools.DiagStatusNotLoaded;
        if (!_hasLoadedFile && !IsBusy) Status = Strings.Tools.DiagStatusNotLoaded;
        Changed?.Invoke();
    }

    private void ClearAll(string status)
    {
        SwapThumbnailClear();
        SwapSharpness(null);
        SwapBlur(null);
        SwapPca(null);
        SwapCosine(null);
        _lastBlurInfo = null;
        _lastRigidInfo = null;
        _hasLoadedFile = false;
        BlurAnalysisText = Strings.Tools.DiagStatusNotLoaded;
        _patchTokens = null;
        _patchGridWidth = 0;
        _patchGridHeight = 0;
        _patchFeatureDim = 0;
        CrosshairU = null;
        CrosshairV = null;
        Status = status;
        IsBusy = false;
        Changed?.Invoke();
        CrosshairChanged?.Invoke();
    }

    private void SwapThumbnailClear()
    {
        var old = _thumbnail;
        _thumbnail = null;
        _thumbnailTile.Source = null;
        old?.Dispose();
    }

    private static void Post(Action action, CancellationToken ct) => UiDispatcher.Post(() =>
    {
        if (ct.IsCancellationRequested) return;
        action();
    });

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _cts?.Cancel();
        _cts?.Dispose();
        _cts = null;
        SwapThumbnailClear();
        _sharpness?.Dispose();
        _sharpness = null;
        _blur?.Dispose();
        _blur = null;
        _pca?.Dispose();
        _pca = null;
        _cosine?.Dispose();
        _cosine = null;
    }
}
