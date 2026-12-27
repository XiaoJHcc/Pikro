#!/usr/bin/env python3
"""由 Assets/pikro-wordmark.svg、Assets/pikro-ai-wordmark.svg 与 Assets/icon-rendered.png
生成全平台文字版 Logo 矢量定义、Web 矢量模块、移动端 Splash Screen 与关于页品牌资产。

用法：
  python3 Tools/generate-wordmark-assets.py          # 重新生成全部产物
  python3 Tools/generate-wordmark-assets.py --check  # 只校验产物是否与源资产一致，不一致退出码 1
"""

from __future__ import annotations

import argparse
import io
import math
import re
import xml.etree.ElementTree as ET
from dataclasses import dataclass
from pathlib import Path

try:
    from PIL import Image, ImageCms, PngImagePlugin
except ImportError as error:
    raise SystemExit("文字 Logo 资产生成需要 Pillow：python3 -m pip install Pillow") from error

ROOT = Path(__file__).resolve().parent.parent
STANDARD_SVG = ROOT / "Assets/pikro-wordmark.svg"
AI_SVG = ROOT / "Assets/pikro-ai-wordmark.svg"
RENDERED_ICON = ROOT / "Assets/icon-rendered.png"

TARGET_CS = ROOT / "PhotoViewer/Core/Design/BrandWordmark.g.cs"
TARGET_WEB = ROOT / "PhotoViewer.Web/src/wordmark.g.js"
IOS_RESOURCES = ROOT / "PhotoViewer.iOS/Resources"
ANDROID_RESOURCES = ROOT / "PhotoViewer.Android/Resources"
ANDROID_SPLASH_ASSETS = ROOT / "PhotoViewer.Android/SplashAssets"

# 主屏与启动屏文字 Logo 基准色：color.text.primary (#EEEEEE)
WORDMARK_HEX = "#EEEEEE"
WORDMARK_RGB = (0xEE, 0xEE, 0xEE)

# iOS 启动屏基准高度（pt）：标准版与 AI 版字形视觉高度保持一致
IOS_LAUNCH_HEIGHT_PT = 34.0
IOS_ABOUT_ICON_PT = 80

# Android 12+ Splash Screen 288dp 画布，安全圆直径 160dp；预留余量后字标净宽控制在安全圆内
ANDROID_SPLASH_CANVAS_DP = 288.0
ANDROID_SPLASH_SAFE_WIDTH_STANDARD_DP = 152.0
ANDROID_SPLASH_SAFE_WIDTH_AI_DP = 156.0
ANDROID_LEGACY_HEIGHT_DP = 34.0

SRGB_PROFILE = ImageCms.createProfile("sRGB")
PNG_SRGB_RENDERING_INTENT = b"\x00"

TOKEN_RE = re.compile(r"[MLCZmlcz]|[-+]?(?:\d*\.\d+|\d+)(?:[eE][-+]?\d+)?")


@dataclass(frozen=True)
class PathCommand:
    op: str  # 'M', 'L', 'C', 'Z'
    coords: tuple[float, ...]


@dataclass(frozen=True)
class ParsedWordmark:
    width: float
    height: float
    paths: tuple[tuple[PathCommand, ...], ...]


def parse_svg_path_d(d: str) -> tuple[PathCommand, ...]:
    tokens = TOKEN_RE.findall(d)
    commands: list[PathCommand] = []
    i = 0
    current_op: str | None = None
    while i < len(tokens):
        tok = tokens[i]
        if tok in ("M", "L", "C", "Z"):
            current_op = tok
            i += 1
            if current_op == "Z":
                commands.append(PathCommand("Z", ()))
                continue
        elif current_op is None:
            raise ValueError(f"无法解析 SVG 路径标记：{tok!r}")

        if current_op == "M":
            x, y = float(tokens[i]), float(tokens[i + 1])
            commands.append(PathCommand("M", (x, y)))
            i += 2
            current_op = "L"
        elif current_op == "L":
            x, y = float(tokens[i]), float(tokens[i + 1])
            commands.append(PathCommand("L", (x, y)))
            i += 2
        elif current_op == "C":
            vals = tuple(float(tokens[i + k]) for k in range(6))
            commands.append(PathCommand("C", vals))
            i += 6
        else:
            raise ValueError(f"暂不支持的 SVG 路径命令：{current_op!r}")
    return tuple(commands)


