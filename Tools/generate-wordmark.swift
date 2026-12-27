// Pikro 参数化矢量文字 Logo 生成器与原生 macOS 可视化调参工具。
//
// 单一信源参数位于 Assets/wordmark-source.json，生成目标位于 Assets/pikro-wordmark.svg。
// 推荐通过启动器调用（自动缓存原生编译产物，秒开）：
//   ./Tools/wordmark-studio.sh
//   ./Tools/wordmark-studio.sh --cli
//   ./Tools/wordmark-studio.sh --cli --render artifacts/wordmark-preview.png

import AppKit
import CoreGraphics
import Foundation
import ImageIO
import SwiftUI
import UniformTypeIdentifiers

// MARK: - Paths & Constants

let repoRootURL: URL = {
    if let envRoot = ProcessInfo.processInfo.environment["PIKRO_REPO_ROOT"], !envRoot.isEmpty {
        return URL(fileURLWithPath: envRoot, isDirectory: true)
    }
    let filePath = #filePath
    if filePath.hasPrefix("/") {
        return URL(fileURLWithPath: filePath)
            .deletingLastPathComponent()
            .deletingLastPathComponent()
    }
    return URL(fileURLWithPath: FileManager.default.currentDirectoryPath, isDirectory: true)
}()

let defaultConfigURL = repoRootURL.appendingPathComponent("Assets/wordmark-source.json")
let defaultSVGOutputURL = repoRootURL.appendingPathComponent("Assets/pikro-wordmark.svg")
let defaultAISVGOutputURL = repoRootURL.appendingPathComponent("Assets/pikro-ai-wordmark.svg")
let defaultAppIconPreviewURL = repoRootURL.appendingPathComponent("Assets/icon-rendered.png")

// MARK: - Source Specification (SSOT)

struct MetricsSpec: Codable, Equatable, Sendable {
    var capBaseline: Double = 0.0
    var capHeight: Double = 1000.0
    var lowerBaseline: Double = 0.0
    var xHeight: Double = 785.0
    var ascenderHeight: Double = 1000.0
    var overshoot: Double = 6.0

    init() {}

    init(from decoder: Decoder) throws {
        let c = try decoder.container(keyedBy: CodingKeys.self)
        capBaseline = try c.decodeIfPresent(Double.self, forKey: .capBaseline) ?? 0.0
        capHeight = try c.decodeIfPresent(Double.self, forKey: .capHeight) ?? 1000.0
        lowerBaseline = try c.decodeIfPresent(Double.self, forKey: .lowerBaseline) ?? 0.0
        xHeight = try c.decodeIfPresent(Double.self, forKey: .xHeight) ?? 785.0
        ascenderHeight = try c.decodeIfPresent(Double.self, forKey: .ascenderHeight) ?? 1000.0
        overshoot = try c.decodeIfPresent(Double.self, forKey: .overshoot) ?? 6.0
    }
}

struct StrokeSpec: Codable, Equatable, Sendable {
    var verticalWidth: Double = 268.0
    var horizontalRatio: Double = 0.82
    var kDiagonalRatio: Double = 0.88

    var horizontalWidth: Double {
        max(20.0, verticalWidth * horizontalRatio)
    }

    var kDiagonalWidth: Double {
        max(20.0, verticalWidth * kDiagonalRatio)
    }

    init() {}

    init(from decoder: Decoder) throws {
        let c = try decoder.container(keyedBy: CodingKeys.self)
        verticalWidth = try c.decodeIfPresent(Double.self, forKey: .verticalWidth) ?? 268.0
        horizontalRatio = try c.decodeIfPresent(Double.self, forKey: .horizontalRatio) ?? 0.82
        kDiagonalRatio = try c.decodeIfPresent(Double.self, forKey: .kDiagonalRatio) ?? 0.88
    }
}

struct CornersSpec: Codable, Equatable, Sendable {
    /// 笔画大转折外圆角（Apple 连续曲率，P 碗右侧、k 外弯道、r 左上肩、o 四角）
    var strokeOuterRadius: Double = 290.0
    /// 笔画大转折内圆角（Apple 连续曲率，P 碗内侧、k 内弯道、r 内肩、o 内孔四角）
    var strokeInnerRadius: Double = 105.0
    /// 苹果连续曲率强度（0 = 标准圆弧，1 = 100% Apple `.continuous` G2 连续曲率）
    var cornerSmoothness: Double = 1.0
    /// 字形倒角 / 端点小圆角（i 的方形倒角、各笔画末端及直转角）
    var glyphCornerRadius: Double = 32.0
    /// 字形倒角是否同步启用 Apple 连续曲率
    var glyphContinuousCorners: Bool = false
    /// i 点是否独立设置圆角
    var independentIDotRadius: Bool = false
    /// i 点独立圆角半径
    var iDotCornerRadius: Double = 32.0
    /// k 水平腰桥接竖干的内倒角
    var kStemFillet: Double = 8.0
    /// k 上下弯道交汇处的右侧 V 缺口圆角
    var kNotchRadius: Double = 6.0
    /// P 碗底接竖干的颈部内倒角
    var pNeckFillet: Double = 18.0

    var effectiveIDotRadius: Double {
        independentIDotRadius ? iDotCornerRadius : glyphCornerRadius
    }

    var effectiveGlyphSmoothness: Double {
        glyphContinuousCorners ? cornerSmoothness : 0.0
    }

    init() {}

    init(from decoder: Decoder) throws {
        let c = try decoder.container(keyedBy: CodingKeys.self)
        strokeOuterRadius = try c.decodeIfPresent(Double.self, forKey: .strokeOuterRadius) ?? 290.0
        strokeInnerRadius = try c.decodeIfPresent(Double.self, forKey: .strokeInnerRadius) ?? 105.0
        cornerSmoothness = try c.decodeIfPresent(Double.self, forKey: .cornerSmoothness) ?? 1.0
        glyphCornerRadius = try c.decodeIfPresent(Double.self, forKey: .glyphCornerRadius) ?? 32.0
        glyphContinuousCorners = try c.decodeIfPresent(Bool.self, forKey: .glyphContinuousCorners) ?? false
        independentIDotRadius = try c.decodeIfPresent(Bool.self, forKey: .independentIDotRadius) ?? false
        iDotCornerRadius = try c.decodeIfPresent(Double.self, forKey: .iDotCornerRadius) ?? 32.0
        kStemFillet = try c.decodeIfPresent(Double.self, forKey: .kStemFillet) ?? 8.0
        kNotchRadius = try c.decodeIfPresent(Double.self, forKey: .kNotchRadius) ?? 6.0
        pNeckFillet = try c.decodeIfPresent(Double.self, forKey: .pNeckFillet) ?? 18.0
    }
}

struct WidthsSpec: Codable, Equatable, Sendable {
    var p: Double = 1090.0
    /// i 竖干宽度相对竖画粗细的比例
    var iScale: Double = 1.00
    var k: Double = 1040.0
    var r: Double = 995.0
    var o: Double = 1200.0

    init() {}

    init(from decoder: Decoder) throws {
        let c = try decoder.container(keyedBy: CodingKeys.self)
        p = try c.decodeIfPresent(Double.self, forKey: .p) ?? 1090.0
        iScale = try c.decodeIfPresent(Double.self, forKey: .iScale) ?? 1.00
        k = try c.decodeIfPresent(Double.self, forKey: .k) ?? 1040.0
        r = try c.decodeIfPresent(Double.self, forKey: .r) ?? 995.0
        o = try c.decodeIfPresent(Double.self, forKey: .o) ?? 1200.0
    }
}

struct SpacingSpec: Codable, Equatable, Sendable {
    /// 整体字间距（未倾斜坐标系下相邻字形间距）
    var tracking: Double = 140.0
    /// 字偶微调
    var kernPI: Double = 14.0
    var kernIK: Double = 36.0
    var kernKR: Double = -54.0
    var kernRO: Double = -32.0

    init() {}

    init(from decoder: Decoder) throws {
        let c = try decoder.container(keyedBy: CodingKeys.self)
        tracking = try c.decodeIfPresent(Double.self, forKey: .tracking) ?? 140.0
        kernPI = try c.decodeIfPresent(Double.self, forKey: .kernPI) ?? 14.0
        kernIK = try c.decodeIfPresent(Double.self, forKey: .kernIK) ?? 36.0
        kernKR = try c.decodeIfPresent(Double.self, forKey: .kernKR) ?? -54.0
        kernRO = try c.decodeIfPresent(Double.self, forKey: .kernRO) ?? -32.0
    }
}

struct AnatomySpec: Codable, Equatable, Sendable {
    // P
    /// P 碗底占大写高度的比例（0 = 基线，1 = 顶线）
    var pBowlBottomRatio: Double = 0.30
    /// P 碗内左侧直角的轻微圆角比例（相对 glyphCornerRadius）
    var pInnerLeftCornerRatio: Double = 0.45

    // i
    /// i 点高度
    var iDotHeight: Double = 228.0
    /// i 点宽度相对 i 竖干宽度的比例
    var iDotWidthScale: Double = 1.01
    /// i 点顶相对升部顶线的垂直偏移
    var iDotOffsetY: Double = 0.0
    /// i 竖干顶相对小写顶线 (x-Height) 的垂直偏移
    var iStemTopOffset: Double = -108.0

    // k（向上与向下两条弯道叠加）
    /// k 水平腰桥中心高度占 x-Height 比例
    var kWaistRatio: Double = 0.51
    /// k 弯道中心转折位置（占竖干右侧到字宽的比例）
    var kBendPosition: Double = 0.37
    /// k 上/下弯道内圆角相对笔画内圆角的倍率
    var kInnerBendScale: Double = 1.05
    /// k 上/下弯道外圆角相对笔画外圆角的倍率
    var kOuterBendScale: Double = 1.12
    /// k 上弯道相对下弯道的宽度差
    var kUpperWidthDelta: Double = -34.0
    /// k 上弯道顶相对 x-Height 的垂直偏移
    var kArmTopOffset: Double = 0.0

    // r
    /// r 内肩圆角相对笔画内圆角的倍率
    var rInnerRadiusScale: Double = 1.25

    init() {}

    init(from decoder: Decoder) throws {
        let c = try decoder.container(keyedBy: CodingKeys.self)
        pBowlBottomRatio = try c.decodeIfPresent(Double.self, forKey: .pBowlBottomRatio) ?? 0.30
        pInnerLeftCornerRatio = try c.decodeIfPresent(Double.self, forKey: .pInnerLeftCornerRatio) ?? 0.45
        iDotHeight = try c.decodeIfPresent(Double.self, forKey: .iDotHeight) ?? 228.0
        iDotWidthScale = try c.decodeIfPresent(Double.self, forKey: .iDotWidthScale) ?? 1.01
        iDotOffsetY = try c.decodeIfPresent(Double.self, forKey: .iDotOffsetY) ?? 0.0
        iStemTopOffset = try c.decodeIfPresent(Double.self, forKey: .iStemTopOffset) ?? -108.0
        kWaistRatio = try c.decodeIfPresent(Double.self, forKey: .kWaistRatio) ?? 0.51
        kBendPosition = try c.decodeIfPresent(Double.self, forKey: .kBendPosition) ?? 0.37
        kInnerBendScale = try c.decodeIfPresent(Double.self, forKey: .kInnerBendScale) ?? 1.05
        kOuterBendScale = try c.decodeIfPresent(Double.self, forKey: .kOuterBendScale) ?? 1.12
        kUpperWidthDelta = try c.decodeIfPresent(Double.self, forKey: .kUpperWidthDelta) ?? -34.0
        kArmTopOffset = try c.decodeIfPresent(Double.self, forKey: .kArmTopOffset) ?? 0.0
        rInnerRadiusScale = try c.decodeIfPresent(Double.self, forKey: .rInnerRadiusScale) ?? 1.25
    }
}

struct AIBadgeSpec: Codable, Equatable, Sendable {
    /// o 右侧到 AI 标签左侧的间距（未倾斜坐标系）
    var gap: Double = 280.0
    /// AI 标签总宽度
    var width: Double = 1520.0
    /// AI 标签高度相对大写高度的比例
    var heightRatio: Double = 1.00
    /// AI 标签垂直微调偏移
    var offsetY: Double = 0.0
    /// AI 标签外框圆角（同步启用 Apple G2 连续曲率）
    var cornerRadius: Double = 185.0

    /// 镂空文字 AI 高度相对标签高度的比例
    var textHeightRatio: Double = 0.68
    /// 镂空文字笔画粗细相对主竖画的比例
    var textStrokeScale: Double = 0.60
    /// 镂空文字字形圆角相对主字形圆角的比例
    var textCornerScale: Double = 0.68
    /// 镂空 A 与 I 之间的水平间距
    var aiGap: Double = 70.0
    /// 镂空文字在标签内的视觉水平微调
    var textOffsetX: Double = -20.0
    /// 镂空文字在标签内的视觉垂直微调
    var textOffsetY: Double = 0.0

    // A 单字结构
    /// 镂空 A 的宽度
    var aWidth: Double = 780.0
    /// 镂空 A 顶冠宽度相对镂空笔画粗细的倍率
    var aApexWidthScale: Double = 1.35
    /// 镂空 A 顶冠外圆角（Apple G2 连续曲率）
    var aApexCornerRadius: Double = 44.0
    /// 镂空 A 横梁中心高度占镂空字高的比例
    var aCrossbarRatio: Double = 0.29
    /// 镂空 A 横梁粗细相对镂空横画的倍率
    var aCrossbarThicknessScale: Double = 1.00
    /// 镂空 A 横梁下方拱门内圆角
    var aArchInnerRadius: Double = 18.0
    /// 镂空 A 内部三角底角内圆角
    var aCounterBottomRadius: Double = 18.0
    /// 镂空 A 内部三角顶角内圆角
    var aCounterPeakRadius: Double = 24.0

    // I 单字结构
    /// 镂空 I 宽度相对镂空笔画粗细的倍率
    var iWidthScale: Double = 1.00
    /// 镂空 I 圆角相对镂空字形圆角的倍率
    var iCornerScale: Double = 1.00
    /// 镂空 I 高度微调
    var iHeightDelta: Double = 0.0
    /// 镂空 I 垂直微调
    var iOffsetY: Double = 0.0

    init() {}

    init(from decoder: Decoder) throws {
        let c = try decoder.container(keyedBy: CodingKeys.self)
        gap = try c.decodeIfPresent(Double.self, forKey: .gap) ?? 280.0
        width = try c.decodeIfPresent(Double.self, forKey: .width) ?? 1520.0
        heightRatio = try c.decodeIfPresent(Double.self, forKey: .heightRatio) ?? 1.00
        offsetY = try c.decodeIfPresent(Double.self, forKey: .offsetY) ?? 0.0
        cornerRadius = try c.decodeIfPresent(Double.self, forKey: .cornerRadius) ?? 185.0
        textHeightRatio = try c.decodeIfPresent(Double.self, forKey: .textHeightRatio) ?? 0.68
        textStrokeScale = try c.decodeIfPresent(Double.self, forKey: .textStrokeScale) ?? 0.60
        textCornerScale = try c.decodeIfPresent(Double.self, forKey: .textCornerScale) ?? 0.68
        aiGap = try c.decodeIfPresent(Double.self, forKey: .aiGap) ?? 70.0
        textOffsetX = try c.decodeIfPresent(Double.self, forKey: .textOffsetX) ?? -20.0
        textOffsetY = try c.decodeIfPresent(Double.self, forKey: .textOffsetY) ?? 0.0
        aWidth = try c.decodeIfPresent(Double.self, forKey: .aWidth) ?? 780.0
        aApexWidthScale = try c.decodeIfPresent(Double.self, forKey: .aApexWidthScale) ?? 1.35
        aApexCornerRadius = try c.decodeIfPresent(Double.self, forKey: .aApexCornerRadius) ?? 44.0
        aCrossbarRatio = try c.decodeIfPresent(Double.self, forKey: .aCrossbarRatio) ?? 0.29
        aCrossbarThicknessScale = try c.decodeIfPresent(Double.self, forKey: .aCrossbarThicknessScale) ?? 1.00
        aArchInnerRadius = try c.decodeIfPresent(Double.self, forKey: .aArchInnerRadius) ?? 18.0
        aCounterBottomRadius = try c.decodeIfPresent(Double.self, forKey: .aCounterBottomRadius) ?? 18.0
        aCounterPeakRadius = try c.decodeIfPresent(Double.self, forKey: .aCounterPeakRadius) ?? 24.0
        iWidthScale = try c.decodeIfPresent(Double.self, forKey: .iWidthScale) ?? 1.00
        iCornerScale = try c.decodeIfPresent(Double.self, forKey: .iCornerScale) ?? 1.00
        iHeightDelta = try c.decodeIfPresent(Double.self, forKey: .iHeightDelta) ?? 0.0
        iOffsetY = try c.decodeIfPresent(Double.self, forKey: .iOffsetY) ?? 0.0
    }
}

struct ExportSpec: Codable, Equatable, Sendable {
    var fillColor: [Double] = [0.0, 0.0, 0.0, 1.0]
    var useCurrentColorInSVG: Bool = false
    var padding: Double = 60.0

    init() {}

    init(from decoder: Decoder) throws {
        let c = try decoder.container(keyedBy: CodingKeys.self)
        fillColor = try c.decodeIfPresent([Double].self, forKey: .fillColor) ?? [0.0, 0.0, 0.0, 1.0]
        useCurrentColorInSVG = try c.decodeIfPresent(Bool.self, forKey: .useCurrentColorInSVG) ?? false
        padding = try c.decodeIfPresent(Double.self, forKey: .padding) ?? 60.0
    }
}

