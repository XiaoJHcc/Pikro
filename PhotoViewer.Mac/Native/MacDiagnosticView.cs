using AppKit;
using CoreGraphics;
using Foundation;
using PhotoViewer.Core.Design;
using PhotoViewer.Core.Imaging;
using PhotoViewer.ViewModels.Analysis;

namespace PhotoViewer.Mac.Native;

/// <summary>原生诊断页：AI 版为五瓦片 DINO 诊断，标准版为三瓦片 CV 诊断。</summary>
internal sealed class MacDiagnosticView : NSView
{
    /// <summary>页面左右外边距。</summary>
    private const double PageMarginX = 16;

    /// <summary>页面上外边距。</summary>
    private const double PageMarginTop = 16;

    /// <summary>页面下外边距。</summary>
    private const double PageMarginBottom = 24;

    /// <summary>标题下外边距。</summary>
    private const double TitleBottomMargin = 12;

    /// <summary>状态文本下外边距。</summary>
    private const double StatusBottomMargin = 16;

    /// <summary>栏目标题下外边距。</summary>
    private const double SectionHeaderBottomMargin = 6;

    /// <summary>瓦片网格行间距。</summary>
    private const double GridGap = 20;

    /// <summary>单个瓦片四周外边距。</summary>
    private const double TileMargin = 4;

    /// <summary>瓦片列数。</summary>
    private const int TileColumns = 3;

    /// <summary>模糊分析面板的行间距。</summary>
    private const double PanelSpacing = 6;

    /// <summary>模糊分析多行文本的上外边距。</summary>
    private const double BlurTextTopMargin = 4;

    /// <summary>模糊分析多行文本的行高。</summary>
    private const double BlurLineHeight = 20;

    /// <summary>测量换行高度的宽度上限。</summary>
    private const double MeasureLimit = 10000;

    private static readonly NSColor TitleColor = NSColor.Label;
    private static readonly NSColor StatusColor = NSColor.SecondaryLabel;
    private static readonly NSColor SectionColor = NSColor.SecondaryLabel;
    private static readonly NSColor PanelTitleColor = NSColor.Label;
    private static readonly NSColor BlurTextColor = NSColor.Label;

    /// <summary>标题字体（半粗）。</summary>
    private static readonly NSFont TitleFont = NSFont.SystemFontOfSize(16, NSFontWeight.Semibold) ?? throw new InvalidOperationException("系统字体不可用");

    /// <summary>状态文本字体。</summary>
    private static readonly NSFont StatusFont = NSFont.SystemFontOfSize(12) ?? throw new InvalidOperationException("系统字体不可用");

    /// <summary>栏目标题字体（中粗）。</summary>
    private static readonly NSFont SectionFont = NSFont.SystemFontOfSize(13, NSFontWeight.Medium) ?? throw new InvalidOperationException("系统字体不可用");

    /// <summary>面板标题字体（中粗）。</summary>
    private static readonly NSFont PanelTitleFont = NSFont.SystemFontOfSize(13, NSFontWeight.Medium) ?? throw new InvalidOperationException("系统字体不可用");

    /// <summary>模糊分析文本等宽字体。</summary>
    private static readonly NSFont BlurTextFont = NSFont.UserFixedPitchFontOfSize(12) ?? throw new InvalidOperationException("系统字体不可用");

#if PHOTOVIEWER_DINO
    private readonly DinoDiagnosticPresenter _presenter;
#else
    private readonly CvDiagnosticPresenter _presenter;
#endif
    private readonly NSScrollView _scroll;
    private readonly DocumentView _document;
    private readonly NSTextField _title = SingleLineLabel(MacProductInfo.DiagnosticName, TitleFont, TitleColor);
    private readonly NSTextField _status = SingleLineLabel("", StatusFont, StatusColor);
#if PHOTOVIEWER_DINO
    private readonly NSTextField _patchHeader = SingleLineLabel(Strings.Tools.DiagDinoGridHeader, SectionFont, SectionColor);
    private readonly MacDiagnosticTile _pcaTile = Tile();
    private readonly MacDiagnosticTile _cosineTile = Tile();
#endif
    private readonly NSTextField _cvHeader = SingleLineLabel(Strings.Tools.DiagCvGridHeader, SectionFont, SectionColor);
    private readonly NSTextField _blurTitle = SingleLineLabel(Strings.Tools.DiagShakeHeader, PanelTitleFont, PanelTitleColor);
    private readonly NSTextField _blurText = WrappedLabel("", BlurTextFont, BlurTextColor);
    private readonly MacDiagnosticTile _thumbnailTile = Tile();
    private readonly MacDiagnosticTile _sharpnessTile = Tile();
    private readonly MacDiagnosticTile _shakeTile = Tile();
    private readonly Dictionary<AnalysisTile, TileImages> _images = [];
    private readonly List<NSImage> _stale = [];
    private string? _blurSource;
    private bool _disposed;