def cubic_extrema_1d(p0: float, p1: float, p2: float, p3: float) -> tuple[float, float]:
    values = [p0, p3]
    a = -3.0 * p0 + 9.0 * p1 - 9.0 * p2 + 3.0 * p3
    b = 6.0 * p0 - 12.0 * p1 + 6.0 * p2
    c = -3.0 * p0 + 3.0 * p1

    def eval_cubic(t: float) -> float:
        mt = 1.0 - t
        return (mt**3) * p0 + 3.0 * (mt**2) * t * p1 + 3.0 * mt * (t**2) * p2 + (t**3) * p3

    if abs(a) < 1e-12:
        if abs(b) > 1e-12:
            t = -c / b
            if 0.0 < t < 1.0:
                values.append(eval_cubic(t))
    else:
        disc = b * b - 4.0 * a * c
        if disc >= 0.0:
            sqrt_d = math.sqrt(disc)
            for t in ((-b - sqrt_d) / (2.0 * a), (-b + sqrt_d) / (2.0 * a)):
                if 0.0 < t < 1.0:
                    values.append(eval_cubic(t))
    return min(values), max(values)


def parse_wordmark_svg(path: Path) -> ParsedWordmark:
    if not path.is_file():
        raise ValueError(f"缺少文字 Logo 源 SVG：{path.relative_to(ROOT).as_posix()}")
    root = ET.fromstring(path.read_text(encoding="utf-8"))
    raw_paths: list[tuple[PathCommand, ...]] = []
    for elem in root.iter():
        if elem.tag.endswith("path") and (d := elem.attrib.get("d")):
            raw_paths.append(parse_svg_path_d(d))
    if not raw_paths:
        raise ValueError(f"SVG 不包含任何 path：{path.relative_to(ROOT).as_posix()}")

    min_x = float("inf")
    min_y = float("inf")
    max_x = float("-inf")
    max_y = float("-inf")

    for cmds in raw_paths:
        cx = cy = 0.0
        for cmd in cmds:
            if cmd.op in ("M", "L"):
                x, y = cmd.coords
                min_x, max_x = min(min_x, x), max(max_x, x)
                min_y, max_y = min(min_y, y), max(max_y, y)
                cx, cy = x, y
            elif cmd.op == "C":
                x1, y1, x2, y2, x3, y3 = cmd.coords
                bx0, bx1 = cubic_extrema_1d(cx, x1, x2, x3)
                by0, by1 = cubic_extrema_1d(cy, y1, y2, y3)
                min_x, max_x = min(min_x, bx0), max(max_x, bx1)
                min_y, max_y = min(min_y, by0), max(max_y, by1)
                cx, cy = x3, y3

    # 平移归一化到紧边界 (0, 0) .. (width, height)，使任意目标高度即精确视觉字形高度。
    normalized: list[tuple[PathCommand, ...]] = []
    for cmds in raw_paths:
        shifted: list[PathCommand] = []
        for cmd in cmds:
            if cmd.op in ("M", "L"):
                x, y = cmd.coords
                shifted.append(PathCommand(cmd.op, (x - min_x, y - min_y)))
            elif cmd.op == "C":
                x1, y1, x2, y2, x3, y3 = cmd.coords
                shifted.append(
                    PathCommand(
                        "C",
                        (x1 - min_x, y1 - min_y, x2 - min_x, y2 - min_y, x3 - min_x, y3 - min_y),
                    )
                )
            else:
                shifted.append(cmd)
        normalized.append(tuple(shifted))

    return ParsedWordmark(
        width=round(max_x - min_x, 4),
        height=round(max_y - min_y, 4),
        paths=tuple(normalized),
    )


def format_num(value: float, digits: int = 2) -> str:
    text = f"{value:.{digits}f}".rstrip("0").rstrip(".")
    return "0" if text in ("", "-0") else text