struct WordmarkSpec: Codable, Equatable, Sendable {
    var slantDeg: Double = 10.0
    var metrics: MetricsSpec = MetricsSpec()
    var stroke: StrokeSpec = StrokeSpec()
    var corners: CornersSpec = CornersSpec()
    var widths: WidthsSpec = WidthsSpec()
    var spacing: SpacingSpec = SpacingSpec()
    var anatomy: AnatomySpec = AnatomySpec()
    var aiBadge: AIBadgeSpec = AIBadgeSpec()
    var export: ExportSpec = ExportSpec()

    init() {}

    init(from decoder: Decoder) throws {
        let c = try decoder.container(keyedBy: CodingKeys.self)
        slantDeg = try c.decodeIfPresent(Double.self, forKey: .slantDeg) ?? 10.0
        metrics = try c.decodeIfPresent(MetricsSpec.self, forKey: .metrics) ?? MetricsSpec()
        stroke = try c.decodeIfPresent(StrokeSpec.self, forKey: .stroke) ?? StrokeSpec()
        corners = try c.decodeIfPresent(CornersSpec.self, forKey: .corners) ?? CornersSpec()
        widths = try c.decodeIfPresent(WidthsSpec.self, forKey: .widths) ?? WidthsSpec()
        spacing = try c.decodeIfPresent(SpacingSpec.self, forKey: .spacing) ?? SpacingSpec()
        anatomy = try c.decodeIfPresent(AnatomySpec.self, forKey: .anatomy) ?? AnatomySpec()
        aiBadge = try c.decodeIfPresent(AIBadgeSpec.self, forKey: .aiBadge) ?? AIBadgeSpec()
        export = try c.decodeIfPresent(ExportSpec.self, forKey: .export) ?? ExportSpec()
    }

    static func load(from url: URL) throws -> WordmarkSpec {
        let data = try Data(contentsOf: url)
        return try JSONDecoder().decode(WordmarkSpec.self, from: data)
    }

    func save(to url: URL) throws {
        let enc = JSONEncoder()
        enc.outputFormatting = [.prettyPrinted, .sortedKeys]
        let data = try enc.encode(self)
        try FileManager.default.createDirectory(at: url.deletingLastPathComponent(), withIntermediateDirectories: true)
        try data.write(to: url, options: .atomic)
    }
}

// MARK: - 2D Vector Geometry & Apple Continuous Curvature Engine

struct Vec2: Equatable, Sendable {
    var x: Double
    var y: Double

    static func + (a: Vec2, b: Vec2) -> Vec2 { Vec2(x: a.x + b.x, y: a.y + b.y) }
    static func - (a: Vec2, b: Vec2) -> Vec2 { Vec2(x: a.x - b.x, y: a.y - b.y) }
    static func * (a: Vec2, s: Double) -> Vec2 { Vec2(x: a.x * s, y: a.y * s) }

    var length: Double { hypot(x, y) }

    func normalized() -> Vec2 {
        let len = length
        guard len > 1e-9 else { return Vec2(x: 0, y: 0) }
        return Vec2(x: x / len, y: y / len)
    }

    static func dot(_ a: Vec2, _ b: Vec2) -> Double { a.x * b.x + a.y * b.y }
    static func cross(_ a: Vec2, _ b: Vec2) -> Double { a.x * b.y - a.y * b.x }
    static func lerp(_ a: Vec2, _ b: Vec2, _ t: Double) -> Vec2 { a + (b - a) * t }
}

struct CornerVertex: Sendable {
    var point: Vec2
    var radius: Double
    var smoothness: Double = 0.0
}

enum PathOp: Sendable {
    case move(Vec2)
    case line(Vec2)
    case cubic(Vec2, Vec2, Vec2)
    case close
}

struct CubicSeg: Sendable {
    var p0: Vec2
    var c1: Vec2
    var c2: Vec2
    var p3: Vec2

    static func line(_ a: Vec2, _ b: Vec2) -> CubicSeg {
        CubicSeg(p0: a, c1: Vec2.lerp(a, b, 1.0 / 3.0), c2: Vec2.lerp(a, b, 2.0 / 3.0), p3: b)
    }

    func eval(_ t: Double) -> Vec2 {
        let mt = 1.0 - t
        return p0 * (mt * mt * mt)
            + c1 * (3.0 * mt * mt * t)
            + c2 * (3.0 * mt * t * t)
            + p3 * (t * t * t)
    }

    func tangent(_ t: Double) -> Vec2 {
        let mt = 1.0 - t
        let d = (c1 - p0) * (3.0 * mt * mt)
            + (c2 - c1) * (6.0 * mt * t)
            + (p3 - c2) * (3.0 * t * t)
        if d.length > 1e-9 { return d.normalized() }
        return (p3 - p0).normalized()
    }

    func split(at t: Double) -> (CubicSeg, CubicSeg) {
        let p01 = Vec2.lerp(p0, c1, t)
        let p12 = Vec2.lerp(c1, c2, t)
        let p23 = Vec2.lerp(c2, p3, t)
        let p012 = Vec2.lerp(p01, p12, t)
        let p123 = Vec2.lerp(p12, p23, t)
        let mid = Vec2.lerp(p012, p123, t)
        return (
            CubicSeg(p0: p0, c1: p01, c2: p012, p3: mid),
            CubicSeg(p0: mid, c1: p123, c2: p23, p3: p3)
        )
    }

    func bbox() -> (minX: Double, maxX: Double, minY: Double, maxY: Double) {
        let xs = [p0.x, c1.x, c2.x, p3.x]
        let ys = [p0.y, c1.y, c2.y, p3.y]
        return (xs.min()!, xs.max()!, ys.min()!, ys.max()!)
    }

    func approxLength() -> Double {
        let chord = (p3 - p0).length
        let poly = (c1 - p0).length + (c2 - c1).length + (p3 - c2).length
        return (chord + poly) * 0.5
    }

    func isNearlyStraight() -> Bool {
        let d = p3 - p0
        let len = d.length
        if len < 1e-5 { return true }
        let u = d * (1.0 / len)
        let e1 = abs(Vec2.cross(c1 - p0, u))
        let e2 = abs(Vec2.cross(c2 - p0, u))
        return max(e1, e2) < 1e-3
    }
}

struct GlyphLayout: Sendable {
    let id: String
    let label: String
    /// Upright horizontal origin & width (before italic shear)
    let uprightX: Double
    let uprightWidth: Double
    let contours: [[PathOp]]
}

struct BuiltWordmark: Sendable {
    let glyphs: [GlyphLayout]
    let minX: Double
    let maxX: Double
    let minY: Double
    let maxY: Double
    let slantTan: Double

    var width: Double { max(1.0, maxX - minX) }
    var height: Double { max(1.0, maxY - minY) }
}

func shearPoint(_ p: Vec2, slantTan: Double) -> Vec2 {
    Vec2(x: p.x + p.y * slantTan, y: p.y)
}

/// 生成单处转角的精确贝塞尔段：
/// - `smoothness == 0`：标准精确圆弧
/// - `smoothness == 1`：精确 Apple `.continuous` 3 段 G2 连续曲率圆角（含 Apple 边缘自适应收拢算法）
/// - `0 < smoothness < 1`：在圆弧与 Apple 连续曲率间平滑插值
///
/// 坐标系：`dIn` 从顶点 `V` 指向前一点，`dOut` 从顶点 `V` 指向后一点；
/// `availIn` / `availOut` 分别为入边与出边允许消耗的最大切线长度。
func buildCornerBeziers(
    vertex v: Vec2,
    dirIn dIn: Vec2,
    dirOut dOut: Vec2,
    radius r: Double,
    smoothness rawS: Double,
    availIn: Double,
    availOut: Double
) -> (start: Vec2, end: Vec2, segments: [CubicSeg]) {
    let cosT = max(-1.0, min(1.0, Vec2.dot(dIn, dOut)))
    let theta = acos(cosT)
    if r <= 1e-4 || theta < 0.02 || theta > .pi - 0.02 || availIn <= 1e-3 || availOut <= 1e-3 {
        return (v, v, [])
    }

    let half = theta * 0.5
    let tArc = r / tan(half)
    let tBase = min(tArc, availIn, availOut)
    if tBase <= 1e-3 {
        return (v, v, [])
    }

    let s = max(0.0, min(1.0, rawS))

    // Pure circular arc (fast 1-cubic path when s == 0)
    if s <= 1e-4 {
        let alpha = .pi - theta
        let kCirc = (4.0 / 3.0) * tan(alpha * 0.25) * tan(half)
        let t1 = v + dIn * tBase
        let t2 = v + dOut * tBase
        let c1 = t1 + (v - t1) * kCirc
        let c2 = t2 + (v - t2) * kCirc
        return (t1, t2, [CubicSeg(p0: t1, c1: c1, c2: c2, p3: t2)])
    }

    // Apple `.continuous` G2 3-cubic exact coefficients (in local `(dIn * tBase, dOut * tBase)` basis):
    // Unconstrained lead-in p0 = 1.528665; shrinks smoothly to 1.0 as available edge tightens.
    let appleP0Max = 1.528665
    let pIn = min(availIn, tBase * (1.0 + (appleP0Max - 1.0) * s))
    let pOut = min(availOut, tBase * (1.0 + (appleP0Max - 1.0) * s))

    let tNormIn = max(0.0, min(1.0, (pIn / tBase - 1.0) / (appleP0Max - 1.0)))
    let tNormOut = max(0.0, min(1.0, (pOut / tBase - 1.0) / (appleP0Max - 1.0)))

    // Apple continuous control coefficients (exact match to SwiftUI RoundedRectangle(style: .continuous))
    let apP0In = pIn / tBase
    let apC1In = 0.960000 + 0.128490 * tNormIn
    let apC2In = 0.820000 + 0.048407 * tNormIn
    let apP0Out = pOut / tBase
    let apC1Out = 0.960000 + 0.128490 * tNormOut
    let apC2Out = 0.820000 + 0.048407 * tNormOut

    let apA = (0.631494, 0.074911)
    let apC3 = (0.372824, 0.169060)
    let apC4 = (0.169060, 0.372824)
    let apB = (0.074911, 0.631494)

    // Matching 3-cubic decomposition of a standard circular arc (0..22.5°, 22.5..67.5°, 67.5..90°)
    let ciP0 = 1.0
    let ciC1 = 0.868678
    let ciC2 = (0.738642, 0.025866)
    let ciA = (0.617317, 0.076120)
    let ciC3 = (0.372289, 0.177609)
    let ciC4 = (0.177609, 0.372289)
    let ciB = (0.076120, 0.617317)
    let ciC5 = (0.025866, 0.738642)

    func mix(_ a: Double, _ b: Double) -> Double { a + (b - a) * s }
    func pt(_ u: Double, _ w: Double) -> Vec2 { v + dIn * (u * tBase) + dOut * (w * tBase) }

    let startPt = pt(mix(ciP0, apP0In), 0.0)
    let c1 = pt(mix(ciC1, apC1In), 0.0)
    let c2 = pt(mix(ciC2.0, apC2In), mix(ciC2.1, 0.0))
    let ptA = pt(mix(ciA.0, apA.0), mix(ciA.1, apA.1))

    let c3 = pt(mix(ciC3.0, apC3.0), mix(ciC3.1, apC3.1))
    let c4 = pt(mix(ciC4.0, apC4.0), mix(ciC4.1, apC4.1))
    let ptB = pt(mix(ciB.0, apB.0), mix(ciB.1, apB.1))

    let c5 = pt(mix(ciC5.0, 0.0), mix(ciC5.1, apC2Out))
    let c6 = pt(0.0, mix(ciC1, apC1Out))
    let endPt = pt(0.0, mix(ciP0, apP0Out))

    return (
        startPt,
        endPt,
        [
            CubicSeg(p0: startPt, c1: c1, c2: c2, p3: ptA),
            CubicSeg(p0: ptA, c1: c3, c2: c4, p3: ptB),
            CubicSeg(p0: ptB, c1: c5, c2: c6, p3: endPt),
        ]
    )
}

func appendCubicSegments(_ segs: [CubicSeg], to ops: inout [PathOp], hasStarted: inout Bool) {
    for seg in segs {
        if !hasStarted {
            ops.append(.move(seg.p0))
            hasStarted = true
        } else {
            // Connect if gap > tiny tolerance
            if let last = lastEndpoint(of: ops), (seg.p0 - last).length > 1e-3 {
                ops.append(.line(seg.p0))
            }
        }
        if seg.isNearlyStraight() {
            if (seg.p3 - seg.p0).length > 1e-3 {
                ops.append(.line(seg.p3))
            }
        } else {
            ops.append(.cubic(seg.c1, seg.c2, seg.p3))
        }
    }
}

func lastEndpoint(of ops: [PathOp]) -> Vec2? {
    for op in ops.reversed() {
        switch op {
        case .move(let p), .line(let p), .cubic(_, _, let p):
            return p
        case .close:
            continue
        }
    }
    return nil
}

func buildFilletedContour(_ rawVertices: [CornerVertex]) -> [PathOp] {
    var verts: [CornerVertex] = []
    for v in rawVertices {
        if let last = verts.last, (v.point - last.point).length < 1e-4 {
            continue
        }
        verts.append(v)
    }
    if verts.count >= 2, (verts[0].point - verts[verts.count - 1].point).length < 1e-4 {
        verts.removeLast()
    }
    let n = verts.count
    guard n >= 3 else { return [] }

    var edgeLen = [Double](repeating: 0, count: n)
    var dirIn = [Vec2](repeating: Vec2(x: 0, y: 0), count: n)
    var dirOut = [Vec2](repeating: Vec2(x: 0, y: 0), count: n)
    var tBaseReq = [Double](repeating: 0, count: n)
    var tLeadReq = [Double](repeating: 0, count: n)

    for i in 0..<n {
        let next = (i + 1) % n
        edgeLen[i] = (verts[next].point - verts[i].point).length
    }

    for i in 0..<n {
        let prev = (i + n - 1) % n
        let next = (i + 1) % n
        let dIn = (verts[prev].point - verts[i].point).normalized()
        let dOut = (verts[next].point - verts[i].point).normalized()
        dirIn[i] = dIn
        dirOut[i] = dOut

        let cosT = max(-1.0, min(1.0, Vec2.dot(dIn, dOut)))
        let t = acos(cosT)
        let r = max(0.0, verts[i].radius)
        if r <= 1e-4 || t < 0.02 || t > .pi - 0.02 {
            tBaseReq[i] = 0.0
            tLeadReq[i] = 0.0
        } else {
            let s = max(0.0, min(1.0, verts[i].smoothness))
            let tArc = r / tan(t * 0.5)
            tBaseReq[i] = tArc
            tLeadReq[i] = tArc * (1.0 + 0.528665 * s)
        }
    }

    // First allocate each edge's available budget proportionally between its two endpoints,
    // ensuring both base radius and Apple continuous lead-in never collide on any edge!
    var availIn = [Double](repeating: 0, count: n)
    var availOut = [Double](repeating: 0, count: n)
    for i in 0..<n {
        let next = (i + 1) % n
        let L = edgeLen[i] * 0.998
        let a = tLeadReq[i]
        let b = tLeadReq[next]
        if a + b <= L || (a + b) < 1e-6 {
            availOut[i] = a > 1e-6 ? L - b : L * 0.5
            availIn[next] = b > 1e-6 ? L - a : L * 0.5
        } else {
            // Proportional split by base radius (so a tiny glyph corner doesn't starve a big stroke corner,
            // and symmetric corners split 50/50 cleanly)
            let wA = max(1e-4, tBaseReq[i])
            let wB = max(1e-4, tBaseReq[next])
            availOut[i] = L * (wA / (wA + wB))
            availIn[next] = L * (wB / (wA + wB))
        }
    }

    var ops: [PathOp] = []
    var hasStarted = false

    for i in 0..<n {
        let v = verts[i]
        let res = buildCornerBeziers(
            vertex: v.point,
            dirIn: dirIn[i],
            dirOut: dirOut[i],
            radius: v.radius,
            smoothness: v.smoothness,
            availIn: availIn[i],
            availOut: availOut[i]
        )
        if res.segments.isEmpty {
            if !hasStarted {
                ops.append(.move(v.point))
                hasStarted = true
            } else {
                ops.append(.line(v.point))
            }
        } else {
            appendCubicSegments(res.segments, to: &ops, hasStarted: &hasStarted)
        }
    }

    ops.append(.close)
    return ops
}

// MARK: - Cubic Curve Intersection & Trimming (for Two-Road `k` Union)

struct CurveHit {
    let segIndexA: Int
    let tA: Double
    let segIndexB: Int
    let tB: Double
    let point: Vec2
}

func bboxOverlaps(
    _ a: (minX: Double, maxX: Double, minY: Double, maxY: Double),
    _ b: (minX: Double, maxX: Double, minY: Double, maxY: Double)
) -> Bool {
    a.maxX >= b.minX - 1e-5 && b.maxX >= a.minX - 1e-5 && a.maxY >= b.minY - 1e-5 && b.maxY >= a.minY - 1e-5
}

