#!/usr/bin/env python3
"""由 Assets/AppIcon.icon 与 Assets/icon-rendered.png 生成四端应用图标。"""

from __future__ import annotations

import argparse
import io
from pathlib import Path

try:
    from PIL import Image, ImageCms, ImageDraw, ImageFilter, PngImagePlugin
except ImportError as error:
    raise SystemExit("应用图标生成需要 Pillow：python3 -m pip install Pillow") from error

ROOT = Path(__file__).resolve().parent.parent
APPLE_ICON_SOURCE_DIR = ROOT / "Assets/AppIcon.icon"
RENDERED_ICON_SOURCE = ROOT / "Assets/icon-rendered.png"
WINDOWS_ICO = ROOT / "PhotoViewer/Assets/icon.ico"
ANDROID_RESOURCES = ROOT / "PhotoViewer.Android/Resources"
APPLE_APP_ICON_DIR = ROOT / "PhotoViewer.Apple/AppIcon.icon"
MSIX_ASSETS = ROOT / "PhotoViewer.Windows/Msix/Assets"
RENDERED_MIN_SIZE = 1024
CANONICAL_SIZE = (1024, 1024)
ICO_SIZES = [(size, size) for size in (16, 24, 32, 48, 64, 128, 256)]
MSIX_SIZES = {
    "StoreLogo.png": (50, 50),
    "Square44x44Logo.png": (44, 44),
    "Square71x71Logo.png": (71, 71),
    "Square150x150Logo.png": (150, 150),
}
# Android 图标五档标准密度：(Legacy 48dp 像素尺寸, Adaptive 108dp 图层像素尺寸)
ANDROID_MIPMAP_DENSITIES = {
    "mdpi": (48, 108),
    "hdpi": (72, 162),
    "xhdpi": (96, 216),
    "xxhdpi": (144, 324),
    "xxxhdpi": (192, 432),
}
# Adaptive Icon 108dp 画布中：0.58 缩放确保白框内画与右下角五角星在正圆/超椭圆蒙版下均完整无裁切
ANDROID_ADAPTIVE_FOREGROUND_SCALE = 0.58
# 与白框一致的柔和亮白渐变（#FFFFFF → #F6F7FA），与成品图外框无缝衔接
ANDROID_ADAPTIVE_BG_TOP = (255, 255, 255)
ANDROID_ADAPTIVE_BG_BOTTOM = (246, 247, 250)
ANDROID_ADAPTIVE_ICON_XML = (
    '<?xml version="1.0" encoding="utf-8"?>\n'
    '<adaptive-icon xmlns:android="http://schemas.android.com/apk/res/android">\n'
    '    <background android:drawable="@mipmap/ic_launcher_background" />\n'
    '    <foreground android:drawable="@mipmap/ic_launcher_foreground" />\n'
    '</adaptive-icon>\n'
).encode("utf-8")
# 四端品牌图标统一以标准 sRGB（IEC 61966-2.1）为唯一色彩空间真源
SRGB_PROFILE = ImageCms.createProfile("sRGB")
# PNG sRGB chunk 渲染意图：0 = Perceptual（ISO/IEC 15948）
PNG_SRGB_RENDERING_INTENT = b"\x00"


def normalize_to_srgb_rgba(image: Image.Image) -> Image.Image:
    """将源图像素规范化到标准 sRGB RGBA，并清除旧 ICC 等元数据残留。"""
    icc_profile = image.info.get("icc_profile")
    rgba = image.convert("RGBA")
    if icc_profile:
        try:
            source_profile = ImageCms.ImageCmsProfile(io.BytesIO(icc_profile))
            rgba = ImageCms.profileToProfile(
                rgba,
                source_profile,
                SRGB_PROFILE,
                renderingIntent=ImageCms.Intent.RELATIVE_COLORIMETRIC,
                outputMode="RGBA",
                flags=ImageCms.Flags.BLACKPOINTCOMPENSATION,
            )
        except (OSError, ImageCms.PyCMSError) as error:
            raise ValueError(f"应用图标源图 ICC 色彩配置无效：{error}") from error
    rgba.info.clear()
    return rgba


def read_png_rgba(path: Path, min_size: int | None = None) -> Image.Image:
    if not path.is_file():
        raise ValueError(f"缺少应用图标源图：{path.relative_to(ROOT).as_posix()}")
    with Image.open(path) as image:
        image.load()
        if image.format != "PNG":
            raise ValueError(f"应用图标源图必须是 PNG：{path.relative_to(ROOT).as_posix()}")
        if min_size is not None and (image.width != image.height or image.width < min_size):
            raise ValueError(
                f"应用图标源图必须是至少 {min_size}×{min_size} 的正方形：{path.relative_to(ROOT).as_posix()}"
            )
        return normalize_to_srgb_rgba(image)