def commands_to_svg_d(
    cmds: tuple[PathCommand, ...],
    scale: float = 1.0,
    offset_x: float = 0.0,
    offset_y: float = 0.0,
    digits: int = 2,
) -> str:
    parts: list[str] = []
    for cmd in cmds:
        if cmd.op == "Z":
            parts.append("Z")
        elif cmd.op in ("M", "L"):
            x = cmd.coords[0] * scale + offset_x
            y = cmd.coords[1] * scale + offset_y
            parts.append(f"{cmd.op}{format_num(x, digits)} {format_num(y, digits)}")
        elif cmd.op == "C":
            x1, y1, x2, y2, x3, y3 = cmd.coords
            parts.append(
                "C"
                + " ".join(
                    format_num(v, digits)
                    for v in (
                        x1 * scale + offset_x,
                        y1 * scale + offset_y,
                        x2 * scale + offset_x,
                        y2 * scale + offset_y,
                        x3 * scale + offset_x,
                        y3 * scale + offset_y,
                    )
                )
            )
    return " ".join(parts)


def rasterize_wordmark_png(
    wordmark: ParsedWordmark,
    target_height_px: int,
    rgb: tuple[int, int, int] = WORDMARK_RGB,
    supersample: int = 4,
) -> bytes:
    """使用精确 nonzero 绕数扫描线 + 超采样将矢量文字 Logo 光栅化为带标准 sRGB 标签的透明底 PNG。"""
    scale_final = target_height_px / wordmark.height
    target_width_px = max(1, round(wordmark.width * scale_final))

    # 留 1px 抗锯齿外边，避免边缘采样被画布截断。
    pad = 1
    out_w = target_width_px + pad * 2
    out_h = target_height_px + pad * 2
    ss_w = out_w * supersample
    ss_h = out_h * supersample
    scale = scale_final * supersample
    off = pad * supersample

    # 将每个子路径离散为有向边 (x0, y0, x1, y1)
    edges: list[tuple[float, float, float, float]] = []
    curve_steps = 28
    for cmds in wordmark.paths:
        sx = sy = cx = cy = 0.0
        for cmd in cmds:
            if cmd.op == "M":
                sx = cx = cmd.coords[0] * scale + off
                sy = cy = cmd.coords[1] * scale + off
            elif cmd.op == "L":
                nx = cmd.coords[0] * scale + off
                ny = cmd.coords[1] * scale + off
                if ny != cy:
                    edges.append((cx, cy, nx, ny))
                cx, cy = nx, ny
            elif cmd.op == "C":
                x1 = cmd.coords[0] * scale + off
                y1 = cmd.coords[1] * scale + off
                x2 = cmd.coords[2] * scale + off
                y2 = cmd.coords[3] * scale + off
                x3 = cmd.coords[4] * scale + off
                y3 = cmd.coords[5] * scale + off
                px, py = cx, cy
                for step in range(1, curve_steps + 1):
                    t = step / curve_steps
                    mt = 1.0 - t
                    nx = (mt**3) * cx + 3.0 * (mt**2) * t * x1 + 3.0 * mt * (t**2) * x2 + (t**3) * x3
                    ny = (mt**3) * cy + 3.0 * (mt**2) * t * y1 + 3.0 * mt * (t**2) * y2 + (t**3) * y3
                    if ny != py:
                        edges.append((px, py, nx, ny))
                    px, py = nx, ny
                cx, cy = x3, y3
            elif cmd.op == "Z":
                if sy != cy:
                    edges.append((cx, cy, sx, sy))
                cx, cy = sx, sy

    # 预处理每条边为 (ymin, ymax, x_at_ymin, inv_slope, dir)
    scan_edges: list[tuple[float, float, float, float, int]] = []
    for x0, y0, x1, y1 in edges:
        if y0 < y1:
            scan_edges.append((y0, y1, x0, (x1 - x0) / (y1 - y0), 1))
        else:
            scan_edges.append((y1, y0, x1, (x0 - x1) / (y0 - y1), -1))

    alpha_ss = bytearray(ss_w * ss_h)
    for y in range(ss_h):
        sample_y = y + 0.5
        hits: list[tuple[float, int]] = []
        for ymin, ymax, x_start, inv_slope, direction in scan_edges:
            if ymin <= sample_y < ymax:
                hits.append((x_start + (sample_y - ymin) * inv_slope, direction))
        if not hits:
            continue
        hits.sort(key=lambda item: item[0])
        winding = 0
        row_offset = y * ss_w
        prev_x = 0.0
        for hx, direction in hits:
            if winding != 0:
                x_from = max(0, int(math.ceil(prev_x - 0.5)))
                x_to = min(ss_w, int(math.ceil(hx - 0.5)))
                if x_to > x_from:
                    alpha_ss[row_offset + x_from : row_offset + x_to] = b"\xff" * (x_to - x_from)
            winding += direction
            prev_x = hx

    mask_ss = Image.frombytes("L", (ss_w, ss_h), bytes(alpha_ss))
    mask = mask_ss.resize((out_w, out_h), Image.Resampling.LANCZOS)
    rgba = Image.new("RGBA", (out_w, out_h), (*rgb, 0))
    rgba.putalpha(mask)
    return png_bytes(rgba)