func intersectTwoCubics(
    _ a: CubicSeg,
    tA0: Double,
    tA1: Double,
    _ b: CubicSeg,
    tB0: Double,
    tB1: Double,
    depth: Int,
    out: inout [(Double, Double, Vec2)]
) {
    let ba = a.bbox()
    let bb = b.bbox()
    guard bboxOverlaps(ba, bb) else { return }

    let sizeA = max(ba.maxX - ba.minX, ba.maxY - ba.minY)
    let sizeB = max(bb.maxX - bb.minX, bb.maxY - bb.minY)
    if depth >= 22 || (sizeA < 1e-3 && sizeB < 1e-3) {
        let tmA = (tA0 + tA1) * 0.5
        let tmB = (tB0 + tB1) * 0.5
        let pt = (a.eval(0.5) + b.eval(0.5)) * 0.5
        if let last = out.last, (last.2 - pt).length < 0.5 {
            return
        }
        out.append((tmA, tmB, pt))
        return
    }

    let (aL, aR) = a.split(at: 0.5)
    let (bL, bR) = b.split(at: 0.5)
    let tmA = (tA0 + tA1) * 0.5
    let tmB = (tB0 + tB1) * 0.5

    intersectTwoCubics(aL, tA0: tA0, tA1: tmA, bL, tB0: tB0, tB1: tmB, depth: depth + 1, out: &out)
    intersectTwoCubics(aL, tA0: tA0, tA1: tmA, bR, tB0: tmB, tB1: tB1, depth: depth + 1, out: &out)
    intersectTwoCubics(aR, tA0: tmA, tA1: tA1, bL, tB0: tB0, tB1: tmB, depth: depth + 1, out: &out)
    intersectTwoCubics(aR, tA0: tmA, tA1: tA1, bR, tB0: tmB, tB1: tB1, depth: depth + 1, out: &out)
}

func findRightmostIntersection(chainA: [CubicSeg], chainB: [CubicSeg]) -> CurveHit? {
    var best: CurveHit? = nil
    for (ia, segA) in chainA.enumerated() {
        for (ib, segB) in chainB.enumerated() {
            var hits: [(Double, Double, Vec2)] = []
            intersectTwoCubics(segA, tA0: 0, tA1: 1, segB, tB0: 0, tB1: 1, depth: 0, out: &hits)
            for (ta, tb, pt) in hits {
                if best == nil || pt.x > best!.point.x {
                    best = CurveHit(segIndexA: ia, tA: ta, segIndexB: ib, tB: tb, point: pt)
                }
            }
        }
    }
    return best
}

func trimChainPrefix(_ chain: [CubicSeg], segIndex: Int, t: Double) -> [CubicSeg] {
    var result: [CubicSeg] = []
    if segIndex > 0 {
        result.append(contentsOf: chain[0..<segIndex])
    }
    if t > 1e-5 {
        let (left, _) = chain[segIndex].split(at: min(1.0, t))
        result.append(left)
    }
    return result
}

func trimChainSuffix(_ chain: [CubicSeg], segIndex: Int, t: Double) -> [CubicSeg] {
    var result: [CubicSeg] = []
    if t < 1.0 - 1e-5 {
        let (_, right) = chain[segIndex].split(at: max(0.0, t))
        result.append(right)
    }
    if segIndex + 1 < chain.count {
        result.append(contentsOf: chain[(segIndex + 1)...])
    }
    return result
}

/// 从曲线链末尾回退指定弧长距离（用于 V 缺口平滑倒角）
func trimEndByDistance(_ chain: [CubicSeg], distance: Double) -> [CubicSeg] {
    guard distance > 1e-3, !chain.isEmpty else { return chain }
    var remaining = distance
    var out = chain
    while !out.isEmpty && remaining > 1e-4 {
        let seg = out.removeLast()
        let len = seg.approxLength()
        if len <= remaining + 1e-4 {
            remaining -= len
        } else {
            let frac = max(0.02, min(0.98, 1.0 - remaining / len))
            let (left, _) = seg.split(at: frac)
            out.append(left)
            remaining = 0
        }
    }
    return out
}

/// 从曲线链开头裁去指定弧长距离（用于 V 缺口平滑倒角）
func trimStartByDistance(_ chain: [CubicSeg], distance: Double) -> [CubicSeg] {
    guard distance > 1e-3, !chain.isEmpty else { return chain }
    var remaining = distance
    var idx = 0
    while idx < chain.count && remaining > 1e-4 {
        let seg = chain[idx]
        let len = seg.approxLength()
        if len <= remaining + 1e-4 {
            remaining -= len
            idx += 1
        } else {
            let frac = max(0.02, min(0.98, remaining / len))
            let (_, right) = seg.split(at: frac)
            var out = [right]
            if idx + 1 < chain.count {
                out.append(contentsOf: chain[(idx + 1)...])
            }
            return out
        }
    }
    return []
}

// MARK: - Glyph Builders

func transformContour(_ ops: [PathOp], offsetX: Double, slantTan: Double) -> [PathOp] {
    func tx(_ p: Vec2) -> Vec2 {
        shearPoint(Vec2(x: p.x + offsetX, y: p.y), slantTan: slantTan)
    }
    return ops.map { op in
        switch op {
        case .move(let p): return .move(tx(p))
        case .line(let p): return .line(tx(p))
        case .cubic(let c1, let c2, let p): return .cubic(tx(c1), tx(c2), tx(p))
        case .close: return .close
        }
    }
}

func buildGlyphP(spec: WordmarkSpec) -> (width: Double, contours: [[PathOp]]) {
    let sv = max(20.0, spec.stroke.verticalWidth)
    let sh = spec.stroke.horizontalWidth
    let y0 = spec.metrics.capBaseline
    let capH = max(sh * 2.5, spec.metrics.capHeight)
    let y1 = y0 + capH
    let w = max(spec.widths.p, sv * 2.15)

    let maxBowlBottom = y1 - sh * 2.15
    let minBowlBottom = y0 + 20.0
    let bowlBottom = max(minBowlBottom, min(maxBowlBottom, y0 + capH * spec.anatomy.pBowlBottomRatio))

    let gR = spec.corners.glyphCornerRadius
    let gS = spec.corners.effectiveGlyphSmoothness
    let sR = spec.corners.strokeOuterRadius
    let iR = spec.corners.strokeInnerRadius
    let sm = spec.corners.cornerSmoothness
    let neckR = spec.corners.pNeckFillet

    let outerVerts: [CornerVertex] = [
        CornerVertex(point: Vec2(x: 0, y: y0), radius: gR, smoothness: gS),
        CornerVertex(point: Vec2(x: sv, y: y0), radius: gR, smoothness: gS),
        CornerVertex(point: Vec2(x: sv, y: bowlBottom), radius: neckR, smoothness: 0.0),
        CornerVertex(point: Vec2(x: w, y: bowlBottom), radius: sR, smoothness: sm),
        CornerVertex(point: Vec2(x: w, y: y1), radius: sR, smoothness: sm),
        CornerVertex(point: Vec2(x: 0, y: y1), radius: gR, smoothness: gS),
    ]
    var contours: [[PathOp]] = [buildFilletedContour(outerVerts)]

    let ix0 = sv
    let ix1 = w - sv
    let iy0 = bowlBottom + sh
    let iy1 = y1 - sh
    if ix1 > ix0 + 4.0 && iy1 > iy0 + 4.0 {
        let leftR = min(iR, gR * spec.anatomy.pInnerLeftCornerRatio)
        let innerVerts: [CornerVertex] = [
            CornerVertex(point: Vec2(x: ix0, y: iy0), radius: leftR, smoothness: 0.0),
            CornerVertex(point: Vec2(x: ix0, y: iy1), radius: leftR, smoothness: 0.0),
            CornerVertex(point: Vec2(x: ix1, y: iy1), radius: iR, smoothness: sm),
            CornerVertex(point: Vec2(x: ix1, y: iy0), radius: iR, smoothness: sm),
        ]
        contours.append(buildFilletedContour(innerVerts))
    }

    return (w, contours)
}

func buildGlyphI(spec: WordmarkSpec) -> (width: Double, contours: [[PathOp]]) {
    let sv = max(20.0, spec.stroke.verticalWidth)
    let stemW = max(20.0, sv * spec.widths.iScale)
    let dotW = max(20.0, stemW * spec.anatomy.iDotWidthScale)
    let layoutW = max(stemW, dotW)

    let stemX0 = (layoutW - stemW) * 0.5
    let stemX1 = stemX0 + stemW
    let dotX0 = (layoutW - dotW) * 0.5
    let dotX1 = dotX0 + dotW

    let y0 = spec.metrics.lowerBaseline
    let xTop = y0 + spec.metrics.xHeight
    let ascTop = y0 + spec.metrics.ascenderHeight

    let dotH = max(20.0, spec.anatomy.iDotHeight)
    let dotTop = ascTop + spec.anatomy.iDotOffsetY
    let dotBottom = dotTop - dotH
    let stemTop = max(y0 + 30.0, xTop + spec.anatomy.iStemTopOffset)

    let stemR = spec.corners.glyphCornerRadius
    let dotR = spec.corners.effectiveIDotRadius
    let gS = spec.corners.effectiveGlyphSmoothness

    let stemVerts: [CornerVertex] = [
        CornerVertex(point: Vec2(x: stemX0, y: y0), radius: stemR, smoothness: gS),
        CornerVertex(point: Vec2(x: stemX1, y: y0), radius: stemR, smoothness: gS),
        CornerVertex(point: Vec2(x: stemX1, y: stemTop), radius: stemR, smoothness: gS),
        CornerVertex(point: Vec2(x: stemX0, y: stemTop), radius: stemR, smoothness: gS),
    ]

    let dotVerts: [CornerVertex] = [
        CornerVertex(point: Vec2(x: dotX0, y: dotBottom), radius: dotR, smoothness: gS),
        CornerVertex(point: Vec2(x: dotX1, y: dotBottom), radius: dotR, smoothness: gS),
        CornerVertex(point: Vec2(x: dotX1, y: dotTop), radius: dotR, smoothness: gS),
        CornerVertex(point: Vec2(x: dotX0, y: dotTop), radius: dotR, smoothness: gS),
    ]

    return (layoutW, [buildFilletedContour(stemVerts), buildFilletedContour(dotVerts)])
}

/// 求解斜线坡度 m = dx/dy，使得斜线中心线过 (centerX, midY)、外缘过 (outerX, endY) 且法向宽度恰为 strokeDiag。
func solveDiagonalSlope(dxOuter: Double, dy: Double, halfStroke: Double) -> Double {
    let safeDy = max(20.0, dy)
    let safeD = max(halfStroke + 8.0, dxOuter)
    let denom = safeDy * safeDy - halfStroke * halfStroke
    let disc = safeD * safeD + safeDy * safeDy - halfStroke * halfStroke
    if abs(denom) > 1e-3 && disc >= 0 {
        let m = (safeD * safeDy - halfStroke * sqrt(disc)) / denom
        if m > 0.12 && m < 4.0 {
            return m
        }
    }
    return max(0.18, min(3.0, (safeD - halfStroke) / safeDy))
}