    internal NSTextField BlurText => _blurText;

#if PHOTOVIEWER_DINO
    public MacDiagnosticView(DinoDiagnosticPresenter presenter)
#else
    public MacDiagnosticView(CvDiagnosticPresenter presenter)
#endif
    {
        _presenter = presenter;
        _document = new DocumentView(presenter.ClearCrosshair);
        _scroll = new NSScrollView
        {
            DocumentView = _document,
            HasVerticalScroller = true,
            HasHorizontalScroller = false,
            AutohidesScrollers = true,
            DrawsBackground = false,
            BorderType = NSBorderType.NoBorder,
            ScrollerStyle = NSScrollerStyle.Overlay,
            AutomaticallyAdjustsContentInsets = false,
        };
        AddSubview(_scroll);
        var views = new List<NSView> { _title, _status };
#if PHOTOVIEWER_DINO
        views.Add(_patchHeader);
#endif
        views.Add(_cvHeader);
        views.Add(_blurTitle);
        views.Add(_blurText);
        views.Add(_thumbnailTile);
#if PHOTOVIEWER_DINO
        views.Add(_pcaTile);
        views.Add(_cosineTile);
#endif
        views.Add(_sharpnessTile);
        views.Add(_shakeTile);
        foreach (var view in views) _document.AddSubview(view);
        var tiles = new List<MacDiagnosticTile> { _thumbnailTile };
#if PHOTOVIEWER_DINO
        tiles.Add(_pcaTile);
        tiles.Add(_cosineTile);
#endif
        tiles.Add(_sharpnessTile);
        tiles.Add(_shakeTile);
        foreach (var tile in tiles)
        {
            tile.TileClicked = presenter.OnTileClicked;
            tile.BlankClicked = presenter.ClearCrosshair;
        }
        presenter.Changed += Sync;
        presenter.CrosshairChanged += Sync;
        Sync();
    }

    /// <summary>语言切换后刷新页面标题、分段标题与共享诊断 presenter 文本。</summary>
    public void RefreshLocalization()
    {
        if (_disposed) return;
        _title.StringValue = MacProductInfo.DiagnosticName;
#if PHOTOVIEWER_DINO
        _patchHeader.StringValue = Strings.Tools.DiagDinoGridHeader;
#endif
        _cvHeader.StringValue = Strings.Tools.DiagCvGridHeader;
        _blurTitle.StringValue = Strings.Tools.DiagShakeHeader;
        _presenter.RefreshLocalization();
        Sync();
    }

    /// <summary>把 presenter 的瓦片状态同步到原生控件并重排；位图按引用比较，未变化不重编码。</summary>
    public void Sync()
    {
        if (_disposed) return;
        _status.StringValue = _presenter.Status;
        SyncBlurText(_presenter.BlurAnalysisText);
        SyncTile(_thumbnailTile, _presenter.ThumbnailTile);
#if PHOTOVIEWER_DINO
        SyncTile(_pcaTile, _presenter.PcaTile);
        SyncTile(_cosineTile, _presenter.CosineTile);
#endif
        SyncTile(_sharpnessTile, _presenter.SharpnessTile);
        SyncTile(_shakeTile, _presenter.ShakeTile);
        foreach (var image in _stale) image.Dispose();
        _stale.Clear();
        Relayout();
    }

    /// <summary>尺寸变化时把滚动容器铺满并重排文档内容。</summary>
    public override void SetFrameSize(CGSize newSize)
    {
        base.SetFrameSize(newSize);
        _scroll.Frame = Bounds;
        Relayout();
    }

    /// <summary>同步单张瓦片的位图、说明、占位文字与全局十字准星。</summary>
    /// <param name="tile">原生瓦片。</param>
    /// <param name="source">presenter 侧的瓦片状态。</param>
    private void SyncTile(MacDiagnosticTile tile, AnalysisTile source)
    {
        var images = _images.TryGetValue(source, out var cached) ? cached : _images[source] = new TileImages();
        tile.AspectRatio = _presenter.AspectRatio;
        tile.Label = source.Caption;
        tile.PlaceholderText = source.Placeholder;
        tile.Source = ImageFor(images, source.Source);
        tile.SetCrosshair(_presenter.CrosshairU, _presenter.CrosshairV);
    }