def png_bytes(image: Image.Image) -> bytes:
    pnginfo = PngImagePlugin.PngInfo()
    pnginfo.add(b"sRGB", PNG_SRGB_RENDERING_INTENT)
    output = io.BytesIO()
    image.save(output, format="PNG", pnginfo=pnginfo, icc_profile=None)
    return output.getvalue()


def load_srgb_icon(size: int) -> bytes:
    if not RENDERED_ICON.is_file():
        raise ValueError(f"缺少应用图标成品源图：{RENDERED_ICON.relative_to(ROOT).as_posix()}")
    with Image.open(RENDERED_ICON) as src:
        src.load()
        icc = src.info.get("icc_profile")
        rgba = src.convert("RGBA")
        if icc:
            profile = ImageCms.ImageCmsProfile(io.BytesIO(icc))
            rgba = ImageCms.profileToProfile(
                rgba,
                profile,
                SRGB_PROFILE,
                renderingIntent=ImageCms.Intent.RELATIVE_COLORIMETRIC,
                outputMode="RGBA",
                flags=ImageCms.Flags.BLACKPOINTCOMPENSATION,
            )
        rgba.info.clear()
        resized = rgba.resize((size, size), Image.Resampling.LANCZOS)
        return png_bytes(resized)


def render_cs(standard: ParsedWordmark, ai: ParsedWordmark) -> bytes:
    def emit_spec(field_name: str, wm: ParsedWordmark) -> list[str]:
        out = [
            f"    private static readonly BrandPathCommand[] {field_name}Commands =",
            "    [",
        ]
        for cmds in wm.paths:
            for cmd in cmds:
                if cmd.op == "M":
                    out.append(
                        f"        BrandPathCommand.Move({cmd.coords[0]:.2f}f, {cmd.coords[1]:.2f}f),"
                    )
                elif cmd.op == "L":
                    out.append(
                        f"        BrandPathCommand.Line({cmd.coords[0]:.2f}f, {cmd.coords[1]:.2f}f),"
                    )
                elif cmd.op == "C":
                    c = cmd.coords
                    out.append(
                        f"        BrandPathCommand.Cubic({c[0]:.2f}f, {c[1]:.2f}f, {c[2]:.2f}f, {c[3]:.2f}f, {c[4]:.2f}f, {c[5]:.2f}f),"
                    )
                elif cmd.op == "Z":
                    out.append("        BrandPathCommand.Close(),")
        out.append("    ];")
        out.append("")
        out.append(
            f"    /// <summary>{field_name} 版矢量文字 Logo（紧边界归一化坐标，fill-rule=nonzero）。</summary>"
        )
        out.append(
            f"    public static BrandWordmarkSpec {field_name} {{ get; }} = new({wm.width:.4f}, {wm.height:.4f}, {field_name}Commands);"
        )
        out.append("")
        return out

    lines = [
        "// <auto-generated>",
        "// 由 Tools/generate-wordmark-assets.py 从 Assets/pikro-wordmark.svg 与 Assets/pikro-ai-wordmark.svg 生成，请勿手改。",
        "// </auto-generated>",
        "",
        "using System;",
        "using System.Collections.Generic;",
        "",
        "namespace PhotoViewer.Core.Design;",
        "",
        "/// <summary>矢量文字 Logo 路径命令类型（与 SVG nonzero 填充规则对应）。</summary>",
        "public enum BrandPathCommandType : byte",
        "{",
        "    MoveTo = 0,",
        "    LineTo = 1,",
        "    CubicTo = 2,",
        "    Close = 3,",
        "}",
        "",
        "/// <summary>单条紧边界归一化矢量路径命令。</summary>",
        "public readonly record struct BrandPathCommand(",
        "    BrandPathCommandType Type,",
        "    float X1,",
        "    float Y1,",
        "    float X2,",
        "    float Y2,",
        "    float X3,",
        "    float Y3)",
        "{",
        "    public static BrandPathCommand Move(float x, float y) => new(BrandPathCommandType.MoveTo, x, y, 0, 0, 0, 0);",
        "    public static BrandPathCommand Line(float x, float y) => new(BrandPathCommandType.LineTo, x, y, 0, 0, 0, 0);",
        "    public static BrandPathCommand Cubic(float x1, float y1, float x2, float y2, float x3, float y3)",
        "        => new(BrandPathCommandType.CubicTo, x1, y1, x2, y2, x3, y3);",
        "    public static BrandPathCommand Close() => new(BrandPathCommandType.Close, 0, 0, 0, 0, 0, 0);",
        "}",
        "",
        "/// <summary>矢量文字 Logo 规格与尺寸适配（紧边界归一化坐标系，左上角为原点）。</summary>",
        "public sealed class BrandWordmarkSpec",
        "{",
        "    public double Width { get; }",
        "    public double Height { get; }",
        "    public double AspectRatio { get; }",
        "    public IReadOnlyList<BrandPathCommand> Commands { get; }",
        "",
        "    public BrandWordmarkSpec(double width, double height, IReadOnlyList<BrandPathCommand> commands)",
        "    {",
        "        Width = width;",
        "        Height = height;",
        "        AspectRatio = height > 0 ? width / height : 1.0;",
        "        Commands = commands;",
        "    }",
        "",
        "    /// <summary>按目标高度与最大可用宽度计算保持纵横比的绘制尺寸。</summary>",
        "    public (double Width, double Height) Fit(double targetHeight, double maxWidth)",
        "    {",
        "        if (targetHeight <= 0 || maxWidth <= 0) return (0, 0);",
        "        double width = targetHeight * AspectRatio;",
        "        if (width <= maxWidth) return (width, targetHeight);",
        "        return (maxWidth, maxWidth / AspectRatio);",
        "    }",
        "}",
        "",
        "/// <summary>Pikro 品牌文字版 Logo 矢量真源与品牌链接常量。</summary>",
        "public static class BrandWordmark",
        "{",
        '    /// <summary>项目官方 GitHub 仓库地址（SETTINGS-18）。</summary>',
        '    public const string GitHubUrl = "https://github.com/XiaoJHcc/Pikro";',
        "",
        '    /// <summary>版权声明（与根 Directory.Build.props 一致）。</summary>',
        '    public const string Copyright = "Copyright © 2026 xiaojh.cc";',
        "",
        "#if PHOTOVIEWER_DINO",
        "    /// <summary>当前发行版对应的文字版 Logo（AI 版为 Pikro AI）。</summary>",
        "    public static BrandWordmarkSpec Current => Ai;",
        "#else",
        "    /// <summary>当前发行版对应的文字版 Logo（标准版为 Pikro）。</summary>",
        "    public static BrandWordmarkSpec Current => Standard;",
        "#endif",
        "",
    ]
    lines.extend(emit_spec("Standard", standard))
    lines.extend(emit_spec("Ai", ai))
    lines.append("}")
    lines.append("")
    return "\n".join(lines).encode("utf-8")