def resized(image: Image.Image, size: tuple[int, int]) -> Image.Image:
    return image.resize(size, Image.Resampling.LANCZOS)


def png_bytes(image: Image.Image) -> bytes:
    """输出带标准 PNG sRGB chunk 的 PNG 字节流，确保四端与开发机预览色彩标签一致。"""
    pnginfo = PngImagePlugin.PngInfo()
    pnginfo.add(b"sRGB", PNG_SRGB_RENDERING_INTENT)
    output = io.BytesIO()
    image.save(output, format="PNG", pnginfo=pnginfo, icc_profile=None)
    return output.getvalue()


def ico_bytes(image: Image.Image) -> bytes:
    output = io.BytesIO()
    image.save(output, format="ICO", sizes=ICO_SIZES)
    return output.getvalue()


def prepare_rendered_rgba(rendered: Image.Image) -> Image.Image:
    """校验并规整成品源图到 1024×1024 标准 sRGB RGBA。"""
    if rendered.getchannel("A").getextrema()[0] == 255:
        raise ValueError(f"成品源图缺少外轮廓透明通道：{RENDERED_ICON_SOURCE.relative_to(ROOT).as_posix()}")
    return resized(rendered, CANONICAL_SIZE) if rendered.size != CANONICAL_SIZE else rendered


def collect_apple_icon_assets() -> dict[Path, bytes]:
    """从 Assets/AppIcon.icon 收集 Apple 分层源包并规范化 PNG 色彩标签与无 alpha 背景约束。"""
    if not APPLE_ICON_SOURCE_DIR.is_dir():
        raise ValueError(f"缺少 Apple 源图标包：{APPLE_ICON_SOURCE_DIR.relative_to(ROOT).as_posix()}")
    icon_json = APPLE_ICON_SOURCE_DIR / "icon.json"
    if not icon_json.is_file():
        raise ValueError(f"Apple 源图标包缺少 icon.json：{icon_json.relative_to(ROOT).as_posix()}")
    backdrop_png = APPLE_ICON_SOURCE_DIR / "Assets/backdrop.png"
    if not backdrop_png.is_file():
        raise ValueError(f"Apple 源图标包缺少 backdrop.png：{backdrop_png.relative_to(ROOT).as_posix()}")

    assets: dict[Path, bytes] = {}
    for src in sorted(APPLE_ICON_SOURCE_DIR.rglob("*")):
        if not src.is_file() or src.name == ".DS_Store":
            continue
        rel = src.relative_to(APPLE_ICON_SOURCE_DIR)
        dst = APPLE_APP_ICON_DIR / rel
        if src.suffix.lower() == ".png":
            rgba = read_png_rgba(src)
            if rel.as_posix() == "Assets/backdrop.png":
                # App Store 图标背景层不得含 alpha 通道
                rgb = Image.new("RGB", rgba.size, (255, 255, 255))
                rgb.paste(rgba, mask=rgba.getchannel("A"))
                assets[dst] = png_bytes(rgb)
            else:
                assets[dst] = png_bytes(rgba)
        else:
            assets[dst] = src.read_bytes()
    return assets


def android_adaptive_background(size: int) -> Image.Image:
    """生成 108dp Adaptive 背景层：与外框一致的极浅亮白渐变，确保圆形与超椭圆蒙版均无缝衔接。"""
    strip = Image.new("RGB", (1, size))
    pixels = strip.load()
    denom = max(1, size - 1)
    for y in range(size):
        t = y / denom
        pixels[0, y] = (
            round(ANDROID_ADAPTIVE_BG_TOP[0] + (ANDROID_ADAPTIVE_BG_BOTTOM[0] - ANDROID_ADAPTIVE_BG_TOP[0]) * t),
            round(ANDROID_ADAPTIVE_BG_TOP[1] + (ANDROID_ADAPTIVE_BG_BOTTOM[1] - ANDROID_ADAPTIVE_BG_TOP[1]) * t),
            round(ANDROID_ADAPTIVE_BG_TOP[2] + (ANDROID_ADAPTIVE_BG_BOTTOM[2] - ANDROID_ADAPTIVE_BG_TOP[2]) * t),
        )
    return strip.resize((size, size), Image.Resampling.NEAREST)