/// 以「向上与向下两条连续曲率弯道叠加」构建 k 的单一精确闭合轮廓。
func buildGlyphK(spec: WordmarkSpec) -> (width: Double, contours: [[PathOp]]) {
    let sv = max(20.0, spec.stroke.verticalWidth)
    let sh = spec.stroke.horizontalWidth
    let sDiag = spec.stroke.kDiagonalWidth

    let y0 = spec.metrics.lowerBaseline
    let yAsc = y0 + max(120.0, spec.metrics.ascenderHeight)
    let yArmTop = y0 + max(sh * 1.6, spec.metrics.xHeight + spec.anatomy.kArmTopOffset)

    let wLeg = max(spec.widths.k, sv * 2.1)
    let wArm = max(wLeg + spec.anatomy.kUpperWidthDelta, sv * 1.9)
    let totalW = max(wLeg, wArm)

    let waistH = min(sh, (yArmTop - y0) * 0.65)
    let waistCenter = y0 + (yArmTop - y0) * max(0.22, min(0.78, spec.anatomy.kWaistRatio))
    let waistTop = min(yArmTop - 20.0, waistCenter + waistH * 0.5)
    let waistBot = max(y0 + 20.0, waistCenter - waistH * 0.5)
    let waistMid = (waistTop + waistBot) * 0.5

    // Two-road shared centerline bend point (centerBendX, waistMid)
    let minRightX = min(wLeg, wArm)
    let centerBendX = sv + max(15.0, (minRightX - sv) * max(0.10, min(0.75, spec.anatomy.kBendPosition)))

    let halfDiag = sDiag * 0.5
    let mUp = solveDiagonalSlope(dxOuter: wArm - centerBendX, dy: yArmTop - waistMid, halfStroke: halfDiag)
    let mDn = solveDiagonalSlope(dxOuter: wLeg - centerBendX, dy: waistMid - y0, halfStroke: halfDiag)

    let armHorizW = sDiag * hypot(1.0, mUp)
    let legHorizW = sDiag * hypot(1.0, mDn)

    let armLeftTopX = max(sv + 12.0, wArm - armHorizW)
    let legLeftBotX = max(sv + 12.0, wLeg - legHorizW)

    // Direction vectors of the two diagonal roads
    let uUp = Vec2(x: mUp, y: 1.0).normalized()    // up-right along upper arm
    let uDn = Vec2(x: mDn, y: -1.0).normalized()   // down-right along lower leg

    // Bend corner vertices for Road 1 (Upper) and Road 2 (Lower)
    let vUin = Vec2(x: armLeftTopX - (yArmTop - waistTop) * mUp, y: waistTop)
    let vUout = Vec2(x: wArm - (yArmTop - waistBot) * mUp, y: waistBot)
    let vLin = Vec2(x: legLeftBotX - (waistBot - y0) * mDn, y: waistBot)
    let vLout = Vec2(x: wLeg - (waistTop - y0) * mDn, y: waistTop)

    let gR = spec.corners.glyphCornerRadius
    let gS = spec.corners.effectiveGlyphSmoothness
    let sm = spec.corners.cornerSmoothness
    let stemR = spec.corners.kStemFillet
    let notchR = spec.corners.kNotchRadius

    let rInBend = max(0.0, spec.corners.strokeInnerRadius * spec.anatomy.kInnerBendScale)
    let rOutBend = max(0.0, spec.corners.strokeOuterRadius * spec.anatomy.kOuterBendScale)

    // --- Helper for terminal corners ---
    let ptLegBL = Vec2(x: legLeftBotX, y: y0)
    let ptLegBR = Vec2(x: wLeg, y: y0)
    let ptArmTR = Vec2(x: wArm, y: yArmTop)
    let ptArmTL = Vec2(x: armLeftTopX, y: yArmTop)

    let legBotAvail = (ptLegBR.x - ptLegBL.x) * 0.48
    let armTopAvail = (ptArmTR.x - ptArmTL.x) * 0.48

    let legBRCorner = buildCornerBeziers(
        vertex: ptLegBR,
        dirIn: Vec2(x: -1, y: 0),
        dirOut: Vec2(x: -uDn.x, y: -uDn.y),
        radius: gR,
        smoothness: gS,
        availIn: legBotAvail,
        availOut: max(10.0, (vLout - ptLegBR).length * 0.35)
    )
    let armTRCorner = buildCornerBeziers(
        vertex: ptArmTR,
        dirIn: Vec2(x: -uUp.x, y: -uUp.y),
        dirOut: Vec2(x: -1, y: 0),
        radius: gR,
        smoothness: gS,
        availIn: max(10.0, (ptArmTR - vUout).length * 0.35),
        availOut: armTopAvail
    )

    // --- Build Outer Curved Road 2 (Lower Road: from legBR up-left through vLout to waistTop) ---
    let legDiagAvail = max(10.0, (vLout - legBRCorner.end).length * 0.96)
    let lOutBend = buildCornerBeziers(
        vertex: vLout,
        dirIn: uDn,                     // from vLout back toward ptLegBR (down-right)
        dirOut: Vec2(x: -1, y: 0),      // from vLout left along y = waistTop
        radius: rOutBend,
        smoothness: sm,
        availIn: legDiagAvail,
        availOut: max(200.0, vLout.x + 600.0)
    )
    var dnOuterChain: [CubicSeg] = []
    if (lOutBend.start - legBRCorner.end).length > 1e-3 {
        dnOuterChain.append(.line(legBRCorner.end, lOutBend.start))
    }
    dnOuterChain.append(contentsOf: lOutBend.segments)
    let dnHorizFarLeft = Vec2(x: min(sv - 100.0, lOutBend.end.x - 400.0), y: waistTop)
    dnOuterChain.append(.line(lOutBend.end, dnHorizFarLeft))

    // --- Build Outer Curved Road 1 (Upper Road: from waistBot right through vUout up-right to armTR) ---
    let armDiagAvail = max(10.0, (armTRCorner.start - vUout).length * 0.96)
    let uOutBend = buildCornerBeziers(
        vertex: vUout,
        dirIn: Vec2(x: -1, y: 0),       // from vUout left along y = waistBot
        dirOut: uUp,                    // from vUout up-right toward ptArmTR
        radius: rOutBend,
        smoothness: sm,
        availIn: max(200.0, vUout.x + 600.0),
        availOut: armDiagAvail
    )
    var upOuterChain: [CubicSeg] = []
    let upHorizFarLeft = Vec2(x: min(sv - 100.0, uOutBend.start.x - 400.0), y: waistBot)
    upOuterChain.append(.line(upHorizFarLeft, uOutBend.start))
    upOuterChain.append(contentsOf: uOutBend.segments)
    if (armTRCorner.start - uOutBend.end).length > 1e-3 {
        upOuterChain.append(.line(uOutBend.end, armTRCorner.start))
    }

    // --- Intersect Road 2 outer & Road 1 outer to get exact union V-notch! ---
    var unionRightChain: [CubicSeg] = []
    if let hit = findRightmostIntersection(chainA: dnOuterChain, chainB: upOuterChain) {
        var pre = trimChainPrefix(dnOuterChain, segIndex: hit.segIndexA, t: hit.tA)
        var post = trimChainSuffix(upOuterChain, segIndex: hit.segIndexB, t: hit.tB)

        if notchR > 0.5, let lastPre = pre.last, let firstPost = post.first {
            // Compute local notch angle at Q to determine tangent setback distance
            let tanIn = lastPre.tangent(1.0)     // arriving at Q
            let tanOut = firstPost.tangent(0.0)  // leaving Q
            let dBack = Vec2(x: -tanIn.x, y: -tanIn.y)
            let cosN = max(-1.0, min(1.0, Vec2.dot(dBack, tanOut)))
            let thetaN = acos(cosN)
            if thetaN > 0.08 && thetaN < .pi - 0.08 {
                let tSet = notchR / tan(thetaN * 0.5)
                let preLen = pre.reduce(0.0) { $0 + $1.approxLength() }
                let postLen = post.reduce(0.0) { $0 + $1.approxLength() }
                let safeSet = min(tSet, preLen * 0.42, postLen * 0.42)
                if safeSet > 0.5 {
                    pre = trimEndByDistance(pre, distance: safeSet)
                    post = trimStartByDistance(post, distance: safeSet)
                    if let pStart = pre.last?.p3, let pEnd = post.first?.p0,
                       let tStart = pre.last?.tangent(1.0), let tEnd = post.first?.tangent(0.0) {
                        let alphaN = .pi - thetaN
                        let kN = (4.0 / 3.0) * tan(alphaN * 0.25) * tan(thetaN * 0.5)
                        let hDist = safeSet * kN
                        let c1 = pStart + tStart * hDist
                        let c2 = pEnd - tEnd * hDist
                        unionRightChain.append(contentsOf: pre)
                        unionRightChain.append(CubicSeg(p0: pStart, c1: c1, c2: c2, p3: pEnd))
                        unionRightChain.append(contentsOf: post)
                    } else {
                        unionRightChain.append(contentsOf: pre)
                        unionRightChain.append(contentsOf: post)
                    }
                } else {
                    unionRightChain.append(contentsOf: pre)
                    unionRightChain.append(contentsOf: post)
                }
            } else {
                unionRightChain.append(contentsOf: pre)
                unionRightChain.append(contentsOf: post)
            }
        } else {
            unionRightChain.append(contentsOf: pre)
            unionRightChain.append(contentsOf: post)
        }
    } else {
        unionRightChain.append(.line(legBRCorner.end, armTRCorner.start))
    }

    // --- Assemble single closed CCW contour ---
    var ops: [PathOp] = []
    var hasStarted = false

    func emitCorner(
        _ v: Vec2,
        dIn: Vec2,
        dOut: Vec2,
        radius: Double,
        smoothness: Double,
        availIn: Double,
        availOut: Double
    ) {
        let res = buildCornerBeziers(
            vertex: v,
            dirIn: dIn,
            dirOut: dOut,
            radius: radius,
            smoothness: smoothness,
            availIn: availIn,
            availOut: availOut
        )
        if res.segments.isEmpty {
            if !hasStarted {
                ops.append(.move(v))
                hasStarted = true
            } else {
                ops.append(.line(v))
            }
        } else {
            appendCubicSegments(res.segments, to: &ops, hasStarted: &hasStarted)
        }
    }

    let stemHalfW = sv * 0.48
    let stemBotH = max(10.0, (waistBot - y0) * 0.45)
    let stemTopH = max(10.0, (yAsc - waistTop) * 0.45)

    // 1. Stem bottom-left & bottom-right
    emitCorner(Vec2(x: 0, y: y0), dIn: Vec2(x: 0, y: 1), dOut: Vec2(x: 1, y: 0), radius: gR, smoothness: gS, availIn: (yAsc - y0) * 0.45, availOut: stemHalfW)
    emitCorner(Vec2(x: sv, y: y0), dIn: Vec2(x: -1, y: 0), dOut: Vec2(x: 0, y: 1), radius: gR, smoothness: gS, availIn: stemHalfW, availOut: stemBotH)

    // 2. Lower road inner boundary L_in (stem -> waistBot -> bend down-right -> legBL)
    let legBLCorner = buildCornerBeziers(
        vertex: ptLegBL,
        dirIn: Vec2(x: -uDn.x, y: -uDn.y),
        dirOut: Vec2(x: 1, y: 0),
        radius: gR,
        smoothness: gS,
        availIn: max(10.0, (ptLegBL - vLin).length * 0.35),
        availOut: legBotAvail
    )
    if vLin.x > sv + 6.0 {
        let bridgeLenDn = vLin.x - sv
        let stemFilletDn = min(stemR, bridgeLenDn * 0.32, stemBotH)
        let bendHorizAvailDn = max(1.0, bridgeLenDn - stemFilletDn)
        let bendDiagAvailDn = max(1.0, (legBLCorner.start - vLin).length * 0.96)
        emitCorner(Vec2(x: sv, y: waistBot), dIn: Vec2(x: 0, y: -1), dOut: Vec2(x: 1, y: 0), radius: stemFilletDn, smoothness: 0.0, availIn: stemBotH, availOut: bridgeLenDn * 0.35)
        emitCorner(vLin, dIn: Vec2(x: -1, y: 0), dOut: uDn, radius: rInBend, smoothness: sm, availIn: bendHorizAvailDn, availOut: bendDiagAvailDn)
    } else {
        let yHit = max(y0 + 15.0, min(waistMid, y0 + (legLeftBotX - sv) / max(0.08, mDn)))
        let vHit = Vec2(x: sv, y: yHit)
        emitCorner(vHit, dIn: Vec2(x: 0, y: -1), dOut: uDn, radius: rInBend, smoothness: sm, availIn: max(5.0, (yHit - y0) * 0.45), availOut: max(5.0, (legBLCorner.start - vHit).length * 0.9))
    }

    // 3. Lower leg bottom terminal (legBL -> legBR)
    if legBLCorner.segments.isEmpty {
        ops.append(.line(ptLegBL))
    } else {
        appendCubicSegments(legBLCorner.segments, to: &ops, hasStarted: &hasStarted)
    }
    if legBRCorner.segments.isEmpty {
        ops.append(.line(ptLegBR))
    } else {
        appendCubicSegments(legBRCorner.segments, to: &ops, hasStarted: &hasStarted)
    }

    // 4. Right side: exact union of Lower Road outer & Upper Road outer!
    appendCubicSegments(unionRightChain, to: &ops, hasStarted: &hasStarted)

    // 5. Upper arm top terminal (armTR -> armTL)
    if armTRCorner.segments.isEmpty {
        ops.append(.line(ptArmTR))
    } else {
        appendCubicSegments(armTRCorner.segments, to: &ops, hasStarted: &hasStarted)
    }
    let armTLCorner = buildCornerBeziers(
        vertex: ptArmTL,
        dirIn: Vec2(x: 1, y: 0),
        dirOut: Vec2(x: -uUp.x, y: -uUp.y),
        radius: gR,
        smoothness: gS,
        availIn: armTopAvail,
        availOut: max(10.0, (ptArmTL - vUin).length * 0.35)
    )
    if armTLCorner.segments.isEmpty {
        ops.append(.line(ptArmTL))
    } else {
        appendCubicSegments(armTLCorner.segments, to: &ops, hasStarted: &hasStarted)
    }

    // 6. Upper road inner boundary U_in (armTL -> bend to horizontal -> waistTop -> stem)
    if vUin.x > sv + 6.0 {
        let bridgeLenUp = vUin.x - sv
        let stemFilletUp = min(stemR, bridgeLenUp * 0.32, stemTopH)
        let bendHorizAvailUp = max(1.0, bridgeLenUp - stemFilletUp)
        let bendDiagAvailUp = max(1.0, (armTLCorner.end - vUin).length * 0.96)
        emitCorner(vUin, dIn: uUp, dOut: Vec2(x: -1, y: 0), radius: rInBend, smoothness: sm, availIn: bendDiagAvailUp, availOut: bendHorizAvailUp)
        emitCorner(Vec2(x: sv, y: waistTop), dIn: Vec2(x: 1, y: 0), dOut: Vec2(x: 0, y: 1), radius: stemFilletUp, smoothness: 0.0, availIn: bridgeLenUp * 0.35, availOut: stemTopH)
    } else {
        let yHit = min(yArmTop - 15.0, max(waistMid, yArmTop - (armLeftTopX - sv) / max(0.08, mUp)))
        let vHit = Vec2(x: sv, y: yHit)
        emitCorner(vHit, dIn: uUp, dOut: Vec2(x: 0, y: 1), radius: rInBend, smoothness: sm, availIn: max(5.0, (armTLCorner.end - vHit).length * 0.9), availOut: max(5.0, (yAsc - yHit) * 0.45))
    }

    // 7. Stem top-right & top-left
    emitCorner(Vec2(x: sv, y: yAsc), dIn: Vec2(x: 0, y: -1), dOut: Vec2(x: -1, y: 0), radius: gR, smoothness: gS, availIn: stemTopH, availOut: stemHalfW)
    emitCorner(Vec2(x: 0, y: yAsc), dIn: Vec2(x: 1, y: 0), dOut: Vec2(x: 0, y: -1), radius: gR, smoothness: gS, availIn: stemHalfW, availOut: (yAsc - y0) * 0.45)

    ops.append(.close)
    return (totalW, [ops])
}

func buildGlyphR(spec: WordmarkSpec) -> (width: Double, contours: [[PathOp]]) {
    let sv = max(20.0, spec.stroke.verticalWidth)
    let sh = spec.stroke.horizontalWidth
    let y0 = spec.metrics.lowerBaseline
    let h = max(sh * 1.6, spec.metrics.xHeight)
    let y1 = y0 + h
    let w = max(spec.widths.r, sv * 1.35)

    let gR = spec.corners.glyphCornerRadius
    let gS = spec.corners.effectiveGlyphSmoothness
    let sR = spec.corners.strokeOuterRadius
    let sm = spec.corners.cornerSmoothness
    let rInnerR = spec.corners.strokeInnerRadius * spec.anatomy.rInnerRadiusScale

    let verts: [CornerVertex] = [
        CornerVertex(point: Vec2(x: 0, y: y0), radius: gR, smoothness: gS),
        CornerVertex(point: Vec2(x: sv, y: y0), radius: gR, smoothness: gS),
        CornerVertex(point: Vec2(x: sv, y: y1 - sh), radius: rInnerR, smoothness: sm),
        CornerVertex(point: Vec2(x: w, y: y1 - sh), radius: gR, smoothness: gS),
        CornerVertex(point: Vec2(x: w, y: y1), radius: gR, smoothness: gS),
        CornerVertex(point: Vec2(x: 0, y: y1), radius: sR, smoothness: sm),
    ]

    return (w, [buildFilletedContour(verts)])
}

func buildGlyphO(spec: WordmarkSpec) -> (width: Double, contours: [[PathOp]]) {
    let sv = max(20.0, spec.stroke.verticalWidth)
    let sh = spec.stroke.horizontalWidth
    let ov = spec.metrics.overshoot
    let y0 = spec.metrics.lowerBaseline - ov
    let y1 = spec.metrics.lowerBaseline + max(sh * 2.15, spec.metrics.xHeight) + ov
    let w = max(spec.widths.o, sv * 2.15)

    let sR = spec.corners.strokeOuterRadius
    let iR = spec.corners.strokeInnerRadius
    let sm = spec.corners.cornerSmoothness

    let outerVerts: [CornerVertex] = [
        CornerVertex(point: Vec2(x: 0, y: y0), radius: sR, smoothness: sm),
        CornerVertex(point: Vec2(x: w, y: y0), radius: sR, smoothness: sm),
        CornerVertex(point: Vec2(x: w, y: y1), radius: sR, smoothness: sm),
        CornerVertex(point: Vec2(x: 0, y: y1), radius: sR, smoothness: sm),
    ]
    var contours: [[PathOp]] = [buildFilletedContour(outerVerts)]

    let ix0 = sv
    let ix1 = w - sv
    let iy0 = y0 + sh
    let iy1 = y1 - sh
    if ix1 > ix0 + 4.0 && iy1 > iy0 + 4.0 {
        let innerVerts: [CornerVertex] = [
            CornerVertex(point: Vec2(x: ix0, y: iy0), radius: iR, smoothness: sm),
            CornerVertex(point: Vec2(x: ix0, y: iy1), radius: iR, smoothness: sm),
            CornerVertex(point: Vec2(x: ix1, y: iy1), radius: iR, smoothness: sm),
            CornerVertex(point: Vec2(x: ix1, y: iy0), radius: iR, smoothness: sm),
        ]
        contours.append(buildFilletedContour(innerVerts))
    }

    return (w, contours)
}

func buildGlyphAIBadge(spec: WordmarkSpec) -> (width: Double, contours: [[PathOp]]) {
    let b = spec.aiBadge
    let capH = max(200.0, spec.metrics.capHeight)
    let badgeH = max(200.0, capH * b.heightRatio)
    let badgeW = max(500.0, b.width)
    let centerY = spec.metrics.capBaseline + capH * 0.5 + b.offsetY
    let y0 = centerY - badgeH * 0.5
    let y1 = centerY + badgeH * 0.5

    let sm = spec.corners.cornerSmoothness
    let gS = spec.corners.effectiveGlyphSmoothness
    let outerR = max(0.0, b.cornerRadius)

    // 1. Outer badge box (CCW -> +1 nonzero winding)
    let outerVerts: [CornerVertex] = [
        CornerVertex(point: Vec2(x: 0, y: y0), radius: outerR, smoothness: sm),
        CornerVertex(point: Vec2(x: badgeW, y: y0), radius: outerR, smoothness: sm),
        CornerVertex(point: Vec2(x: badgeW, y: y1), radius: outerR, smoothness: sm),
        CornerVertex(point: Vec2(x: 0, y: y1), radius: outerR, smoothness: sm),
    ]
    var contours: [[PathOp]] = [buildFilletedContour(outerVerts)]

    // 2. Cutout letters "A" & "I" (centered inside badge, inheriting slant, stroke ratio & corner style)
    let hAI = max(100.0, badgeH * max(0.30, min(0.92, b.textHeightRatio)))
    let sV = max(24.0, spec.stroke.verticalWidth * max(0.25, min(1.0, b.textStrokeScale)))
    let sH = max(20.0, sV * spec.stroke.horizontalRatio * max(0.45, min(1.80, b.aCrossbarThicknessScale)))

    let termR = max(0.0, spec.corners.glyphCornerRadius * max(0.0, b.textCornerScale))
    let apexR = max(0.0, b.aApexCornerRadius)
    let archInnerR = max(0.0, b.aArchInnerRadius)
    let counterBotR = max(0.0, b.aCounterBottomRadius)
    let counterPeakR = max(0.0, b.aCounterPeakRadius)

    let wI = max(24.0, sV * max(0.5, b.iWidthScale))
    let wA = max(sV * 2.6, b.aWidth)
    let totalTextW = wA + b.aiGap + wI

    let textX0 = (badgeW - totalTextW) * 0.5 + b.textOffsetX
    let textY0 = y0 + (badgeH - hAI) * 0.5 + b.textOffsetY

    // --- Letter A (outer CW -> -1 cutout; inner counter CCW -> +1 island) ---
    let apexW = max(sV * 0.85, min(wA * 0.55, sV * max(0.75, b.aApexWidthScale)))
    let apexX0 = (wA - apexW) * 0.5
    let apexX1 = wA - apexX0

    let legSlope = max(0.05, apexX0 / hAI)
    let legHorizW = min(wA * 0.42, sV * hypot(1.0, legSlope))

    let barCenter = hAI * max(0.14, min(0.62, b.aCrossbarRatio))
    let barBot = max(14.0, min(hAI - sH - 20.0, barCenter - sH * 0.5))
    let barTop = min(hAI - 20.0, barBot + sH)

    // Left inner leg x(dy) = legHorizW + dy * legSlope
    // Right inner leg x(dy) = (wA - legHorizW) - dy * legSlope
    let xLAtBarBot = legHorizW + barBot * legSlope
    let xRAtBarBot = (wA - legHorizW) - barBot * legSlope
    let xLAtBarTop = legHorizW + barTop * legSlope
    let xRAtBarTop = (wA - legHorizW) - barTop * legSlope

    func ptA(_ lx: Double, _ ly: Double) -> Vec2 {
        Vec2(x: textX0 + lx, y: textY0 + ly)
    }

    if xRAtBarBot > xLAtBarBot + 6.0 {
        // Standard A outer contour (CW in +Y up)
        let aOuterVerts: [CornerVertex] = [
            CornerVertex(point: ptA(0, 0), radius: termR, smoothness: gS),
            CornerVertex(point: ptA(apexX0, hAI), radius: apexR, smoothness: sm),
            CornerVertex(point: ptA(apexX1, hAI), radius: apexR, smoothness: sm),
            CornerVertex(point: ptA(wA, 0), radius: termR, smoothness: gS),
            CornerVertex(point: ptA(wA - legHorizW, 0), radius: termR, smoothness: gS),
            CornerVertex(point: ptA(xRAtBarBot, barBot), radius: archInnerR, smoothness: sm),
            CornerVertex(point: ptA(xLAtBarBot, barBot), radius: archInnerR, smoothness: sm),
            CornerVertex(point: ptA(legHorizW, 0), radius: termR, smoothness: gS),
        ]
        contours.append(buildFilletedContour(aOuterVerts))
    } else {
        // Fallback solid A silhouette if bar fills the arch
        let aOuterVerts: [CornerVertex] = [
            CornerVertex(point: ptA(0, 0), radius: termR, smoothness: gS),
            CornerVertex(point: ptA(apexX0, hAI), radius: apexR, smoothness: sm),
            CornerVertex(point: ptA(apexX1, hAI), radius: apexR, smoothness: sm),
            CornerVertex(point: ptA(wA, 0), radius: termR, smoothness: gS),
        ]
        contours.append(buildFilletedContour(aOuterVerts))
    }

    // Inner triangular counter of A (CCW in +Y up -> restores solid fill!)
    let yPeak = (wA * 0.5 - legHorizW) / legSlope
    let safePeak = min(yPeak, hAI - sH * 0.72)
    if safePeak > barTop + 16.0 && xRAtBarTop > xLAtBarTop + 12.0 {
        let aCounterVerts: [CornerVertex] = [
            CornerVertex(point: ptA(xLAtBarTop, barTop), radius: counterBotR, smoothness: sm),
            CornerVertex(point: ptA(xRAtBarTop, barTop), radius: counterBotR, smoothness: sm),
            CornerVertex(point: ptA(wA * 0.5, safePeak), radius: counterPeakR, smoothness: sm),
        ]
        contours.append(buildFilletedContour(aCounterVerts))
    }

    // --- Letter I (CW in +Y up -> -1 cutout) ---
    let iX0 = textX0 + wA + b.aiGap
    let iX1 = iX0 + wI
    let iH = max(60.0, hAI + b.iHeightDelta)
    let iY0 = textY0 + (hAI - iH) * 0.5 + b.iOffsetY
    let iY1 = iY0 + iH
    let iTermR = max(0.0, termR * max(0.0, b.iCornerScale))
    let iVerts: [CornerVertex] = [
        CornerVertex(point: Vec2(x: iX0, y: iY0), radius: iTermR, smoothness: gS),
        CornerVertex(point: Vec2(x: iX0, y: iY1), radius: iTermR, smoothness: gS),
        CornerVertex(point: Vec2(x: iX1, y: iY1), radius: iTermR, smoothness: gS),
        CornerVertex(point: Vec2(x: iX1, y: iY0), radius: iTermR, smoothness: gS),
    ]
    contours.append(buildFilletedContour(iVerts))

    return (badgeW, contours)
}