def render_web_js(standard: ParsedWordmark, ai: ParsedWordmark) -> bytes:
    def emit_entry(name: str, wm: ParsedWordmark) -> str:
        paths_js = ",\n".join(f'            "{commands_to_svg_d(p)}"' for p in wm.paths)
        return (
            f"    {name}: {{\n"
            f"        width: {wm.width:.4f},\n"
            f"        height: {wm.height:.4f},\n"
            f'        viewBox: "0 0 {format_num(wm.width, 2)} {format_num(wm.height, 2)}",\n'
            f"        paths: [\n{paths_js},\n        ],\n"
            f"    }},"
        )

    content = (
        "// <auto-generated>\n"
        "// 由 Tools/generate-wordmark-assets.py 从 Assets/pikro-wordmark.svg 与 Assets/pikro-ai-wordmark.svg 生成，请勿手改。\n"
        "// </auto-generated>\n\n"
        "export const WORDMARKS = Object.freeze({\n"
        f"{emit_entry('standard', standard)}\n"
        f"{emit_entry('ai', ai)}\n"
        "});\n\n"
        "export function wordmarkForEdition(edition) {\n"
        '    return edition === "ai" ? WORDMARKS.ai : WORDMARKS.standard;\n'
        "}\n\n"
        "export function fitWordmark(spec, targetHeight, maxWidth) {\n"
        "    if (!(targetHeight > 0) || !(maxWidth > 0)) return { w: 0, h: 0 };\n"
        "    const ratio = spec.width / spec.height;\n"
        "    const w = targetHeight * ratio;\n"
        "    if (w <= maxWidth) return { w, h: targetHeight };\n"
        "    return { w: maxWidth, h: maxWidth / ratio };\n"
        "}\n"
    )
    return content.encode("utf-8")


