// Pikro Apple 26+ 分层源图标生成与可视化调参工具。
//
// 单一信源参数位于 Assets/app-icon-source.json，生成目标位于 Assets/AppIcon.icon：
//   - Assets/backdrop.png：中心画面（默认 MeshGradient 或本地位图）
//   - Assets/frame.svg：按 Apple 26+ 连续曲率（style: .continuous）计算的同心圆角边框
//   - Assets/star.svg：右下角圆润五角星矢量轮廓
//   - icon.json：Icon Composer / ictool 原生液态玻璃、折射、模糊、高光与阴影定义
//
// 推荐通过启动器调用（自动缓存原生编译产物，秒开）：
//   ./Tools/icon-studio.sh
//   ./Tools/icon-studio.sh --cli
//   ./Tools/icon-studio.sh --cli --render artifacts/icon-preview.png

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

let defaultConfigURL = repoRootURL.appendingPathComponent("Assets/app-icon-source.json")
let defaultIconOutputURL = repoRootURL.appendingPathComponent("Assets/AppIcon.icon")
let defaultRenderedIconURL = repoRootURL.appendingPathComponent("Assets/icon-rendered.png")
let ictoolPath = "/Applications/Xcode.app/Contents/Applications/Icon Composer.app/Contents/Executables/ictool"

// MARK: - Source Specification (SSOT)

struct StarSpec: Codable, Equatable, Sendable {
    var centerX: Double = 776.0
    var centerY: Double = 765.0
    var outerRadius: Double = 248.0
    var innerRatio: Double = 0.48
    var tipRadius: Double = 30.0
    var valleyRadius: Double = 22.0
    var rotationDeg: Double = -10.0

    init(
        centerX: Double = 776.0,
        centerY: Double = 765.0,
        outerRadius: Double = 248.0,
        innerRatio: Double = 0.48,
        tipRadius: Double = 30.0,
        valleyRadius: Double = 22.0,
        rotationDeg: Double = -10.0
    ) {
        self.centerX = centerX
        self.centerY = centerY
        self.outerRadius = outerRadius
        self.innerRatio = innerRatio
        self.tipRadius = tipRadius
        self.valleyRadius = valleyRadius
        self.rotationDeg = rotationDeg
    }

    init(from decoder: Decoder) throws {
        let c = try decoder.container(keyedBy: CodingKeys.self)
        centerX = try c.decodeIfPresent(Double.self, forKey: .centerX) ?? 776.0
        centerY = try c.decodeIfPresent(Double.self, forKey: .centerY) ?? 765.0
        outerRadius = try c.decodeIfPresent(Double.self, forKey: .outerRadius) ?? 248.0
        innerRatio = try c.decodeIfPresent(Double.self, forKey: .innerRatio) ?? 0.48
        tipRadius = try c.decodeIfPresent(Double.self, forKey: .tipRadius) ?? 30.0
        valleyRadius = try c.decodeIfPresent(Double.self, forKey: .valleyRadius) ?? 22.0
        rotationDeg = try c.decodeIfPresent(Double.self, forKey: .rotationDeg) ?? -10.0
    }
}

struct MaterialSpec: Codable, Equatable, Sendable {
    var topColor: [Double] = [1.0, 0.89, 0.12, 0.92]
    var bottomColor: [Double] = [1.0, 0.70, 0.0, 0.92]
    var translucency: Double = 0.42
    var blurMaterial: Double = 0.0
    var refractStrength: Double = 0.40
    var refractDepth: Double = 0.22
    var shadowOpacity: Double = 0.40
    var shadowKind: String = "layer-color"
    var specular: Bool = true
    var dropShadowOpacity: Double = 0.0
    var dropShadowOffsetX: Double = 0.0
    var dropShadowOffsetY: Double = 18.0
    var dropShadowBlur: Double = 28.0
    var dropShadowSpread: Double = 0.0

    init() {}

    init(from decoder: Decoder) throws {
        let c = try decoder.container(keyedBy: CodingKeys.self)
        topColor = try c.decodeIfPresent([Double].self, forKey: .topColor) ?? [1.0, 0.89, 0.12, 0.92]
        bottomColor = try c.decodeIfPresent([Double].self, forKey: .bottomColor) ?? [1.0, 0.70, 0.0, 0.92]
        translucency = try c.decodeIfPresent(Double.self, forKey: .translucency) ?? 0.42
        blurMaterial = try c.decodeIfPresent(Double.self, forKey: .blurMaterial) ?? 0.0
        refractStrength = try c.decodeIfPresent(Double.self, forKey: .refractStrength) ?? 0.40
        refractDepth = try c.decodeIfPresent(Double.self, forKey: .refractDepth) ?? 0.22
        shadowOpacity = try c.decodeIfPresent(Double.self, forKey: .shadowOpacity) ?? 0.40
        shadowKind = try c.decodeIfPresent(String.self, forKey: .shadowKind) ?? "layer-color"
        specular = try c.decodeIfPresent(Bool.self, forKey: .specular) ?? true
        dropShadowOpacity = try c.decodeIfPresent(Double.self, forKey: .dropShadowOpacity) ?? 0.0
        dropShadowOffsetX = try c.decodeIfPresent(Double.self, forKey: .dropShadowOffsetX) ?? 0.0
        dropShadowOffsetY = try c.decodeIfPresent(Double.self, forKey: .dropShadowOffsetY) ?? 18.0
        dropShadowBlur = try c.decodeIfPresent(Double.self, forKey: .dropShadowBlur) ?? 28.0
        dropShadowSpread = try c.decodeIfPresent(Double.self, forKey: .dropShadowSpread) ?? 0.0
    }

    var topAlpha: Double {
        get { topColor.count >= 4 ? topColor[3] : 0.92 }
        set {
            let clamped = max(0.0, min(1.0, newValue))
            ensureRGBA(&topColor)
            topColor[3] = clamped
        }
    }

    var bottomAlpha: Double {
        get { bottomColor.count >= 4 ? bottomColor[3] : 0.92 }
        set {
            let clamped = max(0.0, min(1.0, newValue))
            ensureRGBA(&bottomColor)
            bottomColor[3] = clamped
        }
    }

    var fillAlpha: Double {
        get { topAlpha }
        set {
            topAlpha = newValue
            bottomAlpha = newValue
        }
    }

    private func ensureRGBA(_ arr: inout [Double]) {
        while arr.count < 3 { arr.append(0.0) }
        if arr.count < 4 { arr.append(0.92) }
    }
}

struct DarkAppearanceSpec: Codable, Equatable, Sendable {
    var enabled: Bool = true
    var frameTopColor: [Double] = [0.20, 0.21, 0.24, 1.0]
    var frameBottomColor: [Double] = [0.12, 0.13, 0.15, 1.0]
    var backdropOpacity: Double = 0.92
    var starOpacity: Double = 1.0

    init() {}

    init(from decoder: Decoder) throws {
        let c = try decoder.container(keyedBy: CodingKeys.self)
        enabled = try c.decodeIfPresent(Bool.self, forKey: .enabled) ?? true
        frameTopColor = try c.decodeIfPresent([Double].self, forKey: .frameTopColor) ?? [0.20, 0.21, 0.24, 1.0]
        frameBottomColor = try c.decodeIfPresent([Double].self, forKey: .frameBottomColor) ?? [0.12, 0.13, 0.15, 1.0]
        backdropOpacity = try c.decodeIfPresent(Double.self, forKey: .backdropOpacity) ?? 0.92
        starOpacity = try c.decodeIfPresent(Double.self, forKey: .starOpacity) ?? 1.0
    }
}

struct TintedAppearanceSpec: Codable, Equatable, Sendable {
    var enabled: Bool = true
    var frameBrightness: Double = 0.18
    var backdropOpacity: Double = 0.55
    var starBrightness: Double = 0.98

    init() {}

    init(from decoder: Decoder) throws {
        let c = try decoder.container(keyedBy: CodingKeys.self)
        enabled = try c.decodeIfPresent(Bool.self, forKey: .enabled) ?? true
        frameBrightness = try c.decodeIfPresent(Double.self, forKey: .frameBrightness) ?? 0.18
        backdropOpacity = try c.decodeIfPresent(Double.self, forKey: .backdropOpacity) ?? 0.55
        starBrightness = try c.decodeIfPresent(Double.self, forKey: .starBrightness) ?? 0.98
    }
}

struct AppearancesSpec: Codable, Equatable, Sendable {
    var dark: DarkAppearanceSpec = DarkAppearanceSpec()
    var tinted: TintedAppearanceSpec = TintedAppearanceSpec()

    init() {}

    init(from decoder: Decoder) throws {
        let c = try decoder.container(keyedBy: CodingKeys.self)
        dark = try c.decodeIfPresent(DarkAppearanceSpec.self, forKey: .dark) ?? DarkAppearanceSpec()
        tinted = try c.decodeIfPresent(TintedAppearanceSpec.self, forKey: .tinted) ?? TintedAppearanceSpec()
    }
}

struct BackdropSpec: Codable, Equatable, Sendable {
    var mode: String = "mesh" // "mesh" | "image"
    var meshRotationDeg: Double = 0.0
    var imagePath: String? = nil
    var imageScale: Double = 1.0
    var imageOffsetX: Double = 0.0
    var imageOffsetY: Double = 0.0

    init() {}

    init(from decoder: Decoder) throws {
        let c = try decoder.container(keyedBy: CodingKeys.self)
        mode = try c.decodeIfPresent(String.self, forKey: .mode) ?? "mesh"
        meshRotationDeg = try c.decodeIfPresent(Double.self, forKey: .meshRotationDeg) ?? 0.0
        imagePath = try c.decodeIfPresent(String.self, forKey: .imagePath)
        imageScale = try c.decodeIfPresent(Double.self, forKey: .imageScale) ?? 1.0
        imageOffsetX = try c.decodeIfPresent(Double.self, forKey: .imageOffsetX) ?? 0.0
        imageOffsetY = try c.decodeIfPresent(Double.self, forKey: .imageOffsetY) ?? 0.0
    }
}