func buildWordmark(spec: WordmarkSpec, includeAIBadge: Bool = false) -> BuiltWordmark {
    let slantRad = spec.slantDeg * .pi / 180.0
    let slantTan = tan(slantRad)

    let rawP = buildGlyphP(spec: spec)
    let rawI = buildGlyphI(spec: spec)
    let rawK = buildGlyphK(spec: spec)
    let rawR = buildGlyphR(spec: spec)
    let rawO = buildGlyphO(spec: spec)

    let tr = spec.spacing.tracking
    let xP = 0.0
    let xI = xP + rawP.width + tr + spec.spacing.kernPI
    let xK = xI + rawI.width + tr + spec.spacing.kernIK
    let xR = xK + rawK.width + tr + spec.spacing.kernKR
    let xO = xR + rawR.width + tr + spec.spacing.kernRO

    var items: [(String, String, Double, Double, [[PathOp]])] = [
        ("glyph-P", "P", xP, rawP.width, rawP.contours),
        ("glyph-i", "i", xI, rawI.width, rawI.contours),
        ("glyph-k", "k", xK, rawK.width, rawK.contours),
        ("glyph-r", "r", xR, rawR.width, rawR.contours),
        ("glyph-o", "o", xO, rawO.width, rawO.contours),
    ]

    if includeAIBadge {
        let rawAI = buildGlyphAIBadge(spec: spec)
        let xAI = xO + rawO.width + spec.aiBadge.gap
        items.append(("glyph-ai-badge", "AI", xAI, rawAI.width, rawAI.contours))
    }

    var glyphs: [GlyphLayout] = []
    var minX = Double.greatestFiniteMagnitude
    var maxX = -Double.greatestFiniteMagnitude
    var minY = Double.greatestFiniteMagnitude
    var maxY = -Double.greatestFiniteMagnitude

    func expand(_ p: Vec2) {
        if p.x < minX { minX = p.x }
        if p.x > maxX { maxX = p.x }
        if p.y < minY { minY = p.y }
        if p.y > maxY { maxY = p.y }
    }

    func expandCubic(_ p0: Vec2, _ c1: Vec2, _ c2: Vec2, _ p3: Vec2) {
        for step in 0...16 {
            let t = Double(step) / 16.0
            let mt = 1.0 - t
            let pt = p0 * (mt * mt * mt)
                + c1 * (3.0 * mt * mt * t)
                + c2 * (3.0 * mt * t * t)
                + p3 * (t * t * t)
            expand(pt)
        }
    }

    for (id, label, ux, uw, rawContours) in items {
        let txContours = rawContours.map { transformContour($0, offsetX: ux, slantTan: slantTan) }
        for contour in txContours {
            var cur = Vec2(x: 0, y: 0)
            for op in contour {
                switch op {
                case .move(let p):
                    expand(p)
                    cur = p
                case .line(let p):
                    expand(p)
                    cur = p
                case .cubic(let c1, let c2, let p):
                    expandCubic(cur, c1, c2, p)
                    cur = p
                case .close:
                    break
                }
            }
        }
        glyphs.append(GlyphLayout(id: id, label: label, uprightX: ux, uprightWidth: uw, contours: txContours))
    }

    if minX > maxX {
        minX = 0; maxX = 1000; minY = 0; maxY = 1000
    }

    return BuiltWordmark(
        glyphs: glyphs,
        minX: minX,
        maxX: maxX,
        minY: minY,
        maxY: maxY,
        slantTan: slantTan
    )
}

// MARK: - SVG & CoreGraphics Rendering

func rgbaToHex(_ rgba: [Double]) -> String {
    let r = max(0, min(255, Int((rgba.count > 0 ? rgba[0] : 0.0) * 255.0 + 0.5)))
    let g = max(0, min(255, Int((rgba.count > 1 ? rgba[1] : 0.0) * 255.0 + 0.5)))
    let b = max(0, min(255, Int((rgba.count > 2 ? rgba[2] : 0.0) * 255.0 + 0.5)))
    return String(format: "#%02X%02X%02X", r, g, b)
}

func fmt(_ v: Double) -> String {
    let rounded = (v * 100.0).rounded() / 100.0
    if abs(rounded - rounded.rounded()) < 1e-6 {
        return String(format: "%.0f", rounded)
    }
    return String(format: "%.2f", rounded)
}

func generateSVG(spec: WordmarkSpec, includeAIBadge: Bool = false, forceCurrentColor: Bool = false) -> String {
    let built = buildWordmark(spec: spec, includeAIBadge: includeAIBadge)
    let pad = max(0.0, spec.export.padding)
    let vbW = built.width + pad * 2.0
    let vbH = built.height + pad * 2.0
    let originX = built.minX - pad
    let topY = built.maxY + pad

    func svgPt(_ p: Vec2) -> (Double, Double) {
        (p.x - originX, topY - p.y)
    }

    let fillAttr: String
    if forceCurrentColor || spec.export.useCurrentColorInSVG {
        fillAttr = "currentColor"
    } else {
        fillAttr = rgbaToHex(spec.export.fillColor)
    }

    let alpha = spec.export.fillColor.count >= 4 ? spec.export.fillColor[3] : 1.0
    let opacityAttr = (!forceCurrentColor && !spec.export.useCurrentColorInSVG && alpha < 0.999)
        ? String(format: " fill-opacity=\"%.3f\"", alpha)
        : ""

    let groupId = includeAIBadge ? "pikro-ai-wordmark" : "pikro-wordmark"
    var lines: [String] = []
    lines.append("<?xml version=\"1.0\" encoding=\"UTF-8\"?>")
    lines.append("<svg xmlns=\"http://www.w3.org/2000/svg\" viewBox=\"0 0 \(fmt(vbW)) \(fmt(vbH))\" width=\"\(fmt(vbW))\" height=\"\(fmt(vbH))\">")
    lines.append("  <g id=\"\(groupId)\" fill=\"\(fillAttr)\"\(opacityAttr) fill-rule=\"nonzero\">")

    for glyph in built.glyphs {
        var dParts: [String] = []
        for contour in glyph.contours {
            for op in contour {
                switch op {
                case .move(let p):
                    let (x, y) = svgPt(p)
                    dParts.append("M \(fmt(x)) \(fmt(y))")
                case .line(let p):
                    let (x, y) = svgPt(p)
                    dParts.append("L \(fmt(x)) \(fmt(y))")
                case .cubic(let c1, let c2, let p):
                    let (x1, y1) = svgPt(c1)
                    let (x2, y2) = svgPt(c2)
                    let (x, y) = svgPt(p)
                    dParts.append("C \(fmt(x1)) \(fmt(y1)) \(fmt(x2)) \(fmt(y2)) \(fmt(x)) \(fmt(y))")
                case .close:
                    dParts.append("Z")
                }
            }
        }
        lines.append("    <path id=\"\(glyph.id)\" d=\"\(dParts.joined(separator: " "))\"/>")
    }

    lines.append("  </g>")
    lines.append("</svg>")
    lines.append("")
    return lines.joined(separator: "\n")
}

func makeCGPath(built: BuiltWordmark, transform: (Vec2) -> CGPoint) -> CGPath {
    let path = CGMutablePath()
    for glyph in built.glyphs {
        for contour in glyph.contours {
            for op in contour {
                switch op {
                case .move(let p):
                    path.move(to: transform(p))
                case .line(let p):
                    path.addLine(to: transform(p))
                case .cubic(let c1, let c2, let p):
                    path.addCurve(to: transform(p), control1: transform(c1), control2: transform(c2))
                case .close:
                    path.closeSubpath()
                }
            }
        }
    }
    return path
}

func renderWordmarkPNG(
    spec: WordmarkSpec,
    includeAIBadge: Bool = false,
    targetHeightPx: Int,
    backgroundColor: CGColor? = nil
) throws -> CGImage {
    let built = buildWordmark(spec: spec, includeAIBadge: includeAIBadge)
    let pad = max(0.0, spec.export.padding)
    let vbW = built.width + pad * 2.0
    let vbH = built.height + pad * 2.0
    let hPx = max(32, targetHeightPx)
    let wPx = max(32, Int((Double(hPx) * (vbW / vbH)).rounded()))
    let scale = Double(hPx) / vbH
    let originX = built.minX - pad
    let bottomY = built.minY - pad

    let cs = CGColorSpace(name: CGColorSpace.sRGB)!
    guard let ctx = CGContext(
        data: nil,
        width: wPx,
        height: hPx,
        bitsPerComponent: 8,
        bytesPerRow: 0,
        space: cs,
        bitmapInfo: CGImageAlphaInfo.premultipliedLast.rawValue
    ) else {
        throw NSError(domain: "PikroWordmark", code: 1, userInfo: [NSLocalizedDescriptionKey: "无法创建位图上下文"])
    }

    ctx.setAllowsAntialiasing(true)
    ctx.setShouldAntialias(true)
    ctx.interpolationQuality = .high

    if let bg = backgroundColor {
        ctx.setFillColor(bg)
        ctx.fill(CGRect(x: 0, y: 0, width: wPx, height: hPx))
    }

    let path = makeCGPath(built: built) { p in
        CGPoint(x: (p.x - originX) * scale, y: (p.y - bottomY) * scale)
    }

    let c = spec.export.fillColor
    let fillCG = CGColor(
        colorSpace: cs,
        components: [
            CGFloat(c.count > 0 ? c[0] : 0.0),
            CGFloat(c.count > 1 ? c[1] : 0.0),
            CGFloat(c.count > 2 ? c[2] : 0.0),
            CGFloat(c.count > 3 ? c[3] : 1.0),
        ]
    )!
    ctx.setFillColor(fillCG)
    ctx.addPath(path)
    ctx.fillPath(using: .winding)

    guard let cgImage = ctx.makeImage() else {
        throw NSError(domain: "PikroWordmark", code: 2, userInfo: [NSLocalizedDescriptionKey: "无法生成 PNG 图像"])
    }
    return cgImage
}

func savePNG(_ image: CGImage, to url: URL) throws {
    try FileManager.default.createDirectory(at: url.deletingLastPathComponent(), withIntermediateDirectories: true)
    guard let dest = CGImageDestinationCreateWithURL(url as CFURL, UTType.png.identifier as CFString, 1, nil) else {
        throw NSError(domain: "PikroWordmark", code: 3, userInfo: [NSLocalizedDescriptionKey: "无法创建 PNG 写入器"])
    }
    CGImageDestinationAddImage(dest, image, nil)
    if !CGImageDestinationFinalize(dest) {
        throw NSError(domain: "PikroWordmark", code: 4, userInfo: [NSLocalizedDescriptionKey: "写入 PNG 失败"])
    }
}

// MARK: - Color Helper

enum ColorRGBAHelper {
    static func toColor(_ rgba: [Double]) -> Color {
        let r = rgba.count > 0 ? rgba[0] : 0.0
        let g = rgba.count > 1 ? rgba[1] : 0.0
        let b = rgba.count > 2 ? rgba[2] : 0.0
        let a = rgba.count > 3 ? rgba[3] : 1.0
        return Color(.sRGB, red: r, green: g, blue: b, opacity: a)
    }

    static func updateRGB(_ color: Color, into rgba: inout [Double]) {
        let ns = NSColor(color).usingColorSpace(.sRGB) ?? NSColor.black
        let alpha = rgba.count >= 4 ? rgba[3] : 1.0
        rgba = [Double(ns.redComponent), Double(ns.greenComponent), Double(ns.blueComponent), alpha]
    }
}

// MARK: - Studio Model & UI Types

enum StageBackground: String, CaseIterable, Identifiable {
    case pureWhite
    case lightGray
    case darkGray
    case pureBlack

    var id: String { rawValue }

    var swatchColor: Color {
        switch self {
        case .pureWhite: return Color.white
        case .lightGray: return Color(white: 0.90)
        case .darkGray: return Color(white: 0.16)
        case .pureBlack: return Color.black
        }
    }

    var isDark: Bool {
        self == .darkGray || self == .pureBlack
    }
}

enum WordmarkVariant: String, CaseIterable, Identifiable {
    case standard = "Pikro"
    case ai = "Pikro AI"

    var id: String { rawValue }
    var includeAIBadge: Bool { self == .ai }
    var defaultBaseName: String { self == .ai ? "pikro-ai-wordmark" : "pikro-wordmark" }
}

enum AnatomyTab: String, CaseIterable, Identifiable {
    case p = "P"
    case i = "i"
    case k = "k"
    case r = "r"
    case bigA = "A"
    case bigI = "I"

    var id: String { rawValue }

    static var standardCases: [AnatomyTab] { [.p, .i, .k, .r] }
    static var aiCases: [AnatomyTab] { [.p, .i, .k, .r, .bigA, .bigI] }
    var isAIOnly: Bool { self == .bigA || self == .bigI }
}

@MainActor
final class WordmarkStudioModel: ObservableObject {
    @Published var spec: WordmarkSpec {
        didSet {
            hasUnsavedChanges = (spec != savedSpec)
        }
    }
    @Published var savedSpec: WordmarkSpec
    @Published var hasUnsavedChanges: Bool = false

    @Published var variant: WordmarkVariant = .ai {
        didSet {
            if variant == .standard && anatomyTab.isAIOnly {
                anatomyTab = .k
            }
        }
    }
    @Published var stageBg: StageBackground = .pureWhite
    @Published var autoInvertInkOnDarkStage: Bool = true
    @Published var showGuides: Bool = true
    @Published var showWireframe: Bool = false
    @Published var showLockup: Bool = false
    @Published var zoomScale: Double = 1.0
    @Published var anatomyTab: AnatomyTab = .k

    @Published var referenceImage: NSImage? = nil
    @Published var showReference: Bool = false
    @Published var referenceOpacity: Double = 0.28
    @Published var referenceScale: Double = 1.0
    @Published var referenceOffsetX: Double = 0.0
    @Published var referenceOffsetY: Double = 0.0

    @Published var toastMessage: String? = nil
    @Published var errorMessage: String? = nil

    let configURL: URL
    let svgOutputURL: URL
    let aiSvgOutputURL: URL
    let appIconImage: NSImage?
    private var toastTask: Task<Void, Never>?

    init(spec: WordmarkSpec, configURL: URL, svgOutputURL: URL, aiSvgOutputURL: URL, initialVariant: WordmarkVariant = .ai) {
        self.spec = spec
        self.savedSpec = spec
        self.variant = initialVariant
        self.configURL = configURL
        self.svgOutputURL = svgOutputURL
        self.aiSvgOutputURL = aiSvgOutputURL
        self.appIconImage = NSImage(contentsOf: defaultAppIconPreviewURL)
    }