def android_adaptive_foreground(rendered_rgba: Image.Image, size: int) -> Image.Image:
    """生成 108dp Adaptive 前景层：白底展平后套同心内缩柔边遮罩并按安全区缩放，消除外缘暗边与双边框。"""
    w, h = rendered_rgba.size
    white_flat = Image.new("RGB", (w, h), ANDROID_ADAPTIVE_BG_TOP)
    white_flat.paste(rendered_rgba, mask=rendered_rgba.getchannel("A"))

    inset = 16
    inner_mask = Image.new("L", (w, h), 0)
    ImageDraw.Draw(inner_mask).rounded_rectangle(
        (inset, inset, w - 1 - inset, h - 1 - inset),
        radius=round(266 - inset),
        fill=255,
    )
    inner_mask = inner_mask.filter(ImageFilter.GaussianBlur(8))

    fg_size = round(size * ANDROID_ADAPTIVE_FOREGROUND_SCALE)
    fg = resized(white_flat, (fg_size, fg_size)).convert("RGBA")
    fg.putalpha(resized(inner_mask, (fg_size, fg_size)))

    canvas = Image.new("RGBA", (size, size), (*ANDROID_ADAPTIVE_BG_TOP, 0))
    offset = (size - fg_size) // 2
    canvas.paste(fg, (offset, offset))
    return canvas


def build_assets() -> dict[Path, bytes]:
    rendered_rgba = prepare_rendered_rgba(read_png_rgba(RENDERED_ICON_SOURCE, RENDERED_MIN_SIZE))

    assets: dict[Path, bytes] = {
        WINDOWS_ICO: ico_bytes(rendered_rgba),
        ANDROID_RESOURCES / "mipmap-anydpi-v26/ic_launcher.xml": ANDROID_ADAPTIVE_ICON_XML,
    }
    assets.update(collect_apple_icon_assets())

    for density, (legacy_size, adaptive_size) in ANDROID_MIPMAP_DENSITIES.items():
        mipmap_dir = ANDROID_RESOURCES / f"mipmap-{density}"
        assets[mipmap_dir / "ic_launcher.png"] = png_bytes(resized(rendered_rgba, (legacy_size, legacy_size)))
        assets[mipmap_dir / "ic_launcher_background.png"] = png_bytes(android_adaptive_background(adaptive_size))
        assets[mipmap_dir / "ic_launcher_foreground.png"] = png_bytes(
            android_adaptive_foreground(rendered_rgba, adaptive_size)
        )

    for filename, size in MSIX_SIZES.items():
        assets[MSIX_ASSETS / filename] = png_bytes(resized(rendered_rgba, size))

    wide = Image.new("RGBA", (310, 150), (0, 0, 0, 0))
    wide_icon = resized(rendered_rgba, (150, 150))
    wide.paste(wide_icon, ((wide.width - wide_icon.width) // 2, 0), wide_icon)
    assets[MSIX_ASSETS / "Wide310x150Logo.png"] = png_bytes(wide)
    return assets


def find_stale_apple_files(expected_assets: dict[Path, bytes]) -> list[Path]:
    """找出 PhotoViewer.Apple/AppIcon.icon 中已不在源包里的旧文件。"""
    if not APPLE_APP_ICON_DIR.is_dir():
        return []
    expected = {path for path in expected_assets if APPLE_APP_ICON_DIR in path.parents}
    extras: list[Path] = []
    for existing in sorted(APPLE_APP_ICON_DIR.rglob("*")):
        if existing.is_file() and existing not in expected:
            extras.append(existing)
    return extras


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

    extras = find_stale_apple_files(assets)

    if args.check:
        stale = [path for path, content in assets.items() if not path.is_file() or path.read_bytes() != content]
        if stale or extras:
            for path in stale:
                print(f"STALE: {path.relative_to(ROOT).as_posix()}")
            for path in extras:
                print(f"EXTRA: {path.relative_to(ROOT).as_posix()}")
            print("应用图标产物不是最新，请运行 python3 Tools/generate-app-icons.py")
            return 1
        print(f"PASS: {len(assets)} 份应用图标产物与源资产一致")
        return 0

    changed = [path for path, content in assets.items() if write_if_changed(path, content)]
    for path in changed:
        print(f"生成：{path.relative_to(ROOT).as_posix()}")
    for path in extras:
        path.unlink()
        print(f"清理旧文件：{path.relative_to(ROOT).as_posix()}")
    print(f"应用图标已更新：{len(changed)} 份变化，{len(extras)} 份清理，{len(assets) - len(changed)} 份已是最新")
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