struct IconSpec: Codable, Equatable, Sendable {
    var outerRadius: Double = 266.24
    var borderWidth: Double = 152.0
    var useSystemFrameColor: Bool = false
    var star: StarSpec = StarSpec()
    var material: MaterialSpec = MaterialSpec()
    var backdrop: BackdropSpec = BackdropSpec()
    var appearances: AppearancesSpec = AppearancesSpec()

    init() {}

    init(from decoder: Decoder) throws {
        let c = try decoder.container(keyedBy: CodingKeys.self)
        outerRadius = try c.decodeIfPresent(Double.self, forKey: .outerRadius) ?? 266.24
        borderWidth = try c.decodeIfPresent(Double.self, forKey: .borderWidth) ?? 152.0
        useSystemFrameColor = try c.decodeIfPresent(Bool.self, forKey: .useSystemFrameColor) ?? false
        star = try c.decodeIfPresent(StarSpec.self, forKey: .star) ?? StarSpec()
        material = try c.decodeIfPresent(MaterialSpec.self, forKey: .material) ?? MaterialSpec()
        backdrop = try c.decodeIfPresent(BackdropSpec.self, forKey: .backdrop) ?? BackdropSpec()
        appearances = try c.decodeIfPresent(AppearancesSpec.self, forKey: .appearances) ?? AppearancesSpec()
    }

    var innerCornerRadius: Double {
        max(0.0, outerRadius - borderWidth)
    }

    static func load(from url: URL) throws -> IconSpec {
        let data = try Data(contentsOf: url)
        return try JSONDecoder().decode(IconSpec.self, from: data)
    }

    func save(to url: URL) throws {
        let encoder = JSONEncoder()
        encoder.outputFormatting = [.prettyPrinted, .sortedKeys, .withoutEscapingSlashes]
        var data = try encoder.encode(self)
        data.append(0x0A)
        try FileManager.default.createDirectory(at: url.deletingLastPathComponent(), withIntermediateDirectories: true)
        try data.write(to: url, options: .atomic)
    }
}

func resolveStoredPath(_ raw: String?) -> URL? {
    guard let raw, !raw.isEmpty else { return nil }
    if raw.hasPrefix("/") {
        return URL(fileURLWithPath: raw)
    }
    return repoRootURL.appendingPathComponent(raw)
}

func normalizePathForStorage(_ url: URL) -> String {
    let stdRoot = repoRootURL.standardizedFileURL.path
    let stdPath = url.standardizedFileURL.path
    if stdPath.hasPrefix(stdRoot + "/") {
        return String(stdPath.dropFirst(stdRoot.count + 1))
    }
    return stdPath
}

// MARK: - Geometry & SVG / PNG / Bundle Generation

func cgPathToSVG(_ path: CGPath) -> String {
    var parts: [String] = []
    func fmt(_ v: CGFloat) -> String { String(format: "%.3f", Double(v)) }
    path.applyWithBlock { ptr in
        let e = ptr.pointee
        switch e.type {
        case .moveToPoint:
            let p = e.points[0]
            parts.append("M \(fmt(p.x)) \(fmt(p.y))")
        case .addLineToPoint:
            let p = e.points[0]
            parts.append("L \(fmt(p.x)) \(fmt(p.y))")
        case .addQuadCurveToPoint:
            let c = e.points[0], p = e.points[1]
            parts.append("Q \(fmt(c.x)) \(fmt(c.y)) \(fmt(p.x)) \(fmt(p.y))")
        case .addCurveToPoint:
            let c1 = e.points[0], c2 = e.points[1], p = e.points[2]
            parts.append("C \(fmt(c1.x)) \(fmt(c1.y)) \(fmt(c2.x)) \(fmt(c2.y)) \(fmt(p.x)) \(fmt(p.y))")
        case .closeSubpath:
            parts.append("Z")
        @unknown default:
            break
        }
    }
    return parts.joined(separator: " ")
}

func buildRoundedStarCGPath(star: StarSpec) -> CGPath {
    let innerR = star.outerRadius * star.innerRatio
    let points = 5
    var verts: [CGPoint] = []
    let baseAngle = -Double.pi / 2.0 + star.rotationDeg * Double.pi / 180.0
    for i in 0..<(points * 2) {
        let angle = baseAngle + Double(i) * Double.pi / Double(points)
        let r = (i % 2 == 0) ? star.outerRadius : innerR
        verts.append(CGPoint(x: star.centerX + r * cos(angle), y: star.centerY + r * sin(angle)))
    }
    let path = CGMutablePath()
    let count = verts.count
    let startMid = CGPoint(
        x: (verts[count - 1].x + verts[0].x) * 0.5,
        y: (verts[count - 1].y + verts[0].y) * 0.5
    )
    path.move(to: startMid)
    for i in 0..<count {
        let curr = verts[i]
        let next = verts[(i + 1) % count]
        let radius = (i % 2 == 0) ? star.tipRadius : star.valleyRadius
        path.addArc(tangent1End: curr, tangent2End: next, radius: radius)
    }
    path.closeSubpath()
    return path
}

func generateFrameSVG(spec: IconSpec) -> String {
    let size = 1024.0
    let d = max(0.0, min(spec.outerRadius, spec.borderWidth))
    let rInner = max(0.0, spec.outerRadius - d)
    let innerRect = CGRect(x: d, y: d, width: size - 2.0 * d, height: size - 2.0 * d)
    let innerPath = RoundedRectangle(cornerRadius: rInner, style: .continuous).path(in: innerRect).cgPath
    let innerD = cgPathToSVG(innerPath)

    return """
    <?xml version="1.0" encoding="UTF-8"?>
    <svg xmlns="http://www.w3.org/2000/svg" width="1024" height="1024" viewBox="0 0 1024 1024">
      <defs>
        <linearGradient id="frameWhite" x1="0" y1="0" x2="0" y2="1">
          <stop offset="0%" stop-color="#FFFFFF"/>
          <stop offset="100%" stop-color="#F6F7FA"/>
        </linearGradient>
      </defs>
      <path fill="url(#frameWhite)" fill-rule="evenodd" d="M 0 0 L 1024 0 L 1024 1024 L 0 1024 Z \(innerD)"/>
    </svg>

    """
}

func generateStarSVG(spec: IconSpec) -> String {
    let dStr = cgPathToSVG(buildRoundedStarCGPath(star: spec.star))
    return """
    <?xml version="1.0" encoding="UTF-8"?>
    <svg xmlns="http://www.w3.org/2000/svg" width="1024" height="1024" viewBox="0 0 1024 1024">
      <path fill="#FFD426" d="\(dStr)"/>
    </svg>

    """
}

func formatSRGB(_ rgba: [Double]) -> String {
    let r = rgba.count > 0 ? max(0.0, min(1.0, rgba[0])) : 1.0
    let g = rgba.count > 1 ? max(0.0, min(1.0, rgba[1])) : 0.85
    let b = rgba.count > 2 ? max(0.0, min(1.0, rgba[2])) : 0.0
    let a = rgba.count > 3 ? max(0.0, min(1.0, rgba[3])) : 1.0
    return String(format: "srgb:%.5f,%.5f,%.5f,%.5f", r, g, b, a)
}

func loadOrientedCGImage(from url: URL) -> CGImage? {
    guard let src = CGImageSourceCreateWithURL(url as CFURL, nil) else { return nil }
    let opts: [CFString: Any] = [
        kCGImageSourceCreateThumbnailFromImageAlways: true,
        kCGImageSourceCreateThumbnailWithTransform: true,
        kCGImageSourceThumbnailMaxPixelSize: 2048
    ]
    return CGImageSourceCreateThumbnailAtIndex(src, 0, opts as CFDictionary)
        ?? CGImageSourceCreateImageAtIndex(src, 0, nil)
}

func writeOpaqueSRGBPNG(cgImage: CGImage, to url: URL) throws {
    let width = cgImage.width
    let height = cgImage.height
    guard let cs = CGColorSpace(name: CGColorSpace.sRGB),
          let ctx = CGContext(
            data: nil,
            width: width,
            height: height,
            bitsPerComponent: 8,
            bytesPerRow: width * 4,
            space: cs,
            bitmapInfo: CGImageAlphaInfo.noneSkipLast.rawValue
          )
    else {
        throw NSError(domain: "generate-apple-icon-source", code: 10, userInfo: [
            NSLocalizedDescriptionKey: "创建 RGB 输出上下文失败"
        ])
    }
    ctx.setFillColor(CGColor(srgbRed: 1, green: 1, blue: 1, alpha: 1))
    ctx.fill(CGRect(x: 0, y: 0, width: width, height: height))
    ctx.draw(cgImage, in: CGRect(x: 0, y: 0, width: width, height: height))

    guard let opaqueImg = ctx.makeImage(),
          let dest = CGImageDestinationCreateWithURL(url as CFURL, UTType.png.identifier as CFString, 1, nil)
    else {
        throw NSError(domain: "generate-apple-icon-source", code: 11, userInfo: [
            NSLocalizedDescriptionKey: "初始化 PNG 写入器失败"
        ])
    }
    CGImageDestinationAddImage(dest, opaqueImg, nil)
    if !CGImageDestinationFinalize(dest) {
        throw NSError(domain: "generate-apple-icon-source", code: 12, userInfo: [
            NSLocalizedDescriptionKey: "写入无 alpha PNG 失败"
        ])
    }
}