def render_android_splash_vector(
    wm: ParsedWordmark,
    viewport_w: float,
    viewport_h: float,
    target_w: float,
    target_h: float,
) -> bytes:
    """生成 Android VectorDrawable XML（fillType=nonZero，纯矢量无损缩放）。"""
    scale = min(target_w / wm.width, target_h / wm.height)
    draw_w = wm.width * scale
    draw_h = wm.height * scale
    off_x = (viewport_w - draw_w) / 2.0
    off_y = (viewport_h - draw_h) / 2.0

    path_lines = []
    for cmds in wm.paths:
        d = commands_to_svg_d(cmds, scale=scale, offset_x=off_x, offset_y=off_y, digits=2)
        path_lines.append(
            f'    <path\n'
            f'        android:fillColor="{WORDMARK_HEX}"\n'
            f'        android:fillType="nonZero"\n'
            f'        android:pathData="{d}" />'
        )
    body = "\n".join(path_lines)
    xml = (
        '<?xml version="1.0" encoding="utf-8"?>\n'
        '<!-- 由 Tools/generate-wordmark-assets.py 自动生成，请勿手改 -->\n'
        '<vector xmlns:android="http://schemas.android.com/apk/res/android"\n'
        f'    android:width="{format_num(viewport_w, 2)}dp"\n'
        f'    android:height="{format_num(viewport_h, 2)}dp"\n'
        f'    android:viewportWidth="{format_num(viewport_w, 2)}"\n'
        f'    android:viewportHeight="{format_num(viewport_h, 2)}">\n'
        f"{body}\n"
        "</vector>\n"
    )
    return xml.encode("utf-8")


