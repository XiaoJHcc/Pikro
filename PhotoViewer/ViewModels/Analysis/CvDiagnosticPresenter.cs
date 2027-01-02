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

/// <summary>标准版 CV 诊断页（TOOLS-05 / EDITION-04）：只读既有 <c>photo_blur</c> 或对当前照片显式现算，不写数据库。</summary>
public sealed class CvDiagnosticPresenter : IDisposable
{
    private static readonly ILogger Log = AppLog.For<CvDiagnosticPresenter>();

    private const int ThumbnailShortSide = 560;

    private readonly List<AnalysisTile> _tiles;
    private readonly AnalysisTile _thumbnailTile;
    private readonly AnalysisTile _sharpnessTile;
    private readonly AnalysisTile _shakeTile;
    private CancellationTokenSource? _cts;
    private DecodedImage? _thumbnail;
    private DecodedImage? _sharpness;
    private DecodedImage? _blur;
    private (BlurEvaluation Eval, ExifData? Exif, string EngineId)? _lastBlurInfo;
    private (RigidMotionResult Rigid, float Diagonal)? _lastRigidInfo;
    private bool _hasLoadedFile;
    private bool _disposed;

    public CvDiagnosticPresenter()
    {
        _thumbnailTile = new AnalysisTile(AnalysisTileKind.Diagnostic, Strings.Tools.DiagTileThumbnail) { Caption = Strings.Tools.DiagTileThumbnail, Placeholder = null };
        _sharpnessTile = new AnalysisTile(AnalysisTileKind.Diagnostic, Strings.Tools.DiagTileSharpness) { Caption = Strings.Tools.DiagTileSharpness, Placeholder = null };
        _shakeTile = new AnalysisTile(AnalysisTileKind.Diagnostic, Strings.Tools.DiagTileShake) { Caption = Strings.Tools.DiagTileShake, Placeholder = null };
        _tiles = [_thumbnailTile, _sharpnessTile, _shakeTile];
    }

    public IReadOnlyList<AnalysisTile> Tiles => _tiles;
    public AnalysisTile ThumbnailTile => _thumbnailTile;
    public AnalysisTile SharpnessTile => _sharpnessTile;
    public AnalysisTile ShakeTile => _shakeTile;
    public string Status { get; private set; } = Strings.Tools.DiagStatusNotLoaded;
    public bool IsBusy { get; private set; }
    public double AspectRatio { get; private set; } = 1.0;
    public double? CrosshairU { get; private set; }
    public double? CrosshairV { get; private set; }
    public string BlurAnalysisText { get; private set; } = Strings.Tools.DiagStatusNotLoaded;
    public event Action? Changed;
    public event Action? CrosshairChanged;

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
        if (UiDispatcher.CheckAccess()) ClearAll(Strings.Tools.DiagStatusNotLoaded);
        else UiDispatcher.Post(() => ClearAll(Strings.Tools.DiagStatusNotLoaded));
    }

    public void OnTileClicked(double u, double v)
    {
        CrosshairU = Math.Clamp(u, 0, 1);
        CrosshairV = Math.Clamp(v, 0, 1);
        CrosshairChanged?.Invoke();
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

        DecodedImage? thumbnail = null;
        DecodedImage? sharpness = null;
        DecodedImage? blurBmp = null;
        bool handedOff = false;
        try
        {
            bool useLegacyCv = BlurAnalyzerRegistry.UsesLegacyCv;
            var cached = await AnalysisDataReader.TryReadAsync(file, ct).ConfigureAwait(false);
            thumbnail = await ThumbnailService.GetThumbnailAsync(file.File, ThumbnailShortSide).ConfigureAwait(false);
            if (thumbnail == null)
            {
                Post(() => ClearAll(Strings.Tools.DiagStatusUndecodable), ct);
                return;
            }

            ct.ThrowIfCancellationRequested();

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
            double ratio = thumbnail.Height > 0 ? (double)thumbnail.Width / thumbnail.Height : 1.0;

            var ownedThumbnail = thumbnail;
            handedOff = true;
            Post(() =>
            {
                if (ct.IsCancellationRequested)
                {
                    ownedThumbnail.Dispose();
                    sharpness?.Dispose();
                    blurBmp?.Dispose();
                    return;
                }
                SwapThumbnail(ownedThumbnail);
                AspectRatio = ratio > 0 ? ratio : 1.0;
                CrosshairU = null;
                CrosshairV = null;
                SwapSharpness(sharpness);
                SwapBlur(blurBmp);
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
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            Log.LogError(ex, "[CvDiagnosticPresenter] 诊断计算失败");
            Post(() => ClearAll(Strings.Tools.DiagStatusFailed(StatusMessages.ReasonFor(ex))), ct);
        }
        finally
        {
            if (!handedOff)
            {
                thumbnail?.Dispose();
                sharpness?.Dispose();
                blurBmp?.Dispose();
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

    public void RefreshLocalization()
    {
        if (_disposed) return;
        _thumbnailTile.ShortLabel = _thumbnailTile.Caption = Strings.Tools.DiagTileThumbnail;
        _sharpnessTile.ShortLabel = _sharpnessTile.Caption = Strings.Tools.DiagTileSharpness;
        _shakeTile.ShortLabel = _shakeTile.Caption = Strings.Tools.DiagTileShake;
        if (_sharpnessTile.Source == null) _sharpnessTile.Placeholder = Strings.Analysis.StateNotExtracted;
        if (_shakeTile.Source == null) _shakeTile.Placeholder = Strings.Analysis.StateNotExtracted;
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
        var oldThumbnail = _thumbnail;
        _thumbnail = null;
        _thumbnailTile.Source = null;
        oldThumbnail?.Dispose();
        SwapSharpness(null);
        SwapBlur(null);
        _lastBlurInfo = null;
        _lastRigidInfo = null;
        _hasLoadedFile = false;
        BlurAnalysisText = Strings.Tools.DiagStatusNotLoaded;
        CrosshairU = null;
        CrosshairV = null;
        Status = status;
        IsBusy = false;
        Changed?.Invoke();
        CrosshairChanged?.Invoke();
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
        ClearAll(Strings.Tools.DiagStatusNotLoaded);
    }
}