@MainActor
func generateBackdropPNG(spec: IconSpec, to url: URL) throws {
    let size = 1024
    if spec.backdrop.mode == "image", let imgURL = resolveStoredPath(spec.backdrop.imagePath) {
        guard let cgImg = loadOrientedCGImage(from: imgURL) else {
            throw NSError(domain: "generate-apple-icon-source", code: 1, userInfo: [
                NSLocalizedDescriptionKey: "无法读取中心图片：\(imgURL.path)"
            ])
        }
        guard let cs = CGColorSpace(name: CGColorSpace.sRGB),
              let ctx = CGContext(
                data: nil,
                width: size,
                height: size,
                bitsPerComponent: 8,
                bytesPerRow: size * 4,
                space: cs,
                bitmapInfo: CGImageAlphaInfo.noneSkipLast.rawValue
              )
        else {
            throw NSError(domain: "generate-apple-icon-source", code: 2, userInfo: [
                NSLocalizedDescriptionKey: "创建图像上下文失败"
            ])
        }
        ctx.interpolationQuality = .high
        ctx.setFillColor(CGColor(srgbRed: 1, green: 1, blue: 1, alpha: 1))
        ctx.fill(CGRect(x: 0, y: 0, width: size, height: size))

        let targetSpan = Double(size) - min(spec.borderWidth, 240.0) * 1.4
        let baseScale = max(targetSpan / Double(cgImg.width), targetSpan / Double(cgImg.height))
        let scale = baseScale * max(0.5, min(3.0, spec.backdrop.imageScale))
        let drawW = Double(cgImg.width) * scale
        let drawH = Double(cgImg.height) * scale
        let drawX = (Double(size) - drawW) * 0.5 + spec.backdrop.imageOffsetX * Double(size) * 0.5
        let drawY = (Double(size) - drawH) * 0.5 - spec.backdrop.imageOffsetY * Double(size) * 0.5
        ctx.draw(cgImg, in: CGRect(x: drawX, y: drawY, width: drawW, height: drawH))

        guard let outImg = ctx.makeImage() else {
            throw NSError(domain: "generate-apple-icon-source", code: 3, userInfo: [
                NSLocalizedDescriptionKey: "编码中心图片失败"
            ])
        }
        try writeOpaqueSRGBPNG(cgImage: outImg, to: url)
        return
    }

    let rotRad = spec.backdrop.meshRotationDeg * Double.pi / 180.0
    let coverScale = abs(cos(rotRad)) + abs(sin(rotRad))

    let view = ZStack {
        MeshGradient(
            width: 4,
            height: 4,
            points: [
                [0.00, 0.00], [0.32, 0.00], [0.68, 0.00], [1.00, 0.00],
                [0.00, 0.34], [0.35, 0.30], [0.66, 0.36], [1.00, 0.35],
                [0.00, 0.68], [0.38, 0.64], [0.68, 0.66], [1.00, 0.68],
                [0.00, 1.00], [0.35, 1.00], [0.68, 1.00], [1.00, 1.00]
            ],
            colors: [
                Color(red: 0.00, green: 0.79, blue: 1.00),
                Color(red: 0.08, green: 0.85, blue: 1.00),
                Color(red: 0.00, green: 0.56, blue: 1.00),
                Color(red: 0.00, green: 0.34, blue: 0.96),

                Color(red: 0.22, green: 0.80, blue: 1.00),
                Color(red: 0.55, green: 0.86, blue: 1.00),
                Color(red: 0.04, green: 0.62, blue: 1.00),
                Color(red: 0.00, green: 0.42, blue: 0.98),

                Color(red: 0.66, green: 0.68, blue: 1.00),
                Color(red: 1.00, green: 0.54, blue: 0.92),
                Color(red: 0.98, green: 0.64, blue: 0.95),
                Color(red: 0.20, green: 0.72, blue: 1.00),

                Color(red: 1.00, green: 0.66, blue: 0.84),
                Color(red: 1.00, green: 0.82, blue: 0.24),
                Color(red: 1.00, green: 0.74, blue: 0.36),
                Color(red: 0.84, green: 0.74, blue: 0.98)
            ],
            smoothsColors: true
        )
        RadialGradient(
            colors: [Color.white.opacity(0.38), Color.clear],
            center: UnitPoint(x: 0.36, y: 0.50),
            startRadius: 12,
            endRadius: 290
        )
        RadialGradient(
            colors: [Color(red: 1.0, green: 0.52, blue: 0.90).opacity(0.35), Color.clear],
            center: UnitPoint(x: 0.42, y: 0.68),
            startRadius: 15,
            endRadius: 260
        )
        RadialGradient(
            colors: [Color(red: 1.0, green: 0.86, blue: 0.24).opacity(0.55), Color.clear],
            center: UnitPoint(x: 0.42, y: 0.86),
            startRadius: 10,
            endRadius: 200
        )
    }
    .frame(width: CGFloat(size), height: CGFloat(size))
    .scaleEffect(coverScale)
    .rotationEffect(.degrees(spec.backdrop.meshRotationDeg))
    .frame(width: CGFloat(size), height: CGFloat(size))
    .clipped()

    let renderer = ImageRenderer(content: view)
    renderer.scale = 1.0
    guard let cgImg = renderer.cgImage else {
        throw NSError(domain: "generate-apple-icon-source", code: 4, userInfo: [
            NSLocalizedDescriptionKey: "MeshGradient 渲染失败"
        ])
    }
    try writeOpaqueSRGBPNG(cgImage: cgImg, to: url)
}

func generateStarShadowPNG(spec: IconSpec, to url: URL) throws {
    let size = 1024
    guard let cs = CGColorSpace(name: CGColorSpace.sRGB),
          let ctx = CGContext(
            data: nil,
            width: size,
            height: size,
            bitsPerComponent: 8,
            bytesPerRow: size * 4,
            space: cs,
            bitmapInfo: CGImageAlphaInfo.premultipliedLast.rawValue
          )
    else {
        throw NSError(domain: "generate-apple-icon-source", code: 5, userInfo: [
            NSLocalizedDescriptionKey: "创建投影上下文失败"
        ])
    }

    let mat = spec.material
    let opacity = max(0.0, min(1.0, mat.dropShadowOpacity))
    let blur = max(0.0, mat.dropShadowBlur)

    var shadowStar = spec.star
    shadowStar.outerRadius = max(20.0, spec.star.outerRadius + mat.dropShadowSpread)
    let scaleRatio = shadowStar.outerRadius / max(1.0, spec.star.outerRadius)
    shadowStar.tipRadius = max(0.0, spec.star.tipRadius * scaleRatio)
    shadowStar.valleyRadius = max(0.0, spec.star.valleyRadius * scaleRatio)
    let starPath = buildRoundedStarCGPath(star: shadowStar)

    let shadowColor: CGColor
    if mat.shadowKind == "layer-color" {
        let r = (mat.bottomColor.count > 0 ? mat.bottomColor[0] : 1.0) * 0.42
        let g = (mat.bottomColor.count > 1 ? mat.bottomColor[1] : 0.7) * 0.30
        let b = (mat.bottomColor.count > 2 ? mat.bottomColor[2] : 0.0) * 0.14
        shadowColor = CGColor(srgbRed: r, green: g, blue: b, alpha: opacity)
    } else {
        shadowColor = CGColor(srgbRed: 0.0, green: 0.0, blue: 0.0, alpha: opacity)
    }

    let offscreen: CGFloat = 2048.0
    ctx.saveGState()
    // CoreGraphics setShadow offset uses device coordinates (+y up); flip offsetY for top-down canvas.
    ctx.setShadow(
        offset: CGSize(width: offscreen + CGFloat(mat.dropShadowOffsetX), height: CGFloat(-mat.dropShadowOffsetY)),
        blur: CGFloat(blur),
        color: shadowColor
    )
    ctx.translateBy(x: 0, y: CGFloat(size))
    ctx.scaleBy(x: 1, y: -1)
    ctx.translateBy(x: -offscreen, y: 0)
    ctx.addPath(starPath)
    ctx.setFillColor(CGColor(srgbRed: 0, green: 0, blue: 0, alpha: 1))
    ctx.fillPath()
    ctx.restoreGState()

    guard let outImg = ctx.makeImage(),
          let pngData = NSBitmapImageRep(cgImage: outImg).representation(using: .png, properties: [:])
    else {
        throw NSError(domain: "generate-apple-icon-source", code: 6, userInfo: [
            NSLocalizedDescriptionKey: "编码投影图失败"
        ])
    }
    try pngData.write(to: url, options: .atomic)
}