    var previewFillColor: Color {
        if autoInvertInkOnDarkStage && stageBg.isDark {
            let c = spec.export.fillColor
            let lum = (c.count > 0 ? c[0] : 0) * 0.299 + (c.count > 1 ? c[1] : 0) * 0.587 + (c.count > 2 ? c[2] : 0) * 0.114
            if lum < 0.25 {
                return .white
            }
        }
        return ColorRGBAHelper.toColor(spec.export.fillColor)
    }

    func saveAndGenerate() {
        do {
            try spec.save(to: configURL)
            let stdSvg = generateSVG(spec: spec, includeAIBadge: false)
            try FileManager.default.createDirectory(at: svgOutputURL.deletingLastPathComponent(), withIntermediateDirectories: true)
            try stdSvg.write(to: svgOutputURL, atomically: true, encoding: .utf8)

            let aiSvg = generateSVG(spec: spec, includeAIBadge: true)
            try FileManager.default.createDirectory(at: aiSvgOutputURL.deletingLastPathComponent(), withIntermediateDirectories: true)
            try aiSvg.write(to: aiSvgOutputURL, atomically: true, encoding: .utf8)

            savedSpec = spec
            hasUnsavedChanges = false
            errorMessage = nil
            showToast("已保存参数并生成标准版与 AI 版 SVG")
        } catch {
            errorMessage = error.localizedDescription
        }
    }

    func revertToSaved() {
        spec = savedSpec
        hasUnsavedChanges = false
        showToast("已恢复上次保存参数")
    }

    func resetToDefault() {
        spec = WordmarkSpec()
        showToast("已重置为默认基准参数")
    }

    func resetKerning() {
        spec.spacing.kernPI = 0
        spec.spacing.kernIK = 0
        spec.spacing.kernKR = 0
        spec.spacing.kernRO = 0
    }

    func exportSVGPanel() {
        let panel = NSSavePanel()
        panel.allowedContentTypes = [.svg]
        panel.nameFieldStringValue = "\(variant.defaultBaseName).svg"
        if panel.runModal() == .OK, let url = panel.url {
            do {
                let svg = generateSVG(spec: spec, includeAIBadge: variant.includeAIBadge)
                try svg.write(to: url, atomically: true, encoding: .utf8)
                showToast("已导出 \(url.lastPathComponent)")
            } catch {
                errorMessage = error.localizedDescription
            }
        }
    }

    func exportPNGPanel(heightPx: Int = 640) {
        let panel = NSSavePanel()
        panel.allowedContentTypes = [.png]
        panel.nameFieldStringValue = "\(variant.defaultBaseName)-\(heightPx)h.png"
        if panel.runModal() == .OK, let url = panel.url {
            do {
                let cg = try renderWordmarkPNG(spec: spec, includeAIBadge: variant.includeAIBadge, targetHeightPx: heightPx)
                try savePNG(cg, to: url)
                showToast("已导出 \(url.lastPathComponent)")
            } catch {
                errorMessage = error.localizedDescription
            }
        }
    }

    func pickReferenceImage() {
        let panel = NSOpenPanel()
        panel.allowedContentTypes = [.png, .jpeg, .tiff, .heic, .webP]
        panel.allowsMultipleSelection = false
        panel.canChooseDirectories = false
        if panel.runModal() == .OK, let url = panel.url {
            loadReferenceImage(url: url)
        }
    }

    func loadReferenceImage(url: URL) {
        guard let img = NSImage(contentsOf: url) else {
            errorMessage = "无法读取参考图"
            return
        }
        referenceImage = img
        showReference = true
        referenceScale = 1.0
        referenceOffsetX = 0.0
        referenceOffsetY = 0.0
        showToast("已载入参考图 \(url.lastPathComponent)")
    }

    func showToast(_ message: String) {
        toastTask?.cancel()
        toastMessage = message
        toastTask = Task {
            try? await Task.sleep(nanoseconds: 2_200_000_000)
            if !Task.isCancelled {
                toastMessage = nil
            }
        }
    }
}

// MARK: - Reusable Inspector Controls

struct InspectorSection<Content: View>: View {
    let title: String
    let trailing: String?
    @ViewBuilder let content: Content

    init(_ title: String, trailing: String? = nil, @ViewBuilder content: () -> Content) {
        self.title = title
        self.trailing = trailing
        self.content = content()
    }

    var body: some View {
        VStack(alignment: .leading, spacing: 8) {
            HStack {
                Text(title)
                    .font(.system(size: 11.5, weight: .semibold))
                    .foregroundStyle(.secondary)
                Spacer()
                if let trailing {
                    Text(trailing)
                        .font(.system(size: 11, weight: .medium).monospacedDigit())
                        .foregroundStyle(.tertiary)
                }
            }
            VStack(spacing: 8) {
                content
            }
        }
        .padding(11)
        .background(Color(nsColor: .controlBackgroundColor), in: RoundedRectangle(cornerRadius: 10, style: .continuous))
        .overlay(
            RoundedRectangle(cornerRadius: 10, style: .continuous)
                .strokeBorder(Color.primary.opacity(0.06), lineWidth: 1)
        )
    }
}

struct ParamSlider: View {
    let label: String
    @Binding var value: Double
    let range: ClosedRange<Double>
    let step: Double
    let format: String
    let suffix: String

    init(
        _ label: String,
        value: Binding<Double>,
        in range: ClosedRange<Double>,
        step: Double = 1.0,
        format: String = "%.0f",
        suffix: String = ""
    ) {
        self.label = label
        self._value = value
        self.range = range
        self.step = step
        self.format = format
        self.suffix = suffix
    }

    var body: some View {
        VStack(spacing: 3) {
            HStack {
                Text(label)
                    .font(.system(size: 11.5, weight: .medium))
                    .foregroundStyle(.primary.opacity(0.88))
                Spacer()
                Text(String(format: format, value) + suffix)
                    .font(.system(size: 11, weight: .medium).monospacedDigit())
                    .foregroundStyle(.secondary)
            }
            Slider(value: $value, in: range, step: step)
                .controlSize(.small)
        }
    }
}

// MARK: - Vector Canvas & Guides Overlay

struct WordmarkVectorCanvas: View {
    let spec: WordmarkSpec
    let includeAIBadge: Bool
    let fillColor: Color
    let showGuides: Bool
    let showWireframe: Bool
    let isDarkBg: Bool
    let zoomScale: Double

    var body: some View {
        Canvas { ctx, size in
            let built = buildWordmark(spec: spec, includeAIBadge: includeAIBadge)
            let pad = max(80.0, spec.export.padding + 40.0)
            let contentW = built.width + pad * 2.0
            let contentH = built.height + pad * 2.0

            let fitScale = min((size.width * 0.88) / contentW, (size.height * 0.72) / contentH)
            let scale = fitScale * zoomScale

            let centerWordX = (built.minX + built.maxX) * 0.5
            let centerWordY = (built.minY + built.maxY) * 0.5
            let viewCenterX = size.width * 0.5
            let viewCenterY = size.height * 0.5

            func toCanvas(_ p: Vec2) -> CGPoint {
                CGPoint(
                    x: viewCenterX + (p.x - centerWordX) * scale,
                    y: viewCenterY - (p.y - centerWordY) * scale
                )
            }

            if showGuides {
                drawGuides(ctx: &ctx, size: size, spec: spec, built: built, toCanvas: toCanvas, isDark: isDarkBg)
            }

            let cgPath = makeCGPath(built: built, transform: toCanvas)
            let swiftPath = Path(cgPath)

            if showWireframe {
                ctx.fill(swiftPath, with: .color(fillColor.opacity(0.10)), style: FillStyle(eoFill: false))
                ctx.stroke(swiftPath, with: .color(fillColor), style: StrokeStyle(lineWidth: 1.5, lineCap: .round, lineJoin: .round))
                drawAnchors(ctx: &ctx, built: built, toCanvas: toCanvas)
            } else {
                ctx.fill(swiftPath, with: .color(fillColor), style: FillStyle(eoFill: false))
            }
        }
    }

    private func drawGuides(
        ctx: inout GraphicsContext,
        size: CGSize,
        spec: WordmarkSpec,
        built: BuiltWordmark,
        toCanvas: (Vec2) -> CGPoint,
        isDark: Bool
    ) {
        let m = spec.metrics
        let guideLines: [(Double, String, Color, Bool)] = [
            (m.capBaseline + m.capHeight, "Cap \(Int(m.capBaseline + m.capHeight))", .blue, false),
            (m.lowerBaseline + m.ascenderHeight, "Asc \(Int(m.lowerBaseline + m.ascenderHeight))", .purple, true),
            (m.lowerBaseline + m.xHeight, "x-H \(Int(m.lowerBaseline + m.xHeight))", .teal, false),
            (m.capBaseline, "Cap Base \(Int(m.capBaseline))", .orange, false),
            (m.lowerBaseline, "Low Base \(Int(m.lowerBaseline))", .pink, true),
        ]

        var drawnYs: [Double] = []
        for (yVal, label, color, dashed) in guideLines {
            let cy = toCanvas(Vec2(x: 0, y: yVal)).y
            let overlapCount = drawnYs.filter { abs($0 - cy) < 12 }.count
            drawnYs.append(cy)

            var linePath = Path()
            linePath.move(to: CGPoint(x: 16, y: cy))
            linePath.addLine(to: CGPoint(x: size.width - 16, y: cy))
            let strokeStyle = dashed
                ? StrokeStyle(lineWidth: 1, dash: [5, 4])
                : StrokeStyle(lineWidth: 1)
            ctx.stroke(linePath, with: .color(color.opacity(isDark ? 0.55 : 0.42)), style: strokeStyle)

            let text = Text(label)
                .font(.system(size: 10, weight: .medium).monospacedDigit())
                .foregroundColor(color.opacity(isDark ? 0.88 : 0.78))
            let xPos: CGFloat = overlapCount == 0 ? 22 : size.width - 84
            ctx.draw(text, at: CGPoint(x: xPos, y: cy - 8), anchor: .leading)
        }

        let yBot = min(m.capBaseline, m.lowerBaseline) - 60
        let yTop = max(m.capBaseline + m.capHeight, m.lowerBaseline + m.ascenderHeight) + 60
        let slantTan = built.slantTan
        let boxColor = isDark ? Color.white.opacity(0.16) : Color.black.opacity(0.12)
        let dimColor = isDark ? Color.white.opacity(0.55) : Color.black.opacity(0.45)

        for (idx, g) in built.glyphs.enumerated() {
            let x0 = g.uprightX
            let x1 = g.uprightX + g.uprightWidth

            for edgeX in [x0, x1] {
                var p = Path()
                p.move(to: toCanvas(shearPoint(Vec2(x: edgeX, y: yBot), slantTan: slantTan)))
                p.addLine(to: toCanvas(shearPoint(Vec2(x: edgeX, y: yTop), slantTan: slantTan)))
                ctx.stroke(p, with: .color(boxColor), style: StrokeStyle(lineWidth: 0.8, dash: [3, 3]))
            }

            let midX = (x0 + x1) * 0.5
            let labelPt = toCanvas(shearPoint(Vec2(x: midX, y: yBot - 18), slantTan: slantTan))
            let wText = Text("\(g.label) \(Int(g.uprightWidth.rounded()))")
                .font(.system(size: 10, weight: .medium).monospacedDigit())
                .foregroundColor(dimColor)
            ctx.draw(wText, at: labelPt, anchor: .center)

            if idx + 1 < built.glyphs.count {
                let nextG = built.glyphs[idx + 1]
                let gap = nextG.uprightX - x1
                let gapMidX = (x1 + nextG.uprightX) * 0.5
                let gapPt = toCanvas(shearPoint(Vec2(x: gapMidX, y: yTop + 18), slantTan: slantTan))
                let gapColor: Color = gap < 0 ? .red.opacity(0.85) : .accentColor.opacity(0.82)
                let gText = Text("\(Int(gap.rounded()))")
                    .font(.system(size: 9.5, weight: .semibold).monospacedDigit())
                    .foregroundColor(gapColor)
                ctx.draw(gText, at: gapPt, anchor: .center)
            }
        }
    }

    private func drawAnchors(
        ctx: inout GraphicsContext,
        built: BuiltWordmark,
        toCanvas: (Vec2) -> CGPoint
    ) {
        let dotR: CGFloat = 2.4
        for glyph in built.glyphs {
            for contour in glyph.contours {
                for op in contour {
                    switch op {
                    case .move(let p), .line(let p):
                        let pt = toCanvas(p)
                        let rect = CGRect(x: pt.x - dotR, y: pt.y - dotR, width: dotR * 2, height: dotR * 2)
                        ctx.fill(Path(ellipseIn: rect), with: .color(.accentColor))
                    case .cubic(let c1, let c2, let p):
                        let pt = toCanvas(p)
                        let p1 = toCanvas(c1)
                        let p2 = toCanvas(c2)
                        var h = Path()
                        h.move(to: p2)
                        h.addLine(to: pt)
                        ctx.stroke(h, with: .color(.orange.opacity(0.45)), lineWidth: 0.75)
                        let r1 = CGRect(x: p1.x - 1.6, y: p1.y - 1.6, width: 3.2, height: 3.2)
                        let r2 = CGRect(x: p2.x - 1.6, y: p2.y - 1.6, width: 3.2, height: 3.2)
                        ctx.stroke(Path(ellipseIn: r1), with: .color(.orange.opacity(0.60)), lineWidth: 0.75)
                        ctx.stroke(Path(ellipseIn: r2), with: .color(.orange.opacity(0.60)), lineWidth: 0.75)
                        let rect = CGRect(x: pt.x - dotR, y: pt.y - dotR, width: dotR * 2, height: dotR * 2)
                        ctx.fill(Path(ellipseIn: rect), with: .color(.accentColor))
                    case .close:
                        break
                    }
                }
            }
        }
    }
}

struct MiniWordmarkPreview: View {
    let spec: WordmarkSpec
    let includeAIBadge: Bool
    let heightPx: CGFloat
    let fillColor: Color

    var body: some View {
        let built = buildWordmark(spec: spec, includeAIBadge: includeAIBadge)
        let aspect = CGFloat(built.width / built.height)
        let widthPx = max(16, heightPx * aspect)

        Canvas { ctx, size in
            let scale = min(Double(size.width) / built.width, Double(size.height) / built.height)
            let ox = (Double(size.width) - built.width * scale) * 0.5
            let oy = (Double(size.height) - built.height * scale) * 0.5
            let cgPath = makeCGPath(built: built) { p in
                CGPoint(
                    x: ox + (p.x - built.minX) * scale,
                    y: Double(size.height) - oy - (p.y - built.minY) * scale
                )
            }
            ctx.fill(Path(cgPath), with: .color(fillColor), style: FillStyle(eoFill: false))
        }
        .frame(width: widthPx, height: heightPx)
    }
}

// MARK: - Main Studio View

struct WordmarkStudioView: View {
    @ObservedObject var model: WordmarkStudioModel
    @State private var isDropTargeted: Bool = false
    @State private var refDragStart: CGPoint? = nil

    var body: some View {
        HStack(spacing: 0) {
            stagePane
                .frame(minWidth: 660, maxWidth: .infinity, maxHeight: .infinity)

            Divider()

            inspectorPane
                .frame(width: 348)
        }
        .frame(minWidth: 1020, minHeight: 700)
    }

    private var stagePane: some View {
        ZStack {
            model.stageBg.swatchColor
                .ignoresSafeArea()

            VStack(spacing: 0) {
                stageToolbar
                    .padding(.top, 14)

                Spacer(minLength: 10)

                ZStack {
                    if model.showReference, let refImg = model.referenceImage {
                        Image(nsImage: refImg)
                            .resizable()
                            .aspectRatio(contentMode: .fit)
                            .scaleEffect(model.referenceScale)
                            .offset(x: model.referenceOffsetX, y: model.referenceOffsetY)
                            .opacity(model.referenceOpacity)
                            .allowsHitTesting(false)
                    }

                    if model.showLockup {
                        lockupPreview
                    } else {
                        WordmarkVectorCanvas(
                            spec: model.spec,
                            includeAIBadge: model.variant.includeAIBadge,
                            fillColor: model.previewFillColor,
                            showGuides: model.showGuides,
                            showWireframe: model.showWireframe,
                            isDarkBg: model.stageBg.isDark,
                            zoomScale: model.zoomScale
                        )
                    }
                }
                .frame(maxWidth: .infinity, maxHeight: .infinity)
                .contentShape(Rectangle())
                .gesture(
                    DragGesture(minimumDistance: 2)
                        .onChanged { value in
                            guard model.showReference, model.referenceImage != nil else { return }
                            if refDragStart == nil {
                                refDragStart = CGPoint(x: model.referenceOffsetX, y: model.referenceOffsetY)
                            }
                            if let start = refDragStart {
                                model.referenceOffsetX = start.x + value.translation.width
                                model.referenceOffsetY = start.y + value.translation.height
                            }
                        }
                        .onEnded { _ in
                            refDragStart = nil
                        }
                )

                if model.showReference && model.referenceImage != nil {
                    referenceOverlayBar
                        .padding(.bottom, 8)
                }

                multiSizeStrip
                    .padding(.bottom, 16)
            }

            if let toast = model.toastMessage {
                VStack {
                    HStack(spacing: 6) {
                        Image(systemName: "checkmark.circle.fill")
                            .foregroundStyle(.green)
                        Text(toast)
                            .font(.system(size: 12, weight: .medium))
                    }
                    .padding(.horizontal, 14)
                    .padding(.vertical, 8)
                    .background(.regularMaterial, in: Capsule())
                    .shadow(color: .black.opacity(0.15), radius: 8, y: 3)
                    .padding(.top, 56)
                    Spacer()
                }
                .transition(.opacity.combined(with: .move(edge: .top)))
                .animation(.easeOut(duration: 0.2), value: model.toastMessage)
            }

            if let err = model.errorMessage {
                VStack {
                    Spacer()
                    HStack(spacing: 6) {
                        Image(systemName: "exclamationmark.triangle.fill")
                            .foregroundStyle(.orange)
                        Text(err)
                            .font(.system(size: 11.5))
                            .lineLimit(2)
                    }
                    .padding(.horizontal, 12)
                    .padding(.vertical, 8)
                    .background(.regularMaterial, in: RoundedRectangle(cornerRadius: 8))
                    .padding(.bottom, 14)
                }
            }
        }
        .onDrop(of: [.fileURL], isTargeted: $isDropTargeted) { providers in
            guard let item = providers.first else { return false }
            _ = item.loadObject(ofClass: URL.self) { url, _ in
                guard let url else { return }
                let ext = url.pathExtension.lowercased()
                if ["png", "jpg", "jpeg", "heic", "heif", "tiff", "tif", "webp"].contains(ext) {
                    Task { @MainActor in
                        model.loadReferenceImage(url: url)
                    }
                }
            }
            return true
        }
        .overlay {
            if isDropTargeted {
                RoundedRectangle(cornerRadius: 12)
                    .stroke(Color.accentColor, lineWidth: 3)
                    .padding(10)
            }
        }
    }