    /// <summary>按 <see cref="DecodedImage"/> 引用取原生位图；源变化时重编码并登记旧图待释放。</summary>
    /// <param name="images">该瓦片的位图缓存。</param>
    /// <param name="key">当前源位图；null 表示清空。</param>
    /// <returns>调用方引用的原生位图。</returns>
    private NSImage? ImageFor(TileImages images, DecodedImage? key)
    {
        var previousKey = images.Source;
        var previousImage = images.SourceImage;
        if (ReferenceEquals(previousKey, key)) return previousImage;
        var image = key == null ? null : MacSymbols.CreateThumbnail(key);
        images.Source = key;
        images.SourceImage = image;
        if (previousImage != null) _stale.Add(previousImage);
        return image;
    }

    /// <summary>更新模糊分析多行文本；文本未变时保留带固定行高的属性串。</summary>
    /// <param name="text">presenter 给出的多行判定文本。</param>
    private void SyncBlurText(string text)
    {
        if (_blurSource == text) return;
        _blurSource = text;
        using var paragraph = new NSMutableParagraphStyle
        {
            LineBreakMode = NSLineBreakMode.ByWordWrapping,
            MinimumLineHeight = (nfloat)BlurLineHeight,
            MaximumLineHeight = (nfloat)BlurLineHeight,
        };
        using var attributes = new NSDictionary(
            NSStringAttributeKey.Font, BlurTextFont,
            NSStringAttributeKey.ForegroundColor, BlurTextColor,
            NSStringAttributeKey.ParagraphStyle, paragraph);
        _blurText.AttributedStringValue = new NSAttributedString(text ?? string.Empty, attributes);
    }

    /// <summary>按当前宽度重排标题、状态、两行瓦片网格与模糊分析面板，并刷新文档高度。</summary>
    private void Relayout()
    {
        double width = Math.Max(1, (double)_scroll.ContentView.Bounds.Width);
        double contentWidth = Math.Max(1, width - PageMarginX * 2);
        double cell = contentWidth / TileColumns;
        double tileWidth = Math.Max(1, cell - TileMargin * 2);

        double y = PageMarginTop;
        _title.Frame = new CGRect(PageMarginX, y, contentWidth, LineHeight(TitleFont));
        y += LineHeight(TitleFont) + TitleBottomMargin;
        _status.Frame = new CGRect(PageMarginX, y, contentWidth, LineHeight(StatusFont));
        y += LineHeight(StatusFont) + StatusBottomMargin;
#if PHOTOVIEWER_DINO
        _patchHeader.Frame = new CGRect(PageMarginX, y, contentWidth, LineHeight(SectionFont));
        y += LineHeight(SectionFont) + SectionHeaderBottomMargin;
        double rowTop = y;
        y = rowTop + PlaceTiles(rowTop, cell, tileWidth, _thumbnailTile, _pcaTile, _cosineTile) + GridGap;
        _cvHeader.Frame = new CGRect(PageMarginX, y, contentWidth, LineHeight(SectionFont));
        y += LineHeight(SectionFont) + SectionHeaderBottomMargin;
        rowTop = y;
        double tileRowHeight = PlaceTiles(rowTop, cell, tileWidth, _sharpnessTile, _shakeTile, null);
#else
        _cvHeader.Frame = new CGRect(PageMarginX, y, contentWidth, LineHeight(SectionFont));
        y += LineHeight(SectionFont) + SectionHeaderBottomMargin;
        double rowTop = y;
        double tileRowHeight = PlaceTiles(rowTop, cell, tileWidth, _thumbnailTile, _sharpnessTile, _shakeTile);
#endif
        y = rowTop + tileRowHeight + GridGap;
        y = PlaceBlurPanel(y, contentWidth);
        _document.Frame = new CGRect(0, 0, width, Math.Max(1, y + PageMarginBottom));
    }

    /// <summary>把瓦片按等宽三列摆放（第三列可为空），返回该行高度（含上下外边距）。</summary>
    /// <param name="top">行顶边纵坐标。</param>
    /// <param name="cell">单列宽度。</param>
    /// <param name="tileWidth">瓦片宽度。</param>
    /// <param name="first">第一列瓦片。</param>
    /// <param name="second">第二列瓦片。</param>
    /// <param name="third">第三列瓦片；null 表示该格留空。</param>
    /// <returns>行高度。</returns>
    private static double PlaceTiles(double top, double cell, double tileWidth, MacDiagnosticTile first, MacDiagnosticTile second, MacDiagnosticTile? third)
    {
        double height = 0;
        Place(first, 0);
        Place(second, 1);
        if (third != null) Place(third, 2);
        return height;

        void Place(MacDiagnosticTile tile, int column)
        {
            double tileHeight = tile.RequiredHeight(tileWidth);
            tile.Frame = new CGRect(PageMarginX + column * cell + TileMargin, top + TileMargin, tileWidth, tileHeight);
            height = Math.Max(height, tileHeight + TileMargin * 2);
        }
    }