@MainActor
func writeIconBundle(
    spec: IconSpec,
    to iconURL: URL,
    skipBackdrop: Bool = false,
    skipShadow: Bool = false
) throws {
    let fm = FileManager.default
    let assetsURL = iconURL.appendingPathComponent("Assets", isDirectory: true)
    try fm.createDirectory(at: assetsURL, withIntermediateDirectories: true)

    let backdropURL = assetsURL.appendingPathComponent("backdrop.png")
    if !skipBackdrop || !fm.fileExists(atPath: backdropURL.path) {
        try generateBackdropPNG(spec: spec, to: backdropURL)
    }

    let hasDropShadow = spec.material.dropShadowOpacity > 0.001
    let shadowURL = assetsURL.appendingPathComponent("star-shadow.png")
    if hasDropShadow {
        if !skipShadow || !fm.fileExists(atPath: shadowURL.path) {
            try generateStarShadowPNG(spec: spec, to: shadowURL)
        }
    } else if fm.fileExists(atPath: shadowURL.path) {
        try? fm.removeItem(at: shadowURL)
    }

    try generateFrameSVG(spec: spec)
        .write(to: assetsURL.appendingPathComponent("frame.svg"), atomically: true, encoding: .utf8)
    try generateStarSVG(spec: spec)
        .write(to: assetsURL.appendingPathComponent("star.svg"), atomically: true, encoding: .utf8)

    let mat = spec.material
    let dark = spec.appearances.dark
    let tinted = spec.appearances.tinted

    // Top-level background fill specializations
    var rootFillSpecs: [[String: Any]]
    if spec.useSystemFrameColor {
        rootFillSpecs = [["value": "system-light"]]
    } else {
        rootFillSpecs = [["value": ["solid": "srgb:1.00000,1.00000,1.00000,1.00000"]]]
    }
    let darkFrameFill: Any
    if spec.useSystemFrameColor {
        darkFrameFill = "system-dark"
    } else {
        darkFrameFill = ["linear-gradient": [formatSRGB(dark.frameTopColor), formatSRGB(dark.frameBottomColor)]]
    }
    if dark.enabled {
        rootFillSpecs.append([
            "appearance": "dark",
            "value": darkFrameFill
        ])
    }
    if tinted.enabled {
        let v = max(0.0, min(1.0, tinted.frameBrightness * 0.7))
        rootFillSpecs.append([
            "appearance": "tinted",
            "value": ["solid": formatSRGB([v, v, v, 1.0])]
        ])
    }

    // StarBadge layer
    var starLayer: [String: Any] = [
        "blend-mode": "normal",
        "glass": true,
        "image-name": "star.svg",
        "name": "StarBadge"
    ]
    let defaultStarFill: [String: Any] = [
        "linear-gradient": [
            formatSRGB(mat.topColor),
            formatSRGB(mat.bottomColor)
        ]
    ]
    if tinted.enabled {
        let sbTop = max(0.0, min(1.0, tinted.starBrightness))
        let sbBot = max(0.0, min(1.0, tinted.starBrightness * 0.86))
        starLayer["fill-specializations"] = [
            ["value": defaultStarFill],
            [
                "appearance": "tinted",
                "value": [
                    "linear-gradient": [
                        formatSRGB([sbTop, sbTop, sbTop, mat.topAlpha]),
                        formatSRGB([sbBot, sbBot, sbBot, mat.bottomAlpha])
                    ]
                ]
            ]
        ]
    } else {
        starLayer["fill"] = defaultStarFill
    }
    if dark.enabled && abs(dark.starOpacity - 1.0) > 0.001 {
        starLayer["opacity-specializations"] = [
            ["value": 1.0],
            ["appearance": "dark", "value": dark.starOpacity]
        ]
    }

    // WhiteFrame layer
    var frameLayer: [String: Any] = [
        "glass": false,
        "image-name": "frame.svg",
        "name": "WhiteFrame"
    ]
    if spec.useSystemFrameColor || dark.enabled || tinted.enabled {
        let defaultFrameFill: Any
        if spec.useSystemFrameColor {
            defaultFrameFill = "system-light"
        } else {
            defaultFrameFill = [
                "linear-gradient": [
                    "srgb:1.00000,1.00000,1.00000,1.00000",
                    "srgb:0.96471,0.96863,0.98039,1.00000"
                ]
            ]
        }
        var frameFillSpecs: [[String: Any]] = [["value": defaultFrameFill]]
        if dark.enabled {
            frameFillSpecs.append([
                "appearance": "dark",
                "value": darkFrameFill
            ])
        }
        if tinted.enabled {
            let fb = max(0.0, min(1.0, tinted.frameBrightness))
            frameFillSpecs.append([
                "appearance": "tinted",
                "value": ["solid": formatSRGB([fb, fb, fb, 1.0])]
            ])
        }
        frameLayer["fill-specializations"] = frameFillSpecs
    }

    // PhotoBackdrop layer
    var backdropLayer: [String: Any] = [
        "glass": false,
        "image-name": "backdrop.png",
        "name": "PhotoBackdrop"
    ]
    if dark.enabled || tinted.enabled {
        var bdOpacitySpecs: [[String: Any]] = [["value": 1.0]]
        if dark.enabled {
            bdOpacitySpecs.append(["appearance": "dark", "value": dark.backdropOpacity])
        }
        if tinted.enabled {
            bdOpacitySpecs.append(["appearance": "tinted", "value": tinted.backdropOpacity])
        }
        backdropLayer["opacity-specializations"] = bdOpacitySpecs
    }

    var groups: [[String: Any]] = [
        [
            "blur-material": mat.blurMaterial,
            "layers": [starLayer],
            "refractivity": [
                "depth": mat.refractDepth,
                "enabled": true,
                "strength": mat.refractStrength
            ],
            "shadow": [
                "kind": mat.shadowKind,
                "opacity": mat.shadowOpacity
            ],
            "specular": mat.specular,
            "translucency": [
                "enabled": true,
                "value": mat.translucency
            ]
        ]
    ]

    if hasDropShadow {
        var shadowLayer: [String: Any] = [
            "blend-mode": "normal",
            "glass": false,
            "image-name": "star-shadow.png",
            "name": "StarDropShadow"
        ]
        if tinted.enabled {
            shadowLayer["opacity-specializations"] = [
                ["value": 1.0],
                ["appearance": "tinted", "value": 0.35]
            ]
        }
        groups.append([
            "layers": [shadowLayer],
            "specular": false
        ])
    }

    groups.append([
        "layers": [frameLayer],
        "specular": false
    ])
    groups.append([
        "layers": [backdropLayer],
        "specular": false
    ])

    var iconJSON: [String: Any] = [
        "features": ["refractivity"],
        "groups": groups,
        "supported-platforms": [
            "squares": "shared"
        ]
    ]
    if spec.useSystemFrameColor || dark.enabled || tinted.enabled {
        iconJSON["fill-specializations"] = rootFillSpecs
    } else {
        iconJSON["fill"] = ["solid": "srgb:1.00000,1.00000,1.00000,1.00000"]
    }

    var jsonData = try JSONSerialization.data(withJSONObject: iconJSON, options: [.prettyPrinted, .sortedKeys])
    jsonData.append(0x0A)
    try jsonData.write(to: iconURL.appendingPathComponent("icon.json"), options: .atomic)
}

func runIctoolSync(
    iconURL: URL,
    outputURL: URL,
    platform: String = "iOS",
    rendition: String = "Default",
    size: Int = 1024,
    designGeneration: Int = 27
) throws {
    try FileManager.default.createDirectory(at: outputURL.deletingLastPathComponent(), withIntermediateDirectories: true)
    let proc = Process()
    proc.executableURL = URL(fileURLWithPath: ictoolPath)
    proc.arguments = [
        iconURL.path,
        "--export-image",
        "--output-file", outputURL.path,
        "--platform", platform,
        "--rendition", rendition,
        "--width", "\(size)",
        "--height", "\(size)",
        "--scale", "1",
        "--design-generation", "\(designGeneration)"
    ]
    let errPipe = Pipe()
    proc.standardOutput = Pipe()
    proc.standardError = errPipe
    try proc.run()
    proc.waitUntilExit()
    if proc.terminationStatus != 0 {
        let errText = String(data: errPipe.fileHandleForReading.readDataToEndOfFile(), encoding: .utf8) ?? ""
        throw NSError(domain: "generate-apple-icon-source", code: Int(proc.terminationStatus), userInfo: [
            NSLocalizedDescriptionKey: "ictool 导出失败（\(proc.terminationStatus)）：\(errText.trimmingCharacters(in: .whitespacesAndNewlines))"
        ])
    }
}

func runIctoolAsync(
    iconURL: URL,
    outputURL: URL,
    platform: String,
    rendition: String,
    size: Int,
    designGeneration: Int = 27
) async throws {
    try await withCheckedThrowingContinuation { (cont: CheckedContinuation<Void, Error>) in
        DispatchQueue.global(qos: .userInitiated).async {
            do {
                try runIctoolSync(
                    iconURL: iconURL,
                    outputURL: outputURL,
                    platform: platform,
                    rendition: rendition,
                    size: size,
                    designGeneration: designGeneration
                )
                cont.resume()
            } catch {
                cont.resume(throwing: error)
            }
        }
    }
}

// MARK: - GUI Studio

enum PreviewPlatform: String, CaseIterable, Identifiable {
    case iOS = "iOS"
    case macOS = "macOS"
    var id: String { rawValue }
}

enum PreviewRendition: String, CaseIterable, Identifiable {
    case `default` = "Default"
    case dark = "Dark"
    case mono = "Mono"
    case clearLight = "ClearLight"
    case clearDark = "ClearDark"
    case tintedLight = "TintedLight"
    case tintedDark = "TintedDark"

    var id: String { rawValue }

    var label: String {
        switch self {
        case .default: return "默认"
        case .dark: return "深色"
        case .mono: return "单色"
        case .clearLight: return "浅透明"
        case .clearDark: return "深透明"
        case .tintedLight: return "浅着色"
        case .tintedDark: return "深着色"
        }
    }

    func resolved(for platform: PreviewPlatform) -> String {
        if platform == .macOS && self == .mono {
            return PreviewRendition.clearLight.rawValue
        }
        return rawValue
    }
}

enum StageBackground: String, CaseIterable, Identifiable {
    case lightWallpaper
    case darkWallpaper
    case neutralLight
    case pureDark

    var id: String { rawValue }

    var swatchColor: Color {
        switch self {
        case .lightWallpaper: return Color(red: 0.78, green: 0.72, blue: 0.86)
        case .darkWallpaper: return Color(red: 0.24, green: 0.26, blue: 0.36)
        case .neutralLight: return Color(white: 0.92)
        case .pureDark: return Color(white: 0.11)
        }
    }
}

@MainActor
final class IconStudioModel: ObservableObject {
    @Published var spec: IconSpec
    @Published var savedSpec: IconSpec
    @Published var platform: PreviewPlatform = .iOS
    @Published var rendition: PreviewRendition = .default
    @Published var stageBg: StageBackground = .lightWallpaper
    @Published var showGuides: Bool = false
    @Published var isDraggingStar: Bool = false

    @Published var previewImage: NSImage?
    @Published var isRendering: Bool = false
    @Published var errorMessage: String?
    @Published var toastMessage: String?