    private var stageToolbar: some View {
        HStack(spacing: 10) {
            Picker("", selection: $model.variant) {
                ForEach(WordmarkVariant.allCases) { v in
                    Text(v.rawValue).tag(v)
                }
            }
            .pickerStyle(.segmented)
            .labelsHidden()
            .frame(width: 138)

            Divider().frame(height: 15)

            HStack(spacing: 6) {
                ForEach(StageBackground.allCases) { bg in
                    Button {
                        model.stageBg = bg
                    } label: {
                        Circle()
                            .fill(bg.swatchColor)
                            .frame(width: 15, height: 15)
                            .overlay(
                                Circle()
                                    .strokeBorder(
                                        model.stageBg == bg ? Color.accentColor : Color.primary.opacity(0.28),
                                        lineWidth: model.stageBg == bg ? 2 : 1
                                    )
                            )
                    }
                    .buttonStyle(.plain)
                }
            }

            Divider().frame(height: 15)

            Button {
                model.showGuides.toggle()
            } label: {
                Image(systemName: "ruler")
                    .font(.system(size: 13, weight: .medium))
                    .foregroundStyle(model.showGuides ? Color.accentColor : Color.primary)
            }
            .buttonStyle(.plain)
            .help("参考线与标尺")

            Button {
                model.showWireframe.toggle()
            } label: {
                Image(systemName: "point.topleft.down.to.point.bottomright.curvepath")
                    .font(.system(size: 13, weight: .medium))
                    .foregroundStyle(model.showWireframe ? Color.accentColor : Color.primary)
            }
            .buttonStyle(.plain)
            .help("矢量轮廓与锚点")

            if model.appIconImage != nil {
                Button {
                    model.showLockup.toggle()
                } label: {
                    Image(systemName: "rectangle.split.2x1")
                        .font(.system(size: 13, weight: .medium))
                        .foregroundStyle(model.showLockup ? Color.accentColor : Color.primary)
                }
                .buttonStyle(.plain)
                .help("图标组合预览")
            }

            Button {
                if model.referenceImage == nil {
                    model.pickReferenceImage()
                } else {
                    model.showReference.toggle()
                }
            } label: {
                Image(systemName: "photo.on.rectangle")
                    .font(.system(size: 13, weight: .medium))
                    .foregroundStyle(model.showReference ? Color.accentColor : Color.primary)
            }
            .buttonStyle(.plain)
            .help("参考图叠底比对")

            Divider().frame(height: 15)

            HStack(spacing: 4) {
                Button {
                    model.zoomScale = max(0.5, model.zoomScale - 0.15)
                } label: {
                    Image(systemName: "minus.magnifyingglass")
                        .font(.system(size: 12))
                }
                .buttonStyle(.plain)

                Button {
                    model.zoomScale = 1.0
                } label: {
                    Text("\(Int((model.zoomScale * 100).rounded()))%")
                        .font(.system(size: 11, weight: .medium).monospacedDigit())
                        .frame(width: 38)
                }
                .buttonStyle(.plain)

                Button {
                    model.zoomScale = min(2.5, model.zoomScale + 0.15)
                } label: {
                    Image(systemName: "plus.magnifyingglass")
                        .font(.system(size: 12))
                }
                .buttonStyle(.plain)
            }
        }
        .padding(.horizontal, 13)
        .padding(.vertical, 7)
        .background(.regularMaterial, in: Capsule())
        .shadow(color: .black.opacity(0.12), radius: 8, y: 2)
    }

    private var lockupPreview: some View {
        HStack(spacing: 28 * model.zoomScale) {
            if let icon = model.appIconImage {
                Image(nsImage: icon)
                    .resizable()
                    .interpolation(.high)
                    .frame(width: 112 * model.zoomScale, height: 112 * model.zoomScale)
                    .shadow(color: .black.opacity(0.20), radius: 14, y: 6)
            }
            MiniWordmarkPreview(
                spec: model.spec,
                includeAIBadge: model.variant.includeAIBadge,
                heightPx: 68 * model.zoomScale,
                fillColor: model.previewFillColor
            )
        }
        .padding(32)
    }

    private var referenceOverlayBar: some View {
        HStack(spacing: 12) {
            Text("参考图")
                .font(.system(size: 11, weight: .semibold))
                .foregroundStyle(.secondary)
            Slider(value: $model.referenceOpacity, in: 0.05...0.85)
                .controlSize(.small)
                .frame(width: 90)
            Text("缩放")
                .font(.system(size: 11))
                .foregroundStyle(.secondary)
            Slider(value: $model.referenceScale, in: 0.3...2.2)
                .controlSize(.small)
                .frame(width: 90)
            Button("更换") { model.pickReferenceImage() }
                .controlSize(.small)
            Button {
                model.referenceScale = 1.0
                model.referenceOffsetX = 0.0
                model.referenceOffsetY = 0.0
            } label: {
                Image(systemName: "arrow.counterclockwise")
            }
            .controlSize(.small)
            .help("重置参考图位置")
        }
        .padding(.horizontal, 12)
        .padding(.vertical, 6)
        .background(.regularMaterial, in: Capsule())
    }

    private var multiSizeStrip: some View {
        HStack(alignment: .bottom, spacing: 24) {
            ForEach([48.0, 28.0, 18.0, 12.0], id: \.self) { h in
                VStack(spacing: 5) {
                    MiniWordmarkPreview(
                        spec: model.spec,
                        includeAIBadge: model.variant.includeAIBadge,
                        heightPx: CGFloat(h),
                        fillColor: model.previewFillColor
                    )
                    Text("\(Int(h))")
                        .font(.system(size: 10, weight: .medium).monospacedDigit())
                        .foregroundStyle(model.stageBg.isDark ? Color.white.opacity(0.65) : Color.black.opacity(0.48))
                }
            }
        }
        .padding(.horizontal, 18)
        .padding(.vertical, 10)
        .background(.ultraThinMaterial.opacity(0.70), in: RoundedRectangle(cornerRadius: 14, style: .continuous))
    }

    // MARK: Inspector

    private var inspectorPane: some View {
        VStack(spacing: 0) {
            ScrollView {
                VStack(spacing: 11) {
                    if model.variant == .ai {
                        aiBadgeSection
                    }
                    globalStyleSection
                    cornersSection
                    metricsSection
                    widthsSection
                    spacingSection
                    anatomySection
                    exportSection
                }
                .padding(12)
            }

            Divider()

            bottomActionBar
                .padding(11)
        }
        .background(Color(nsColor: .windowBackgroundColor))
    }

    private var aiBadgeSection: some View {
        InspectorSection(
            "AI 标签",
            trailing: String(format: "%.0f × %.0f", model.spec.aiBadge.width, model.spec.metrics.capHeight * model.spec.aiBadge.heightRatio)
        ) {
            HStack(spacing: 10) {
                ParamSlider("标签间距", value: $model.spec.aiBadge.gap, in: 40...650, step: 2, format: "%.0f")
                ParamSlider("标签宽度", value: $model.spec.aiBadge.width, in: 950...2200, step: 2, format: "%.0f")
            }
            HStack(spacing: 10) {
                ParamSlider("高度比例", value: $model.spec.aiBadge.heightRatio, in: 0.65...1.25, step: 0.01, format: "%.2f")
                ParamSlider("垂直偏移", value: $model.spec.aiBadge.offsetY, in: -150...150, step: 1, format: "%+.0f")
            }
            ParamSlider("外框圆角 (Apple G2)", value: $model.spec.aiBadge.cornerRadius, in: 0...450, step: 1, format: "%.0f")

            Divider().padding(.vertical, 2)

            HStack(spacing: 10) {
                ParamSlider("镂空字高比", value: $model.spec.aiBadge.textHeightRatio, in: 0.40...0.88, step: 0.01, format: "%.2f")
                ParamSlider("笔画粗细比", value: $model.spec.aiBadge.textStrokeScale, in: 0.35...0.90, step: 0.01, format: "%.2f")
            }
            HStack(spacing: 10) {
                ParamSlider("字形圆角比", value: $model.spec.aiBadge.textCornerScale, in: 0.0...1.50, step: 0.02, format: "%.2f")
                ParamSlider("A ↔ I 间距", value: $model.spec.aiBadge.aiGap, in: -40...260, step: 1, format: "%.0f")
            }
            HStack(spacing: 10) {
                ParamSlider("内字水平微调", value: $model.spec.aiBadge.textOffsetX, in: -150...150, step: 1, format: "%+.0f")
                ParamSlider("内字垂直微调", value: $model.spec.aiBadge.textOffsetY, in: -120...120, step: 1, format: "%+.0f")
            }
        }
    }

    private var globalStyleSection: some View {
        InspectorSection(
            "倾斜与笔画",
            trailing: String(format: "横 %.0f", model.spec.stroke.horizontalWidth)
        ) {
            ParamSlider("倾斜度", value: $model.spec.slantDeg, in: -25...30, step: 0.25, format: "%.2f", suffix: "°")
            ParamSlider("竖画粗细", value: $model.spec.stroke.verticalWidth, in: 80...420, step: 1, format: "%.0f")
            HStack(spacing: 10) {
                ParamSlider("横竖比", value: $model.spec.stroke.horizontalRatio, in: 0.50...1.20, step: 0.01, format: "%.2f")
                ParamSlider("k 斜画比", value: $model.spec.stroke.kDiagonalRatio, in: 0.60...1.30, step: 0.01, format: "%.2f")
            }
        }
    }

    private var cornersSection: some View {
        InspectorSection(
            "圆角系统",
            trailing: model.spec.corners.cornerSmoothness >= 0.99 ? "Apple G2" : String(format: "G2 %.0f%%", model.spec.corners.cornerSmoothness * 100)
        ) {
            ParamSlider("笔画外圆角 (P/k/r/o)", value: $model.spec.corners.strokeOuterRadius, in: 0...480, step: 1, format: "%.0f")
            HStack(spacing: 10) {
                ParamSlider("笔画内圆角", value: $model.spec.corners.strokeInnerRadius, in: 0...260, step: 1, format: "%.0f")
                ParamSlider("连续曲率", value: $model.spec.corners.cornerSmoothness, in: 0...1, step: 0.01, format: "%.2f")
            }

            Divider().padding(.vertical, 2)

            ParamSlider("字形圆角 (端点/i)", value: $model.spec.corners.glyphCornerRadius, in: 0...120, step: 1, format: "%.0f")

            HStack {
                Toggle("字形同步连续曲率", isOn: $model.spec.corners.glyphContinuousCorners)
                    .toggleStyle(.switch)
                    .controlSize(.mini)
                    .font(.system(size: 11.5, weight: .medium))
                Spacer()
            }

            HStack {
                Toggle("i 点独立圆角", isOn: $model.spec.corners.independentIDotRadius)
                    .toggleStyle(.switch)
                    .controlSize(.mini)
                    .font(.system(size: 11.5, weight: .medium))
                Spacer()
                Text(String(format: "%.0f", model.spec.corners.effectiveIDotRadius))
                    .font(.system(size: 11, weight: .medium).monospacedDigit())
                    .foregroundStyle(.secondary)
            }
            if model.spec.corners.independentIDotRadius {
                ParamSlider("i 点圆角", value: $model.spec.corners.iDotCornerRadius, in: 0...150, step: 1, format: "%.0f")
            }
        }
    }

    private var metricsSection: some View {
        InspectorSection("基线与参考线") {
            HStack(spacing: 10) {
                ParamSlider("大写基线", value: $model.spec.metrics.capBaseline, in: -150...150, step: 1, format: "%.0f")
                ParamSlider("大写顶线", value: $model.spec.metrics.capHeight, in: 700...1300, step: 1, format: "%.0f")
            }
            HStack(spacing: 10) {
                ParamSlider("小写基线", value: $model.spec.metrics.lowerBaseline, in: -150...150, step: 1, format: "%.0f")
                ParamSlider("小写顶线", value: $model.spec.metrics.xHeight, in: 450...1050, step: 1, format: "%.0f")
            }
            HStack(spacing: 10) {
                ParamSlider("升部顶线", value: $model.spec.metrics.ascenderHeight, in: 700...1300, step: 1, format: "%.0f")
                ParamSlider("视觉过冲", value: $model.spec.metrics.overshoot, in: 0...50, step: 1, format: "%.0f")
            }
        }
    }

    private var widthsSection: some View {
        let iActualW = model.spec.stroke.verticalWidth * model.spec.widths.iScale
        return InspectorSection(
            "字母宽度",
            trailing: String(format: "i %.0f", iActualW)
        ) {
            HStack(spacing: 10) {
                ParamSlider("P", value: $model.spec.widths.p, in: 650...1600, step: 1, format: "%.0f")
                ParamSlider("i 宽比", value: $model.spec.widths.iScale, in: 0.65...1.60, step: 0.01, format: "%.2f", suffix: "×")
            }
            HStack(spacing: 10) {
                ParamSlider("k", value: $model.spec.widths.k, in: 650...1600, step: 1, format: "%.0f")
                ParamSlider("r", value: $model.spec.widths.r, in: 500...1500, step: 1, format: "%.0f")
            }
            ParamSlider("o", value: $model.spec.widths.o, in: 650...1700, step: 1, format: "%.0f")
        }
    }

    private var spacingSection: some View {
        InspectorSection("字间距与微调") {
            HStack {
                ParamSlider("整体字间距", value: $model.spec.spacing.tracking, in: -100...400, step: 1, format: "%.0f")
                Button {
                    model.resetKerning()
                } label: {
                    Image(systemName: "arrow.counterclockwise")
                        .font(.system(size: 11))
                }
                .buttonStyle(.borderless)
                .help("字偶微调归零")
            }
            HStack(spacing: 10) {
                ParamSlider("P ↔ i", value: $model.spec.spacing.kernPI, in: -200...200, step: 1, format: "%+.0f")
                ParamSlider("i ↔ k", value: $model.spec.spacing.kernIK, in: -200...200, step: 1, format: "%+.0f")
            }
            HStack(spacing: 10) {
                ParamSlider("k ↔ r", value: $model.spec.spacing.kernKR, in: -200...200, step: 1, format: "%+.0f")
                ParamSlider("r ↔ o", value: $model.spec.spacing.kernRO, in: -200...200, step: 1, format: "%+.0f")
            }
        }
    }