def build_assets() -> dict[Path, bytes]:
    standard = parse_wordmark_svg(STANDARD_SVG)
    ai = parse_wordmark_svg(AI_SVG)

    assets: dict[Path, bytes] = {
        TARGET_CS: render_cs(standard, ai),
        TARGET_WEB: render_web_js(standard, ai),
        # iOS Splash Screen PNG（@2x / @3x，分版打包，标准 sRGB）
        IOS_RESOURCES / "LaunchWordmark-standard@2x.png": rasterize_wordmark_png(
            standard, round(IOS_LAUNCH_HEIGHT_PT * 2)
        ),
        IOS_RESOURCES / "LaunchWordmark-standard@3x.png": rasterize_wordmark_png(
            standard, round(IOS_LAUNCH_HEIGHT_PT * 3)
        ),
        IOS_RESOURCES / "LaunchWordmark-ai@2x.png": rasterize_wordmark_png(
            ai, round(IOS_LAUNCH_HEIGHT_PT * 2)
        ),
        IOS_RESOURCES / "LaunchWordmark-ai@3x.png": rasterize_wordmark_png(
            ai, round(IOS_LAUNCH_HEIGHT_PT * 3)
        ),
        # iOS 关于页应用图标（80pt @2x / @3x）
        IOS_RESOURCES / "AboutAppIcon@2x.png": load_srgb_icon(IOS_ABOUT_ICON_PT * 2),
        IOS_RESOURCES / "AboutAppIcon@3x.png": load_srgb_icon(IOS_ABOUT_ICON_PT * 3),
        # Android 12+ Splash Screen 矢量图标（288dp 画布，安全圆内居中，按版本隔离）
        ANDROID_SPLASH_ASSETS / "standard/drawable/splash_wordmark.xml": render_android_splash_vector(
            standard,
            ANDROID_SPLASH_CANVAS_DP,
            ANDROID_SPLASH_CANVAS_DP,
            ANDROID_SPLASH_SAFE_WIDTH_STANDARD_DP,
            ANDROID_SPLASH_SAFE_WIDTH_STANDARD_DP / (standard.width / standard.height),
        ),
        ANDROID_SPLASH_ASSETS / "ai/drawable/splash_wordmark.xml": render_android_splash_vector(
            ai,
            ANDROID_SPLASH_CANVAS_DP,
            ANDROID_SPLASH_CANVAS_DP,
            ANDROID_SPLASH_SAFE_WIDTH_AI_DP,
            ANDROID_SPLASH_SAFE_WIDTH_AI_DP / (ai.width / ai.height),
        ),
        # Android API 24-30 启动背景居中矢量图
        ANDROID_SPLASH_ASSETS / "standard/drawable/splash_wordmark_legacy.xml": render_android_splash_vector(
            standard,
            round(ANDROID_LEGACY_HEIGHT_DP * (standard.width / standard.height), 2),
            ANDROID_LEGACY_HEIGHT_DP,
            round(ANDROID_LEGACY_HEIGHT_DP * (standard.width / standard.height), 2),
            ANDROID_LEGACY_HEIGHT_DP,
        ),
        ANDROID_SPLASH_ASSETS / "ai/drawable/splash_wordmark_legacy.xml": render_android_splash_vector(
            ai,
            round(ANDROID_LEGACY_HEIGHT_DP * (ai.width / ai.height), 2),
            ANDROID_LEGACY_HEIGHT_DP,
            round(ANDROID_LEGACY_HEIGHT_DP * (ai.width / ai.height), 2),
            ANDROID_LEGACY_HEIGHT_DP,
        ),
        # Android 关于页高清圆角应用图标
        ANDROID_RESOURCES / "drawable-nodpi/about_app_icon.png": load_srgb_icon(240),
    }
    return assets


def write_if_changed(path: Path, content: bytes) -> bool:
    if path.exists() and path.read_bytes() == content:
        return False
    path.parent.mkdir(parents=True, exist_ok=True)
    path.write_bytes(content)
    return True


def main() -> int:
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--check", action="store_true", help="只校验生成物是否与源资产一致，不写文件")
    args = parser.parse_args()

    try:
        assets = build_assets()
    except (OSError, ValueError) as error:
        parser.exit(1, f"FAIL: {error}\n")

    if args.check:
        stale = [path for path, content in assets.items() if not path.is_file() or path.read_bytes() != content]
        if stale:
            for path in stale:
                print(f"STALE: {path.relative_to(ROOT).as_posix()}")
            print("文字 Logo 资产产物不是最新，请运行 python3 Tools/generate-wordmark-assets.py")
            return 1
        print(f"PASS: {len(assets)} 份文字 Logo 资产与源资产一致")
        return 0

    changed = [path for path, content in assets.items() if write_if_changed(path, content)]
    for path in changed:
        print(f"生成：{path.relative_to(ROOT).as_posix()}")
    print(f"文字 Logo 资产已更新：{len(changed)} 份变化，{len(assets) - len(changed)} 份已是最新")
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