    let configURL: URL
    let iconOutputURL: URL
    let scratchDir: URL
    let scratchIconURL: URL
    let scratchPngURL: URL

    private var lastBackdropKey: String = ""
    private var lastShadowKey: String = ""
    private var renderInFlight: Bool = false
    private var pendingHighRes: Bool = false
    private var needsRerender: Bool = false
    private var highResTask: Task<Void, Never>?
    private var toastTask: Task<Void, Never>?

    var hasUnsavedChanges: Bool { spec != savedSpec }

    init(spec: IconSpec, configURL: URL, iconOutputURL: URL) {
        self.spec = spec
        self.savedSpec = spec
        self.configURL = configURL
        self.iconOutputURL = iconOutputURL
        self.scratchDir = FileManager.default.temporaryDirectory
            .appendingPathComponent("pikro-icon-studio-\(ProcessInfo.processInfo.processIdentifier)", isDirectory: true)
        self.scratchIconURL = scratchDir.appendingPathComponent("Preview.icon", isDirectory: true)
        self.scratchPngURL = scratchDir.appendingPathComponent("preview.png")
    }

    func cleanupScratch() {
        try? FileManager.default.removeItem(at: scratchDir)
    }

    func scheduleRender(immediateHighRes: Bool = false) {
        highResTask?.cancel()
        if renderInFlight {
            needsRerender = true
            pendingHighRes = pendingHighRes || immediateHighRes
        } else {
            Task { await runRenderLoop(initialHighRes: immediateHighRes) }
        }
        if !immediateHighRes && !isDraggingStar {
            highResTask = Task { [weak self] in
                try? await Task.sleep(nanoseconds: 320_000_000)
                guard !Task.isCancelled, let self, !self.isDraggingStar else { return }
                self.scheduleRender(immediateHighRes: true)
            }
        }
    }

    private func backdropKey(for s: IconSpec) -> String {
        if s.backdrop.mode == "image" {
            let b = Int(s.borderWidth.rounded())
            return "img|\(s.backdrop.imagePath ?? "")|\(s.backdrop.imageScale)|\(s.backdrop.imageOffsetX)|\(s.backdrop.imageOffsetY)|\(b)"
        }
        return "mesh|\(s.backdrop.meshRotationDeg)"
    }

    private func shadowKey(for s: IconSpec) -> String {
        let m = s.material
        let st = s.star
        return "\(st.centerX)|\(st.centerY)|\(st.outerRadius)|\(st.innerRatio)|\(st.tipRadius)|\(st.valleyRadius)|\(st.rotationDeg)|\(m.dropShadowOpacity)|\(m.dropShadowOffsetX)|\(m.dropShadowOffsetY)|\(m.dropShadowBlur)|\(m.dropShadowSpread)|\(m.shadowKind)|\(formatSRGB(m.bottomColor))"
    }

    private func runRenderLoop(initialHighRes: Bool) async {
        renderInFlight = true
        isRendering = true
        var nextHighRes = initialHighRes

        while true {
            needsRerender = false
            pendingHighRes = false

            let snapshot = spec
            let curPlatform = platform.rawValue
            let curRendition = rendition.resolved(for: platform)
            let renderSize = nextHighRes ? 1024 : 512

            do {
                let bKey = backdropKey(for: snapshot)
                let sKey = shadowKey(for: snapshot)
                let skipBackdrop = (bKey == lastBackdropKey)
                let skipShadow = (sKey == lastShadowKey)
                try writeIconBundle(spec: snapshot, to: scratchIconURL, skipBackdrop: skipBackdrop, skipShadow: skipShadow)
                lastBackdropKey = bKey
                lastShadowKey = sKey

                try await runIctoolAsync(
                    iconURL: scratchIconURL,
                    outputURL: scratchPngURL,
                    platform: curPlatform,
                    rendition: curRendition,
                    size: renderSize
                )

                if let data = try? Data(contentsOf: scratchPngURL),
                   let img = NSImage(data: data) {
                    previewImage = img
                    errorMessage = nil
                }
            } catch {
                errorMessage = error.localizedDescription
            }

            if needsRerender {
                nextHighRes = pendingHighRes
                continue
            }
            break
        }

        renderInFlight = false
        isRendering = false
    }

    func saveAndGenerate() {
        do {
            try spec.save(to: configURL)
            try writeIconBundle(spec: spec, to: iconOutputURL, skipBackdrop: false, skipShadow: false)
            if iconOutputURL.standardizedFileURL == defaultIconOutputURL.standardizedFileURL {
                try runIctoolSync(
                    iconURL: iconOutputURL,
                    outputURL: defaultRenderedIconURL,
                    platform: "iOS",
                    rendition: "Default",
                    size: 1024
                )
            }
            savedSpec = spec
            errorMessage = nil
            showToast("已保存并生成源图标资产")
        } catch {
            errorMessage = error.localizedDescription
        }
    }

    func revertToSaved() {
        spec = savedSpec
        scheduleRender(immediateHighRes: true)
        showToast("已恢复到已保存参数")
    }

    func openInIconComposer() {
        if hasUnsavedChanges {
            saveAndGenerate()
        }
        let appURL = URL(fileURLWithPath: "/Applications/Xcode.app/Contents/Applications/Icon Composer.app")
        let cfg = NSWorkspace.OpenConfiguration()
        NSWorkspace.shared.open([iconOutputURL], withApplicationAt: appURL, configuration: cfg) { _, _ in }
    }

    func pickBackdropImage() {
        let panel = NSOpenPanel()
        panel.allowedContentTypes = [.png, .jpeg, .heic, .tiff, .bmp]
        panel.allowsMultipleSelection = false
        panel.canChooseDirectories = false
        if panel.runModal() == .OK, let url = panel.url {
            applyBackdropImage(url: url)
        }
    }

    func applyBackdropImage(url: URL) {
        spec.backdrop.mode = "image"
        spec.backdrop.imagePath = normalizePathForStorage(url)
        spec.backdrop.imageScale = 1.0
        spec.backdrop.imageOffsetX = 0.0
        spec.backdrop.imageOffsetY = 0.0
        scheduleRender(immediateHighRes: false)
    }

    func exportPNG() {
        let panel = NSSavePanel()
        panel.allowedContentTypes = [.png]
        panel.nameFieldStringValue = "Pikro-AppIcon-\(platform.rawValue)-\(rendition.rawValue).png"
        guard panel.runModal() == .OK, let outURL = panel.url else { return }

        let snapshot = spec
        let curPlatform = platform.rawValue
        let curRendition = rendition.resolved(for: platform)
        Task {
            do {
                try writeIconBundle(spec: snapshot, to: scratchIconURL, skipBackdrop: false, skipShadow: false)
                try await runIctoolAsync(
                    iconURL: scratchIconURL,
                    outputURL: outURL,
                    platform: curPlatform,
                    rendition: curRendition,
                    size: 1024
                )
                showToast("已导出 \(outURL.lastPathComponent)")
            } catch {
                errorMessage = error.localizedDescription
            }
        }
    }

    func nudgeStar(dx: Double, dy: Double) {
        spec.star.centerX = max(0, min(1024, (spec.star.centerX + dx).rounded()))
        spec.star.centerY = max(0, min(1024, (spec.star.centerY + dy).rounded()))
        scheduleRender(immediateHighRes: false)
    }

    private func showToast(_ text: String) {
        toastTask?.cancel()
        toastMessage = text
        toastTask = Task { [weak self] in
            try? await Task.sleep(nanoseconds: 2_200_000_000)
            guard !Task.isCancelled else { return }
            self?.toastMessage = nil
        }
    }
}

// MARK: - SwiftUI Views

struct ColorRGBAHelper {
    static func toColor(_ rgba: [Double]) -> Color {
        let r = rgba.count > 0 ? rgba[0] : 1.0
        let g = rgba.count > 1 ? rgba[1] : 0.85
        let b = rgba.count > 2 ? rgba[2] : 0.0
        return Color(.sRGB, red: r, green: g, blue: b, opacity: 1.0)
    }

    static func updateRGB(_ color: Color, into rgba: inout [Double]) {
        let nsColor = NSColor(color).usingColorSpace(.sRGB) ?? NSColor.systemYellow
        let alpha = rgba.count >= 4 ? rgba[3] : 0.92
        rgba = [
            Double(nsColor.redComponent),
            Double(nsColor.greenComponent),
            Double(nsColor.blueComponent),
            alpha
        ]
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
        step: Double = 0.01,
        format: String = "%.2f",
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
        VStack(alignment: .leading, spacing: 3) {
            HStack {
                Text(label)
                    .font(.system(size: 12, weight: .medium))
                    .foregroundStyle(.secondary)
                    .lineLimit(1)
                Spacer(minLength: 4)
                Text(String(format: format, value) + suffix)
                    .font(.system(size: 11.5, weight: .medium).monospacedDigit())
                    .foregroundStyle(.primary)
                    .lineLimit(1)
            }
            Slider(value: $value, in: range, step: step)
                .controlSize(.small)
        }
        .frame(maxWidth: .infinity, alignment: .leading)
    }
}

struct InspectorSection<Content: View>: View {
    let title: String
    let trailing: String?
    @ViewBuilder let content: () -> Content

    init(_ title: String, trailing: String? = nil, @ViewBuilder content: @escaping () -> Content) {
        self.title = title
        self.trailing = trailing
        self.content = content
    }