    /// <summary>摆放网格下方的模糊分析整宽文本块（标题与多行判定文本），返回块底边纵坐标。</summary>
    /// <param name="top">块顶边纵坐标。</param>
    /// <param name="width">整宽块的可用宽度。</param>
    /// <returns>块底边纵坐标。</returns>
    private double PlaceBlurPanel(double top, double width)
    {
        double panelX = PageMarginX;
        double panelWidth = Math.Max(1, width);
        double y = top;
        _blurTitle.Frame = new CGRect(panelX, y, panelWidth, LineHeight(PanelTitleFont));
        y += LineHeight(PanelTitleFont) + PanelSpacing + BlurTextTopMargin;
        double textHeight = MeasureBlurText(panelWidth);
        _blurText.Frame = new CGRect(panelX, y, panelWidth, textHeight);
        return y + textHeight;
    }

    /// <summary>量出模糊分析文本在给定宽度下的高度（按固定行高，至少覆盖全部显式换行）。</summary>
    /// <param name="width">可用宽度。</param>
    /// <returns>文本高度（点）。</returns>
    private double MeasureBlurText(double width)
    {
        var cell = _blurText.Cell;
        double measured = cell == null ? 0 : (double)cell.CellSizeForBounds(new CGRect(0, 0, width, MeasureLimit)).Height;
        int lines = 1;
        foreach (char character in _blurSource ?? "") if (character == '\n') lines++;
        return Math.Max(measured, lines * BlurLineHeight);
    }

    /// <summary>字体的单行高度（上升部+下降部+行距）。</summary>
    /// <param name="font">目标字体。</param>
    /// <returns>行高（点）。</returns>
    private static double LineHeight(NSFont font)
        => Math.Ceiling((double)font.Ascender - (double)font.Descender + (double)font.Leading);

    /// <summary>创建单行只读标签（尾部截断）。</summary>
    /// <param name="text">初始文本。</param>
    /// <param name="font">字体。</param>
    /// <param name="color">文字颜色。</param>
    /// <returns>原生标签。</returns>
    private static NSTextField SingleLineLabel(string text, NSFont font, NSColor color)
        => new(CGRect.Empty)
        {
            StringValue = text,
            Editable = false,
            Selectable = true,
            Bordered = false,
            DrawsBackground = false,
            Font = font,
            TextColor = color,
            LineBreakMode = NSLineBreakMode.TruncatingTail,
        };

    /// <summary>创建模糊分析文本标签（按词换行、不限行数）。</summary>
    /// <param name="text">初始文本。</param>
    /// <param name="font">字体。</param>
    /// <param name="color">文字颜色。</param>
    /// <returns>原生标签。</returns>
    private static NSTextField WrappedLabel(string text, NSFont font, NSColor color)
    {
        var field = new NSTextField(CGRect.Empty)
        {
            StringValue = text,
            Editable = false,
            Selectable = true,
            Bordered = false,
            DrawsBackground = false,
            Font = font,
            TextColor = color,
            LineBreakMode = NSLineBreakMode.ByWordWrapping,
        };
        var cell = field.Cell;
        if (cell != null) cell.Wraps = true;
        return field;
    }

    /// <summary>创建空说明的诊断瓦片（说明与内容随后由 presenter 状态填充）。</summary>
    /// <returns>原生瓦片。</returns>
    private static MacDiagnosticTile Tile() => new();

    /// <summary>解除 presenter 订阅并释放位图与原生视图。</summary>
    /// <param name="disposing">是否由显式释放触发。</param>
    protected override void Dispose(bool disposing)
    {
        if (disposing && !_disposed)
        {
            _disposed = true;
            _presenter.Changed -= Sync;
            _presenter.CrosshairChanged -= Sync;
            foreach (var images in _images.Values)
            {
                images.SourceImage?.Dispose();
            }
            _images.Clear();
            foreach (var image in _stale) image.Dispose();
            _stale.Clear();
            _scroll.Dispose();
            _document.Dispose();
        }
        base.Dispose(disposing);
    }

    /// <summary>单张瓦片当前的主图位图缓存。</summary>
    private sealed class TileImages
    {
        /// <summary>当前主图源（<see cref="AnalysisTile.Source"/>）。</summary>
        public DecodedImage? Source { get; set; }

        /// <summary>主图对应的原生位图。</summary>
        public NSImage? SourceImage { get; set; }
    }

    /// <summary>顶边为原点的滚动内容容器；空白处点击清空诊断准星。</summary>
    private sealed class DocumentView(Action clearCrosshair) : NSView
    {
        /// <summary>布局坐标自顶向下。</summary>
        public override bool IsFlipped => true;

        /// <summary>点击内容空白处（瓦片会自行消费自身范围内的点击）时清空准星。</summary>
        public override void MouseDown(NSEvent theEvent) => clearCrosshair();
    }
}
