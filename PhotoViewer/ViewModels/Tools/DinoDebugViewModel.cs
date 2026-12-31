using PhotoViewer.Core.Library;
using PhotoViewer.ViewModels.Analysis;
using ReactiveUI;

namespace PhotoViewer.ViewModels.Tools;

/// <summary>
/// DINO 诊断工具页 VM。计算与数据来源在平台中立的 <see cref="DinoDiagnosticPresenter"/>；
/// 本类只作为工具导航的页面标识，并把原生壳需要的操作转发给 presenter。
/// </summary>
public sealed class DinoDebugViewModel : ReactiveObject
{
    private readonly DinoDiagnosticPresenter _presenter;

    public bool IsBusy => _presenter.IsBusy;
    public string Status => _presenter.Status;
    public double AspectRatio => _presenter.AspectRatio;
    public string BlurAnalysisText => _presenter.BlurAnalysisText;
    public int PatchGridWidth => _presenter.PatchGridWidth;
    public int PatchGridHeight => _presenter.PatchGridHeight;
    public int RefGridX => _presenter.RefGridX;
    public int RefGridY => _presenter.RefGridY;

    public DinoDebugViewModel(DinoDiagnosticPresenter presenter)
    {
        _presenter = presenter;
        _presenter.Changed += () =>
        {
            this.RaisePropertyChanged(nameof(IsBusy));
            this.RaisePropertyChanged(nameof(Status));
            this.RaisePropertyChanged(nameof(AspectRatio));
            this.RaisePropertyChanged(nameof(BlurAnalysisText));
            this.RaisePropertyChanged(nameof(PatchGridWidth));
            this.RaisePropertyChanged(nameof(PatchGridHeight));
            this.RaisePropertyChanged(nameof(RefGridX));
            this.RaisePropertyChanged(nameof(RefGridY));
        };
    }

    public void SetSource(ImageFile? file) => _presenter.SetSource(file);
    public void OnTileClicked(double u, double v) => _presenter.OnTileClicked(u, v);
    public void ClearCrosshair() => _presenter.ClearCrosshair();
}