    var body: some View {
        VStack(alignment: .leading, spacing: 10) {
            HStack {
                Text(title)
                    .font(.system(size: 12, weight: .semibold))
                    .foregroundStyle(.primary)
                Spacer()
                if let trailing {
                    Text(trailing)
                        .font(.system(size: 11, weight: .medium).monospacedDigit())
                        .foregroundStyle(.secondary)
                }
            }
            content()
        }
        .padding(12)
        .background(
            RoundedRectangle(cornerRadius: 10, style: .continuous)
                .fill(Color(nsColor: .controlBackgroundColor).opacity(0.65))
        )
        .overlay(
            RoundedRectangle(cornerRadius: 10, style: .continuous)
                .strokeBorder(Color.primary.opacity(0.07), lineWidth: 1)
        )
    }
}

struct StageWallpaperView: View {
    let kind: StageBackground

    var body: some View {
        switch kind {
        case .lightWallpaper:
            LinearGradient(
                colors: [
                    Color(red: 0.72, green: 0.78, blue: 0.90),
                    Color(red: 0.88, green: 0.74, blue: 0.80),
                    Color(red: 0.76, green: 0.80, blue: 0.86)
                ],
                startPoint: .topLeading,
                endPoint: .bottomTrailing
            )
        case .darkWallpaper:
            LinearGradient(
                colors: [
                    Color(red: 0.14, green: 0.17, blue: 0.28),
                    Color(red: 0.28, green: 0.17, blue: 0.26),
                    Color(red: 0.12, green: 0.18, blue: 0.24)
                ],
                startPoint: .topLeading,
                endPoint: .bottomTrailing
            )
        case .neutralLight:
            Color(white: 0.93)
        case .pureDark:
            Color(white: 0.10)
        }
    }
}

struct IconGuidesOverlay: View {
    let spec: IconSpec
    let displaySize: CGFloat
    let activeDrag: Bool

    var body: some View {
        let scale = displaySize / 1024.0
        let d = CGFloat(spec.borderWidth) * scale
        let rOut = CGFloat(spec.outerRadius) * scale
        let rIn = CGFloat(spec.innerCornerRadius) * scale
        let starPath = buildRoundedStarCGPath(star: spec.star)
        var t = CGAffineTransform(scaleX: scale, y: scale)
        let scaledStar = starPath.copy(using: &t) ?? starPath

        ZStack {
            if !activeDrag {
                RoundedRectangle(cornerRadius: rOut, style: .continuous)
                    .stroke(Color.cyan.opacity(0.55), style: StrokeStyle(lineWidth: 1, dash: [4, 4]))
                    .frame(width: displaySize, height: displaySize)

                RoundedRectangle(cornerRadius: rIn, style: .continuous)
                    .stroke(Color.cyan.opacity(0.75), style: StrokeStyle(lineWidth: 1, dash: [4, 4]))
                    .frame(width: displaySize - 2 * d, height: displaySize - 2 * d)
            }

            Path(scaledStar)
                .stroke(
                    Color.yellow.opacity(activeDrag ? 0.95 : 0.75),
                    style: StrokeStyle(lineWidth: activeDrag ? 1.5 : 1.0, dash: [5, 3])
                )
                .frame(width: displaySize, height: displaySize)
        }
        .allowsHitTesting(false)
    }
}

struct IconStudioView: View {
    @ObservedObject var model: IconStudioModel
    @State private var dragStartCenter: CGPoint?
    @State private var isDropTargeted: Bool = false

    private let mainDisplaySize: CGFloat = 440

    var body: some View {
        HStack(spacing: 0) {
            stagePane
                .frame(minWidth: 560, maxWidth: .infinity, maxHeight: .infinity)
                .clipped()
            Divider()
            inspectorPane
                .frame(width: 360)
                .frame(maxHeight: .infinity)
        }
        .frame(minWidth: 920, maxWidth: .infinity, minHeight: 680, maxHeight: .infinity)
        .onAppear {
            model.scheduleRender(immediateHighRes: true)
        }
        .onChange(of: model.spec) { _, _ in
            NSApp.mainWindow?.isDocumentEdited = model.hasUnsavedChanges
            model.scheduleRender(immediateHighRes: false)
        }
        .onChange(of: model.savedSpec) { _, _ in
            NSApp.mainWindow?.isDocumentEdited = model.hasUnsavedChanges
        }
        .onChange(of: model.platform) { _, _ in
            model.scheduleRender(immediateHighRes: true)
        }
        .onChange(of: model.rendition) { _, _ in
            model.scheduleRender(immediateHighRes: true)
        }
    }