    private var anatomySection: some View {
        let tabs = model.variant == .ai ? AnatomyTab.aiCases : AnatomyTab.standardCases
        return InspectorSection("单字结构细调") {
            Picker("", selection: $model.anatomyTab) {
                ForEach(tabs) { tab in
                    Text(tab.rawValue).tag(tab)
                }
            }
            .pickerStyle(.segmented)
            .labelsHidden()

            switch model.anatomyTab {
            case .p:
                ParamSlider("碗底高度比", value: $model.spec.anatomy.pBowlBottomRatio, in: 0.15...0.55, step: 0.01, format: "%.2f")
                HStack(spacing: 10) {
                    ParamSlider("颈部内倒角", value: $model.spec.corners.pNeckFillet, in: 0...100, step: 1, format: "%.0f")
                    ParamSlider("内左角比", value: $model.spec.anatomy.pInnerLeftCornerRatio, in: 0...1.5, step: 0.05, format: "%.2f")
                }
            case .i:
                HStack(spacing: 10) {
                    ParamSlider("点高度", value: $model.spec.anatomy.iDotHeight, in: 100...360, step: 1, format: "%.0f")
                    ParamSlider("点宽比", value: $model.spec.anatomy.iDotWidthScale, in: 0.70...1.40, step: 0.01, format: "%.2f", suffix: "×")
                }
                HStack(spacing: 10) {
                    ParamSlider("点垂直偏移", value: $model.spec.anatomy.iDotOffsetY, in: -160...160, step: 1, format: "%+.0f")
                    ParamSlider("竖干顶偏移", value: $model.spec.anatomy.iStemTopOffset, in: -260...120, step: 1, format: "%+.0f")
                }
            case .k:
                HStack(spacing: 10) {
                    ParamSlider("腰桥高度比", value: $model.spec.anatomy.kWaistRatio, in: 0.25...0.75, step: 0.01, format: "%.2f")
                    ParamSlider("弯道转折位", value: $model.spec.anatomy.kBendPosition, in: 0.10...0.75, step: 0.01, format: "%.2f")
                }
                HStack(spacing: 10) {
                    ParamSlider("内弯道倍率", value: $model.spec.anatomy.kInnerBendScale, in: 0.0...2.20, step: 0.02, format: "%.2f", suffix: "×")
                    ParamSlider("外弯道倍率", value: $model.spec.anatomy.kOuterBendScale, in: 0.0...2.20, step: 0.02, format: "%.2f", suffix: "×")
                }
                HStack(spacing: 10) {
                    ParamSlider("交汇缺口角", value: $model.spec.corners.kNotchRadius, in: 0...80, step: 1, format: "%.0f")
                    ParamSlider("竖干内倒角", value: $model.spec.corners.kStemFillet, in: 0...80, step: 1, format: "%.0f")
                }
                HStack(spacing: 10) {
                    ParamSlider("上臂宽差", value: $model.spec.anatomy.kUpperWidthDelta, in: -200...200, step: 1, format: "%+.0f")
                    ParamSlider("上臂顶偏移", value: $model.spec.anatomy.kArmTopOffset, in: -120...160, step: 1, format: "%+.0f")
                }
            case .r:
                ParamSlider("内肩圆角倍率", value: $model.spec.anatomy.rInnerRadiusScale, in: 0.40...2.20, step: 0.05, format: "%.2f", suffix: "×")
            case .bigA:
                HStack(spacing: 10) {
                    ParamSlider("A 宽度", value: $model.spec.aiBadge.aWidth, in: 500...1150, step: 2, format: "%.0f")
                    ParamSlider("顶冠宽比", value: $model.spec.aiBadge.aApexWidthScale, in: 0.80...2.20, step: 0.02, format: "%.2f")
                }
                HStack(spacing: 10) {
                    ParamSlider("顶冠圆角", value: $model.spec.aiBadge.aApexCornerRadius, in: 0...140, step: 1, format: "%.0f")
                    ParamSlider("横梁高度", value: $model.spec.aiBadge.aCrossbarRatio, in: 0.15...0.55, step: 0.01, format: "%.2f")
                }
                HStack(spacing: 10) {
                    ParamSlider("横梁粗细比", value: $model.spec.aiBadge.aCrossbarThicknessScale, in: 0.50...1.60, step: 0.02, format: "%.2f", suffix: "×")
                    ParamSlider("横梁下内角", value: $model.spec.aiBadge.aArchInnerRadius, in: 0...120, step: 1, format: "%.0f")
                }
                HStack(spacing: 10) {
                    ParamSlider("三角底内角", value: $model.spec.aiBadge.aCounterBottomRadius, in: 0...120, step: 1, format: "%.0f")
                    ParamSlider("三角顶内角", value: $model.spec.aiBadge.aCounterPeakRadius, in: 0...120, step: 1, format: "%.0f")
                }
            case .bigI:
                HStack(spacing: 10) {
                    ParamSlider("I 宽度比", value: $model.spec.aiBadge.iWidthScale, in: 0.65...1.45, step: 0.02, format: "%.2f", suffix: "×")
                    ParamSlider("I 圆角比", value: $model.spec.aiBadge.iCornerScale, in: 0.0...2.00, step: 0.02, format: "%.2f", suffix: "×")
                }
                HStack(spacing: 10) {
                    ParamSlider("高度微调", value: $model.spec.aiBadge.iHeightDelta, in: -120...120, step: 1, format: "%+.0f")
                    ParamSlider("垂直微调", value: $model.spec.aiBadge.iOffsetY, in: -80...80, step: 1, format: "%+.0f")
                }
            }
        }
    }

    private var exportSection: some View {
        let fillBinding = Binding<Color>(
            get: { ColorRGBAHelper.toColor(model.spec.export.fillColor) },
            set: { ColorRGBAHelper.updateRGB($0, into: &model.spec.export.fillColor) }
        )

        return InspectorSection("外观与导出") {
            HStack(spacing: 10) {
                Text("填充色")
                    .font(.system(size: 11.5, weight: .medium))
                    .foregroundStyle(.secondary)
                ColorPicker("", selection: fillBinding, supportsOpacity: false)
                    .labelsHidden()
                Button("黑") { model.spec.export.fillColor = [0, 0, 0, 1] }
                    .controlSize(.mini)
                Button("白") { model.spec.export.fillColor = [1, 1, 1, 1] }
                    .controlSize(.mini)
                Spacer()
                Toggle("currentColor", isOn: $model.spec.export.useCurrentColorInSVG)
                    .toggleStyle(.switch)
                    .controlSize(.mini)
                    .font(.system(size: 11, weight: .medium))
            }
            ParamSlider("导出留白", value: $model.spec.export.padding, in: 0...200, step: 2, format: "%.0f")
        }
    }

    private var bottomActionBar: some View {
        HStack(spacing: 7) {
            Button {
                model.revertToSaved()
            } label: {
                Image(systemName: "arrow.uturn.backward")
            }
            .disabled(!model.hasUnsavedChanges)
            .help("恢复已保存参数")

            Button {
                model.resetToDefault()
            } label: {
                Image(systemName: "arrow.counterclockwise")
            }
            .help("重置默认参数")

            Menu("导出") {
                Button("导出 SVG…") { model.exportSVGPanel() }
                Divider()
                Button("导出 PNG (320px 高)…") { model.exportPNGPanel(heightPx: 320) }
                Button("导出 PNG (640px 高)…") { model.exportPNGPanel(heightPx: 640) }
                Button("导出 PNG (1280px 高)…") { model.exportPNGPanel(heightPx: 1280) }
            }
            .frame(width: 68)

            Spacer()

            Button {
                model.saveAndGenerate()
            } label: {
                HStack(spacing: 5) {
                    if model.hasUnsavedChanges {
                        Circle()
                            .fill(Color.white.opacity(0.9))
                            .frame(width: 6, height: 6)
                    }
                    Text("保存并生成")
                }
            }
            .buttonStyle(.borderedProminent)
            .keyboardShortcut("s", modifiers: .command)
        }
    }
}

// MARK: - AppKit Host

@MainActor
final class WordmarkAppDelegate: NSObject, NSApplicationDelegate {
    let model: WordmarkStudioModel
    var window: NSWindow?

    init(model: WordmarkStudioModel) {
        self.model = model
    }

    func applicationDidFinishLaunching(_ notification: Notification) {
        setupMainMenu()

        let win = NSWindow(
            contentRect: NSRect(x: 0, y: 0, width: 1180, height: 760),
            styleMask: [.titled, .closable, .miniaturizable, .resizable],
            backing: .buffered,
            defer: false
        )
        win.title = "Pikro Wordmark Studio"
        win.minSize = NSSize(width: 1020, height: 700)
        let hostingController = NSHostingController(rootView: WordmarkStudioView(model: model))
        hostingController.sizingOptions = []
        win.contentViewController = hostingController
        win.setContentSize(NSSize(width: 1180, height: 760))
        win.center()
        win.makeKeyAndOrderFront(nil)
        self.window = win

        NSApp.activate(ignoringOtherApps: true)
    }

    func applicationShouldTerminateAfterLastWindowClosed(_ sender: NSApplication) -> Bool {
        true
    }

    @objc private func menuSave() {
        model.saveAndGenerate()
    }

    @objc private func menuRevert() {
        if model.hasUnsavedChanges {
            model.revertToSaved()
        }
    }

    private func setupMainMenu() {
        let mainMenu = NSMenu()

        let appMenuItem = NSMenuItem()
        let appMenu = NSMenu()
        appMenu.addItem(withTitle: "退出 Pikro Wordmark Studio", action: #selector(NSApplication.terminate(_:)), keyEquivalent: "q")
        appMenuItem.submenu = appMenu
        mainMenu.addItem(appMenuItem)

        let fileMenuItem = NSMenuItem()
        let fileMenu = NSMenu(title: "文件")
        let saveItem = NSMenuItem(title: "保存并生成", action: #selector(menuSave), keyEquivalent: "s")
        saveItem.target = self
        fileMenu.addItem(saveItem)
        let revertItem = NSMenuItem(title: "恢复已保存参数", action: #selector(menuRevert), keyEquivalent: "r")
        revertItem.target = self
        fileMenu.addItem(revertItem)
        fileMenuItem.submenu = fileMenu
        mainMenu.addItem(fileMenuItem)

        NSApp.mainMenu = mainMenu
    }
}

@MainActor
func launchWordmarkStudio(
    spec: WordmarkSpec,
    configURL: URL,
    svgOutputURL: URL,
    aiSvgOutputURL: URL,
    initialVariant: WordmarkVariant,
    referenceImageURL: URL?
) {
    let app = NSApplication.shared
    app.setActivationPolicy(.regular)
    let model = WordmarkStudioModel(
        spec: spec,
        configURL: configURL,
        svgOutputURL: svgOutputURL,
        aiSvgOutputURL: aiSvgOutputURL,
        initialVariant: initialVariant
    )
    if let referenceImageURL {
        model.loadReferenceImage(url: referenceImageURL)
    }
    let delegate = WordmarkAppDelegate(model: model)
    app.delegate = delegate
    withExtendedLifetime(delegate) {
        app.run()
    }
}

// MARK: - CLI Entry

func printUsage() {
    print("""
    用法: swift Tools/generate-wordmark.swift [选项]
      --gui / --studio       启动原生 macOS 可视化调参窗口
      --config <path>        源参数 JSON（默认 Assets/wordmark-source.json）
      --out <path>           输出标准版 SVG 文件（默认 Assets/pikro-wordmark.svg）
      --ai-out <path>        输出 AI 版 SVG 文件（默认 Assets/pikro-ai-wordmark.svg）
      --variant <both|standard|ai>  CLI 生成版本或 GUI 初始版本（默认 both；GUI 默认 ai）
      --render <path>        可选：导出 PNG 预览图（按 --variant，both 时导出标准版）
      --render-height <px>   导出 PNG 高度（默认 640）
      --render-bg <white|transparent>  PNG 背景（默认 transparent）
      --current-color        强制输出 fill="currentColor"
      --reference <path>     GUI 启动时载入参考图叠底
      --save-config          将当前参数写回源参数 JSON

    可选参数覆写：
      --slant <deg>          倾斜度
      --stroke <u1000>       竖画粗细
      --h-ratio <ratio>      横竖笔画比
      --outer-r <u1000>      笔画外圆角
      --inner-r <u1000>      笔画内圆角
      --smoothness <0..1>    连续曲率强度（1 = Apple G2）
      --glyph-r <u1000>      字形圆角
      --tracking <u1000>     整体字间距
    """)
}

var launchGUI = false
var configURL = defaultConfigURL
var svgOutputURL = defaultSVGOutputURL
var aiSvgOutputURL = defaultAISVGOutputURL
var explicitOutProvided = false
var explicitAIOutProvided = false
var variantArg: String? = nil
var renderOutPath: String? = nil
var renderHeightPx = 640
var renderWhiteBg = false
var forceCurrentColor = false
var referenceImageURL: URL? = nil
var saveConfigFromCLI = false

let rawArgs = Array(CommandLine.arguments.dropFirst())
var idx = 0
while idx < rawArgs.count {
    let arg = rawArgs[idx]
    if arg == "-h" || arg == "--help" {
        printUsage()
        exit(0)
    } else if arg == "--gui" || arg == "--studio" {
        launchGUI = true
        idx += 1
    } else if arg == "--config", idx + 1 < rawArgs.count {
        configURL = URL(fileURLWithPath: rawArgs[idx + 1])
        idx += 2
    } else if arg == "--out", idx + 1 < rawArgs.count {
        svgOutputURL = URL(fileURLWithPath: rawArgs[idx + 1])
        explicitOutProvided = true
        idx += 2
    } else if arg == "--ai-out", idx + 1 < rawArgs.count {
        aiSvgOutputURL = URL(fileURLWithPath: rawArgs[idx + 1])
        explicitAIOutProvided = true
        idx += 2
    } else if arg == "--variant", idx + 1 < rawArgs.count {
        variantArg = rawArgs[idx + 1].lowercased()
        idx += 2
    } else if arg == "--render", idx + 1 < rawArgs.count {
        renderOutPath = rawArgs[idx + 1]
        idx += 2
    } else if arg == "--render-height", idx + 1 < rawArgs.count {
        renderHeightPx = Int(rawArgs[idx + 1]) ?? 640
        idx += 2
    } else if arg == "--render-bg", idx + 1 < rawArgs.count {
        renderWhiteBg = (rawArgs[idx + 1].lowercased() == "white")
        idx += 2
    } else if arg == "--current-color" {
        forceCurrentColor = true
        idx += 1
    } else if arg == "--reference", idx + 1 < rawArgs.count {
        referenceImageURL = URL(fileURLWithPath: rawArgs[idx + 1])
        idx += 2
    } else if arg == "--save-config" {
        saveConfigFromCLI = true
        idx += 1
    } else {
        idx += 1
    }
}

var spec: WordmarkSpec
if FileManager.default.fileExists(atPath: configURL.path) {
    spec = try WordmarkSpec.load(from: configURL)
} else {
    spec = WordmarkSpec()
}

idx = 0
while idx < rawArgs.count {
    let arg = rawArgs[idx]
    func nextVal() -> String? {
        guard idx + 1 < rawArgs.count else { return nil }
        idx += 2
        return rawArgs[idx - 1]
    }
    switch arg {
    case "--gui", "--studio", "--current-color", "--save-config":
        idx += 1
    case "--config", "--out", "--ai-out", "--variant", "--render", "--render-height", "--render-bg", "--reference":
        idx += 2
    case "--slant": if let v = nextVal(), let d = Double(v) { spec.slantDeg = d }
    case "--stroke": if let v = nextVal(), let d = Double(v) { spec.stroke.verticalWidth = d }
    case "--h-ratio": if let v = nextVal(), let d = Double(v) { spec.stroke.horizontalRatio = d }
    case "--outer-r": if let v = nextVal(), let d = Double(v) { spec.corners.strokeOuterRadius = d }
    case "--inner-r": if let v = nextVal(), let d = Double(v) { spec.corners.strokeInnerRadius = d }
    case "--smoothness": if let v = nextVal(), let d = Double(v) { spec.corners.cornerSmoothness = d }
    case "--glyph-r": if let v = nextVal(), let d = Double(v) { spec.corners.glyphCornerRadius = d }
    case "--tracking": if let v = nextVal(), let d = Double(v) { spec.spacing.tracking = d }
    default:
        fputs("未知参数：\(arg)\n", stderr)
        printUsage()
        exit(2)
    }
}

if launchGUI {
    let initialVariant: WordmarkVariant = (variantArg == "standard") ? .standard : .ai
    MainActor.assumeIsolated {
        launchWordmarkStudio(
            spec: spec,
            configURL: configURL,
            svgOutputURL: svgOutputURL,
            aiSvgOutputURL: aiSvgOutputURL,
            initialVariant: initialVariant,
            referenceImageURL: referenceImageURL
        )
    }
} else {
    if saveConfigFromCLI || !FileManager.default.fileExists(atPath: configURL.path) {
        try spec.save(to: configURL)
        print("已写入源参数：\(configURL.path)")
    }
    let effectiveVariant = variantArg ?? (explicitOutProvided && !explicitAIOutProvided ? "standard" : "both")

    if effectiveVariant == "both" || effectiveVariant == "standard" {
        let svg = generateSVG(spec: spec, includeAIBadge: false, forceCurrentColor: forceCurrentColor)
        try FileManager.default.createDirectory(at: svgOutputURL.deletingLastPathComponent(), withIntermediateDirectories: true)
        try svg.write(to: svgOutputURL, atomically: true, encoding: .utf8)
        print("已生成矢量 Logo：\(svgOutputURL.path)")
    }
    if effectiveVariant == "both" || effectiveVariant == "ai" {
        let aiOut = (effectiveVariant == "ai" && explicitOutProvided && !explicitAIOutProvided) ? svgOutputURL : aiSvgOutputURL
        let aiSvg = generateSVG(spec: spec, includeAIBadge: true, forceCurrentColor: forceCurrentColor)
        try FileManager.default.createDirectory(at: aiOut.deletingLastPathComponent(), withIntermediateDirectories: true)
        try aiSvg.write(to: aiOut, atomically: true, encoding: .utf8)
        print("已生成 AI 版矢量 Logo：\(aiOut.path)")
    }

    if let renderOutPath {
        let cs = CGColorSpace(name: CGColorSpace.sRGB)!
        let bg: CGColor? = renderWhiteBg ? CGColor(colorSpace: cs, components: [1, 1, 1, 1]) : nil
        let renderAI = (effectiveVariant == "ai")
        let cg = try renderWordmarkPNG(spec: spec, includeAIBadge: renderAI, targetHeightPx: renderHeightPx, backgroundColor: bg)
        let out = URL(fileURLWithPath: renderOutPath)
        try savePNG(cg, to: out)
        print("已导出预览图：\(out.path)")
    }
}