    private var stagePane: some View {
        ZStack {
            StageWallpaperView(kind: model.stageBg)
                .ignoresSafeArea()

            VStack(spacing: 18) {
                stageToolbar
                    .padding(.top, 14)

                Spacer(minLength: 4)

                mainCanvas

                multiSizeStrip

                Spacer(minLength: 10)
            }
            .padding(.horizontal, 20)

            if let toast = model.toastMessage {
                VStack {
                    HStack(spacing: 6) {
                        Image(systemName: "checkmark.circle.fill")
                            .foregroundStyle(.green)
                        Text(toast)
                            .font(.system(size: 12, weight: .medium))
                    }
                    .padding(.horizontal, 12)
                    .padding(.vertical, 7)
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
                        model.applyBackdropImage(url: url)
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
            Picker("", selection: $model.platform) {
                ForEach(PreviewPlatform.allCases) { p in
                    Text(p.rawValue).tag(p)
                }
            }
            .pickerStyle(.segmented)
            .labelsHidden()
            .frame(width: 132)

            Picker("", selection: $model.rendition) {
                ForEach(PreviewRendition.allCases) { r in
                    Text(r.label).tag(r)
                }
            }
            .labelsHidden()
            .frame(width: 96)

            Divider()
                .frame(height: 16)

            HStack(spacing: 6) {
                ForEach(StageBackground.allCases) { bg in
                    Button {
                        model.stageBg = bg
                    } label: {
                        Circle()
                            .fill(bg.swatchColor)
                            .frame(width: 16, height: 16)
                            .overlay(
                                Circle()
                                    .strokeBorder(
                                        model.stageBg == bg ? Color.accentColor : Color.primary.opacity(0.25),
                                        lineWidth: model.stageBg == bg ? 2 : 1
                                    )
                            )
                    }
                    .buttonStyle(.plain)
                }
            }

            Divider()
                .frame(height: 16)

            Button {
                model.showGuides.toggle()
            } label: {
                Image(systemName: "viewfinder")
                    .font(.system(size: 13, weight: .medium))
                    .foregroundStyle(model.showGuides ? Color.accentColor : Color.primary)
            }
            .buttonStyle(.plain)
            .help("辅助线")

            if model.isRendering {
                ProgressView()
                    .controlSize(.small)
                    .scaleEffect(0.72)
                    .frame(width: 14, height: 14)
            } else {
                Color.clear.frame(width: 14, height: 14)
            }
        }
        .padding(.horizontal, 12)
        .padding(.vertical, 7)
        .background(.regularMaterial, in: Capsule())
        .shadow(color: .black.opacity(0.12), radius: 8, y: 2)
    }

    private var mainCanvas: some View {
        ZStack {
            if let img = model.previewImage {
                Image(nsImage: img)
                    .resizable()
                    .interpolation(.high)
                    .frame(width: mainDisplaySize, height: mainDisplaySize)
                    .shadow(color: .black.opacity(0.24), radius: 22, y: 12)
            } else {
                RoundedRectangle(cornerRadius: mainDisplaySize * 0.26, style: .continuous)
                    .fill(.regularMaterial)
                    .frame(width: mainDisplaySize, height: mainDisplaySize)
                    .overlay(ProgressView())
            }

            if model.showGuides || model.isDraggingStar {
                IconGuidesOverlay(
                    spec: model.spec,
                    displaySize: mainDisplaySize,
                    activeDrag: model.isDraggingStar
                )
            }
        }
        .frame(width: mainDisplaySize, height: mainDisplaySize)
        .contentShape(Rectangle())
        .gesture(
            DragGesture(minimumDistance: 1)
                .onChanged { value in
                    if dragStartCenter == nil {
                        dragStartCenter = CGPoint(x: model.spec.star.centerX, y: model.spec.star.centerY)
                        model.isDraggingStar = true
                    }
                    guard let start = dragStartCenter else { return }
                    let ratio = 1024.0 / Double(mainDisplaySize)
                    model.spec.star.centerX = max(0, min(1024, (Double(start.x) + Double(value.translation.width) * ratio).rounded()))
                    model.spec.star.centerY = max(0, min(1024, (Double(start.y) + Double(value.translation.height) * ratio).rounded()))
                }
                .onEnded { _ in
                    dragStartCenter = nil
                    model.isDraggingStar = false
                    model.scheduleRender(immediateHighRes: true)
                }
        )
    }

    private var multiSizeStrip: some View {
        HStack(alignment: .bottom, spacing: 20) {
            ForEach([128, 64, 32, 16], id: \.self) { px in
                VStack(spacing: 5) {
                    if let img = model.previewImage {
                        Image(nsImage: img)
                            .resizable()
                            .interpolation(.high)
                            .frame(width: CGFloat(px), height: CGFloat(px))
                            .shadow(color: .black.opacity(0.18), radius: px >= 64 ? 6 : 2, y: px >= 64 ? 3 : 1)
                    } else {
                        Color.clear.frame(width: CGFloat(px), height: CGFloat(px))
                    }
                    Text("\(px)")
                        .font(.system(size: 10.5, weight: .medium).monospacedDigit())
                        .foregroundStyle(model.stageBg == .neutralLight ? Color.black.opacity(0.55) : Color.white.opacity(0.75))
                }
            }
        }
        .padding(.horizontal, 18)
        .padding(.vertical, 10)
        .background(.ultraThinMaterial.opacity(0.65), in: RoundedRectangle(cornerRadius: 14, style: .continuous))
    }

    private var inspectorPane: some View {
        VStack(spacing: 0) {
            ScrollView {
                VStack(spacing: 12) {
                    frameSection
                    starSection
                    materialSection
                    shadowSection
                    backdropSection
                    darkAppearanceSection
                    tintedAppearanceSection
                }
                .padding(14)
            }

            Divider()

            bottomActionBar
                .padding(12)
        }
        .background(Color(nsColor: .windowBackgroundColor))
    }

    private var frameSection: some View {
        InspectorSection(
            "边框",
            trailing: String(format: "R %.1f", model.spec.innerCornerRadius)
        ) {
            Toggle("使用系统颜色", isOn: $model.spec.useSystemFrameColor)
                .toggleStyle(.switch)
                .controlSize(.mini)
                .font(.system(size: 12, weight: .medium))
            ParamSlider(
                "边框宽度",
                value: $model.spec.borderWidth,
                in: 0...266,
                step: 1,
                format: "%.0f",
                suffix: " px"
            )
        }
    }

    private var starSection: some View {
        InspectorSection(
            "五角星",
            trailing: String(format: "(%.0f, %.0f)", model.spec.star.centerX, model.spec.star.centerY)
        ) {
            HStack(spacing: 10) {
                ParamSlider("X", value: $model.spec.star.centerX, in: 120...960, step: 1, format: "%.0f")
                ParamSlider("Y", value: $model.spec.star.centerY, in: 120...960, step: 1, format: "%.0f")
            }
            ParamSlider("旋转角度", value: $model.spec.star.rotationDeg, in: -180...180, step: 0.5, format: "%.1f", suffix: "°")
            ParamSlider("外半径", value: $model.spec.star.outerRadius, in: 80...400, step: 1, format: "%.0f", suffix: " px")
            ParamSlider("内凹比", value: $model.spec.star.innerRatio, in: 0.25...0.72, step: 0.01, format: "%.2f")
            HStack(spacing: 10) {
                ParamSlider("星尖圆角", value: $model.spec.star.tipRadius, in: 0...70, step: 1, format: "%.0f")
                ParamSlider("星谷圆角", value: $model.spec.star.valleyRadius, in: 0...70, step: 1, format: "%.0f")
            }
        }
    }

    private var materialSection: some View {
        let topColorBinding = Binding<Color>(
            get: { ColorRGBAHelper.toColor(model.spec.material.topColor) },
            set: { ColorRGBAHelper.updateRGB($0, into: &model.spec.material.topColor) }
        )
        let botColorBinding = Binding<Color>(
            get: { ColorRGBAHelper.toColor(model.spec.material.bottomColor) },
            set: { ColorRGBAHelper.updateRGB($0, into: &model.spec.material.bottomColor) }
        )
        let topAlphaBinding = Binding<Double>(
            get: { model.spec.material.topAlpha },
            set: { model.spec.material.topAlpha = $0 }
        )
        let botAlphaBinding = Binding<Double>(
            get: { model.spec.material.bottomAlpha },
            set: { model.spec.material.bottomAlpha = $0 }
        )

        return InspectorSection("液态玻璃") {
            HStack(spacing: 12) {
                HStack(spacing: 6) {
                    Text("顶色")
                        .font(.system(size: 12, weight: .medium))
                        .foregroundStyle(.secondary)
                    ColorPicker("", selection: topColorBinding, supportsOpacity: false)
                        .labelsHidden()
                }
                HStack(spacing: 6) {
                    Text("底色")
                        .font(.system(size: 12, weight: .medium))
                        .foregroundStyle(.secondary)
                    ColorPicker("", selection: botColorBinding, supportsOpacity: false)
                        .labelsHidden()
                }
                Spacer()
                Toggle("高光", isOn: $model.spec.material.specular)
                    .toggleStyle(.switch)
                    .controlSize(.mini)
                    .font(.system(size: 12, weight: .medium))
            }

            HStack(spacing: 10) {
                ParamSlider("顶色不透明", value: topAlphaBinding, in: 0...1, step: 0.01)
                ParamSlider("底色不透明", value: botAlphaBinding, in: 0...1, step: 0.01)
            }
            ParamSlider("折射强度", value: $model.spec.material.refractStrength, in: 0...1, step: 0.01)
            ParamSlider("折射深度", value: $model.spec.material.refractDepth, in: 0...1, step: 0.01)
            ParamSlider("模糊度", value: $model.spec.material.blurMaterial, in: 0...1, step: 0.01)
            ParamSlider("半透度", value: $model.spec.material.translucency, in: 0...1, step: 0.01)
        }
    }

    private var shadowSection: some View {
        InspectorSection("投影") {
            HStack {
                Text("阴影色")
                    .font(.system(size: 12, weight: .medium))
                    .foregroundStyle(.secondary)
                Spacer()
                Picker("", selection: $model.spec.material.shadowKind) {
                    Text("图层色").tag("layer-color")
                    Text("中性灰").tag("neutral")
                }
                .pickerStyle(.segmented)
                .labelsHidden()
                .frame(width: 150)
            }
            ParamSlider("原生接触影", value: $model.spec.material.shadowOpacity, in: 0...1, step: 0.01)
            ParamSlider("自定义投影", value: $model.spec.material.dropShadowOpacity, in: 0...1, step: 0.01)
            if model.spec.material.dropShadowOpacity > 0.001 {
                HStack(spacing: 10) {
                    ParamSlider("水平距离", value: $model.spec.material.dropShadowOffsetX, in: -80...80, step: 1, format: "%.0f", suffix: " px")
                    ParamSlider("垂直距离", value: $model.spec.material.dropShadowOffsetY, in: -80...80, step: 1, format: "%.0f", suffix: " px")
                }
                HStack(spacing: 10) {
                    ParamSlider("扩散模糊", value: $model.spec.material.dropShadowBlur, in: 0...120, step: 1, format: "%.0f", suffix: " px")
                    ParamSlider("扩张半径", value: $model.spec.material.dropShadowSpread, in: -30...40, step: 1, format: "%.0f", suffix: " px")
                }
            }
        }
    }

    private var darkAppearanceSection: some View {
        let darkTopBinding = Binding<Color>(
            get: { ColorRGBAHelper.toColor(model.spec.appearances.dark.frameTopColor) },
            set: { ColorRGBAHelper.updateRGB($0, into: &model.spec.appearances.dark.frameTopColor) }
        )
        let darkBotBinding = Binding<Color>(
            get: { ColorRGBAHelper.toColor(model.spec.appearances.dark.frameBottomColor) },
            set: { ColorRGBAHelper.updateRGB($0, into: &model.spec.appearances.dark.frameBottomColor) }
        )

        return InspectorSection("深色适配") {
            HStack {
                Toggle("启用深色外框", isOn: $model.spec.appearances.dark.enabled)
                    .toggleStyle(.switch)
                    .controlSize(.mini)
                    .font(.system(size: 12, weight: .medium))
                Spacer()
                if model.spec.appearances.dark.enabled && !model.spec.useSystemFrameColor {
                    ColorPicker("", selection: darkTopBinding, supportsOpacity: false)
                        .labelsHidden()
                    ColorPicker("", selection: darkBotBinding, supportsOpacity: false)
                        .labelsHidden()
                }
            }
            if model.spec.appearances.dark.enabled {
                ParamSlider("画面亮度", value: $model.spec.appearances.dark.backdropOpacity, in: 0.2...1, step: 0.01)
                ParamSlider("星星亮度", value: $model.spec.appearances.dark.starOpacity, in: 0.2...1, step: 0.01)
            }
        }
    }

    private var tintedAppearanceSection: some View {
        InspectorSection("单色 / 透明适配") {
            Toggle("启用层次分层", isOn: $model.spec.appearances.tinted.enabled)
                .toggleStyle(.switch)
                .controlSize(.mini)
                .font(.system(size: 12, weight: .medium))
            if model.spec.appearances.tinted.enabled {
                ParamSlider("外框明度", value: $model.spec.appearances.tinted.frameBrightness, in: 0...1, step: 0.01)
                ParamSlider("画面明度", value: $model.spec.appearances.tinted.backdropOpacity, in: 0...1, step: 0.01)
                ParamSlider("星星明度", value: $model.spec.appearances.tinted.starBrightness, in: 0.2...1, step: 0.01)
            }
        }
    }

    private var backdropSection: some View {
        InspectorSection("中心画面") {
            Picker("", selection: $model.spec.backdrop.mode) {
                Text("柔光渐变").tag("mesh")
                Text("本地图片").tag("image")
            }
            .pickerStyle(.segmented)
            .labelsHidden()

            if model.spec.backdrop.mode == "mesh" {
                ParamSlider("渐变旋转", value: $model.spec.backdrop.meshRotationDeg, in: 0...360, step: 1, format: "%.0f", suffix: "°")
                HStack(spacing: 6) {
                    ForEach([0.0, 90.0, 180.0, 270.0], id: \.self) { deg in
                        Button("\(Int(deg))°") {
                            model.spec.backdrop.meshRotationDeg = deg
                        }
                        .controlSize(.small)
                        .buttonStyle(.bordered)
                        .frame(maxWidth: .infinity)
                    }
                }
            } else {
                HStack(spacing: 8) {
                    Text(model.spec.backdrop.imagePath.map { URL(fileURLWithPath: $0).lastPathComponent } ?? "未选择")
                        .font(.system(size: 11.5))
                        .foregroundStyle(model.spec.backdrop.imagePath == nil ? .secondary : .primary)
                        .lineLimit(1)
                        .truncationMode(.middle)
                    Spacer()
                    Button("选择…") {
                        model.pickBackdropImage()
                    }
                    .controlSize(.small)
                }

                if model.spec.backdrop.imagePath != nil {
                    ParamSlider("缩放", value: $model.spec.backdrop.imageScale, in: 0.5...3.0, step: 0.02, format: "%.2f", suffix: "×")
                    HStack(spacing: 10) {
                        ParamSlider("水平", value: $model.spec.backdrop.imageOffsetX, in: -0.5...0.5, step: 0.01)
                        ParamSlider("垂直", value: $model.spec.backdrop.imageOffsetY, in: -0.5...0.5, step: 0.01)
                    }
                }
            }
        }
    }

    private var bottomActionBar: some View {
        HStack(spacing: 8) {
            Button {
                model.revertToSaved()
            } label: {
                Image(systemName: "arrow.uturn.backward")
            }
            .disabled(!model.hasUnsavedChanges)
            .help("恢复已保存参数")

            Button {
                model.openInIconComposer()
            } label: {
                Image(systemName: "arrow.up.forward.app")
            }
            .help("在 Icon Composer 中打开")

            Button("导出 PNG") {
                model.exportPNG()
            }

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
final class StudioAppDelegate: NSObject, NSApplicationDelegate {
    let model: IconStudioModel
    var window: NSWindow?
    private var keyMonitor: Any?

    init(model: IconStudioModel) {
        self.model = model
    }

    func applicationDidFinishLaunching(_ notification: Notification) {
        setupMainMenu()

        let win = NSWindow(
            contentRect: NSRect(x: 0, y: 0, width: 1120, height: 740),
            styleMask: [.titled, .closable, .miniaturizable, .resizable],
            backing: .buffered,
            defer: false
        )
        win.title = "Pikro Icon Studio"
        win.minSize = NSSize(width: 960, height: 680)
        let hostingController = NSHostingController(rootView: IconStudioView(model: model))
        hostingController.sizingOptions = []
        win.contentViewController = hostingController
        win.setContentSize(NSSize(width: 1120, height: 740))
        win.center()
        win.makeKeyAndOrderFront(nil)
        self.window = win

        keyMonitor = NSEvent.addLocalMonitorForEvents(matching: .keyDown) { [weak self] event in
            guard let self else { return event }
            if let responder = self.window?.firstResponder, responder is NSTextView {
                return event
            }
            let step: Double = event.modifierFlags.contains(.shift) ? 10.0 : 2.0
            switch event.keyCode {
            case 123: self.model.nudgeStar(dx: -step, dy: 0); return nil
            case 124: self.model.nudgeStar(dx: step, dy: 0); return nil
            case 125: self.model.nudgeStar(dx: 0, dy: step); return nil
            case 126: self.model.nudgeStar(dx: 0, dy: -step); return nil
            default: return event
            }
        }

        NSApp.activate(ignoringOtherApps: true)
    }

    func applicationShouldTerminateAfterLastWindowClosed(_ sender: NSApplication) -> Bool {
        true
    }

    func applicationWillTerminate(_ notification: Notification) {
        if let keyMonitor {
            NSEvent.removeMonitor(keyMonitor)
        }
        model.cleanupScratch()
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
        appMenu.addItem(withTitle: "退出 Pikro Icon Studio", action: #selector(NSApplication.terminate(_:)), keyEquivalent: "q")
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
func launchStudio(spec: IconSpec, configURL: URL, iconOutputURL: URL) {
    let app = NSApplication.shared
    app.setActivationPolicy(.regular)
    let model = IconStudioModel(spec: spec, configURL: configURL, iconOutputURL: iconOutputURL)
    let delegate = StudioAppDelegate(model: model)
    app.delegate = delegate
    withExtendedLifetime(delegate) {
        app.run()
    }
}

// MARK: - CLI Entry

func printUsage() {
    print("""
    用法: swift Tools/generate-apple-icon-source.swift [选项]
      --gui / --studio      启动原生 macOS 可视化调参窗口（实时调用 ictool 渲染）
      --config <path>       源参数 JSON（默认 Assets/app-icon-source.json）
      --out <path>          输出 .icon 目录（默认 Assets/AppIcon.icon）
      --render <path>       可选：导出 1024×1024 预览 PNG
      --save-config         将本次 CLI 覆写参数写回源参数 JSON

    可选参数覆写（不传则使用源参数 JSON）：
      --border <px>         白框宽度
      --star-x / --star-y   五角星中心坐标
      --star-r <px>         五角星外半径
      --star-inner <ratio>  五角星内凹比
      --tip-r / --valley-r  星尖 / 星谷圆角半径
      --rot <deg>           五角星旋转角度
      --star-alpha <0..1>   同时设置顶/底色不透明度
      --top-alpha <0..1>    顶色不透明度
      --bottom-alpha <0..1> 底色不透明度
      --translucency <0..1> 半透度
      --blur <0..1>         磨砂模糊度
      --strength <0..1>     折射强度
      --depth <0..1>        折射深度
      --shadow <0..1>       原生接触影不透明度
      --drop-shadow <0..1>  自定义投影不透明度
      --shadow-x / --shadow-y  自定义投影水平/垂直距离
      --shadow-blur <px>    自定义投影扩散模糊半径
      --shadow-spread <px>  自定义投影扩张半径
      --mesh-rot <deg>      渐变背景顺时针旋转角度
      --image <path>        替换中心画面为本地图片
    """)
}

var launchGUI = false
var configURL = defaultConfigURL
var outputURL = defaultIconOutputURL
var renderOutPath: String? = nil
var saveConfigFromCLI = false

var rawArgs = Array(CommandLine.arguments.dropFirst())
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
        outputURL = URL(fileURLWithPath: rawArgs[idx + 1])
        idx += 2
    } else if arg == "--render", idx + 1 < rawArgs.count {
        renderOutPath = rawArgs[idx + 1]
        idx += 2
    } else if arg == "--save-config" {
        saveConfigFromCLI = true
        idx += 1
    } else {
        idx += 1
    }
}

var spec: IconSpec
if FileManager.default.fileExists(atPath: configURL.path) {
    spec = try IconSpec.load(from: configURL)
} else {
    spec = IconSpec()
}

// 应用 CLI 单项参数覆写
idx = 0
while idx < rawArgs.count {
    let arg = rawArgs[idx]
    func nextVal() -> String? {
        guard idx + 1 < rawArgs.count else { return nil }
        idx += 2
        return rawArgs[idx - 1]
    }
    switch arg {
    case "--gui", "--studio", "--save-config":
        idx += 1
    case "--config", "--out", "--render":
        idx += 2
    case "--border": if let v = nextVal(), let d = Double(v) { spec.borderWidth = d }
    case "--star-x": if let v = nextVal(), let d = Double(v) { spec.star.centerX = d }
    case "--star-y": if let v = nextVal(), let d = Double(v) { spec.star.centerY = d }
    case "--star-r": if let v = nextVal(), let d = Double(v) { spec.star.outerRadius = d }
    case "--star-inner": if let v = nextVal(), let d = Double(v) { spec.star.innerRatio = d }
    case "--tip-r": if let v = nextVal(), let d = Double(v) { spec.star.tipRadius = d }
    case "--valley-r": if let v = nextVal(), let d = Double(v) { spec.star.valleyRadius = d }
    case "--rot": if let v = nextVal(), let d = Double(v) { spec.star.rotationDeg = d }
    case "--translucency": if let v = nextVal(), let d = Double(v) { spec.material.translucency = d }
    case "--blur": if let v = nextVal(), let d = Double(v) { spec.material.blurMaterial = d }
    case "--strength": if let v = nextVal(), let d = Double(v) { spec.material.refractStrength = d }
    case "--depth": if let v = nextVal(), let d = Double(v) { spec.material.refractDepth = d }
    case "--shadow": if let v = nextVal(), let d = Double(v) { spec.material.shadowOpacity = d }
    case "--drop-shadow": if let v = nextVal(), let d = Double(v) { spec.material.dropShadowOpacity = d }
    case "--shadow-x": if let v = nextVal(), let d = Double(v) { spec.material.dropShadowOffsetX = d }
    case "--shadow-y": if let v = nextVal(), let d = Double(v) { spec.material.dropShadowOffsetY = d }
    case "--shadow-blur": if let v = nextVal(), let d = Double(v) { spec.material.dropShadowBlur = d }
    case "--shadow-spread": if let v = nextVal(), let d = Double(v) { spec.material.dropShadowSpread = d }
    case "--star-alpha": if let v = nextVal(), let d = Double(v) { spec.material.fillAlpha = d }
    case "--top-alpha": if let v = nextVal(), let d = Double(v) { spec.material.topAlpha = d }
    case "--bottom-alpha": if let v = nextVal(), let d = Double(v) { spec.material.bottomAlpha = d }
    case "--mesh-rot": if let v = nextVal(), let d = Double(v) { spec.backdrop.meshRotationDeg = d }
    case "--image":
        if let v = nextVal() {
            spec.backdrop.mode = "image"
            spec.backdrop.imagePath = normalizePathForStorage(URL(fileURLWithPath: v))
        }
    default:
        fputs("未知参数：\(arg)\n", stderr)
        printUsage()
        exit(2)
    }
}

if launchGUI {
    MainActor.assumeIsolated {
        launchStudio(spec: spec, configURL: configURL, iconOutputURL: outputURL)
    }
} else {
    try MainActor.assumeIsolated {
        if saveConfigFromCLI || !FileManager.default.fileExists(atPath: configURL.path) {
            try spec.save(to: configURL)
        }
        try writeIconBundle(spec: spec, to: outputURL, skipBackdrop: false, skipShadow: false)
        print("已生成源图标包：\(outputURL.path)")
        if outputURL.standardizedFileURL == defaultIconOutputURL.standardizedFileURL {
            try runIctoolSync(
                iconURL: outputURL,
                outputURL: defaultRenderedIconURL,
                platform: "iOS",
                rendition: "Default",
                size: 1024
            )
            print("已导出成品源图：\(defaultRenderedIconURL.path)")
        }
        if let renderOutPath {
            let out = URL(fileURLWithPath: renderOutPath)
            try runIctoolSync(iconURL: outputURL, outputURL: out, platform: "iOS", rendition: "Default", size: 1024)
            print("已导出预览图：\(out.path)")
        }
    }
}
