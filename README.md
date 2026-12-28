<div align="center">

<img src="README-IMG/pikro-logo.png" width="380" alt="Pikro" />

**Pick your best RAW shots, anywhere.**  
*Fast, native HEIF / JPG previews on every device — with star ratings synced straight to your RAWs.*

**English** · [简体中文](README.zh-CN.md)

[![Release](https://img.shields.io/github/v/release/XiaoJHcc/Pikro?label=Release&color=3b82f6)](https://github.com/XiaoJHcc/Pikro/releases)
[![Platforms](https://img.shields.io/badge/Platforms-Windows%20%7C%20macOS%20%7C%20iOS%20%7C%20Android-2ea043)](#platform--format-support)
[![License](https://img.shields.io/badge/License-GPL--3.0-f59e0b)](LICENSE)

<br />

![Pikro Main Culling View on macOS and iPhone](README-IMG/pikro-main.png)

![Focus-Point Inspection, Analysis Sidebar, and EXIF Inspector](README-IMG/pikro-focus-exif.png)

![iPhone Landscape Culling, Analysis Sidebar, and Multi-Source Rating Conflict](README-IMG/pikro-iphone.png)

</div>

---

## Features

Built for photographers who need to cull large shoots fast without compromising image quality. Everything below works with **any camera** unless noted as Sony-specific.

- **Fast Browsing & True 1:1 Inspection**  
  Fly through large shoots with zero lag, jump back and forth for quick A/B comparisons (`Z` / middle-click), and keep your zoom locked as you step across frames. Inspect true physical **1:1** sharpness with accurate color, tailor your workspace with adaptive row/column layouts and collapsible panels, and narrow down sets with live sorting and star-rating filters.

- **RAW + HEIF / JPG Pairing & In-Place Rating**  
  Matching `RAW + HEIF / JPG` pairs merge into a single photo so you can review at preview speed while syncing star ratings back to every file in the pair — including existing `.xmp` sidecars, without ever generating extra sidecar files. If paired files hold conflicting ratings, Pikro flags the mismatch immediately so you can review and reconcile every source in one place.

- **Analysis Sidebar & Bilingual EXIF Inspector**  
  Open the analysis sidebar on demand to check a **1:1 center crop**, **live RGB histogram**, **sharpness heatmap**, and **motion-blur / shake vectors**, or press `E` for a quick **dehaze preview**. A built-in bilingual EXIF inspector displays full camera metadata across paired RAW / HEIF / JPG files with one click, alongside customizable summary fields on the control bar.

- **Keyboard-First on Desktop, Touch-Native on Mobile**  
  One consistent culling workflow across **Windows**, **macOS**, **iOS / iPadOS**, and **Android**. Desktop stays keyboard-first with dual customizable shortcuts per command and configurable toolbar controls. Phones and tablets get dedicated portrait and landscape layouts tuned for small screens, fluid touch gestures, swipe-to-rate controls, and external keyboard support — so you can cull straight off an SD card reader or external drive on the go.

- **Tailored for Sony Cameras *(More Brands Planned)***  
  Dedicated extras for Sony shooters:
  - **AF Focus-Point Tracking**: Instant 100% zoom straight to the autofocus point with automatic tracking as you step through shots, plus a dedicated **1:1 focus-point crop** in the analysis sidebar.
  - **Proprietary MakerNotes**: Decrypts Sony's encrypted EXIF metadata, including AF frames, lens details, and camera orientation data.
  - **Camera-Verified Workflow**: In-place rating write-back for `ARW`, 10-bit 4:2:2 `HIF`, and `JPG` verified directly against Sony camera bodies and Sony's official software.

---

## Under the Hood

- **Native UI & GPU Rendering**: No web wrappers — each platform runs on its native UI framework and GPU pipeline, with physical 1:1 pixel mapping (1 source pixel = 1 screen pixel) and wide-gamut / ICC color management.
- **Tiered Decoding & Smart Caching**: Renders a screen-sized proxy immediately and seamlessly swaps in full resolution when you zoom in or open the analysis sidebar, backed by directional prefetching and memory-aware GPU texture caching.
- **Structural In-Place XMP Write-Back**: Locates canonical `xap:Rating` blocks strictly by container structure (never regex or full-file scans), runs pre-flight validation, patches only the minimal byte range in place, and verifies the write afterward — refusing unsupported or ambiguous files before a single byte is touched.

---

## Platform & Format Support

### Native Platforms

| Spec | Windows (x64) | macOS (Apple Silicon) | iOS / iPadOS | Android (arm64) |
| :--- | :---: | :---: | :---: | :---: |
| **OS** | Windows 10 / 11 | macOS 26+ | iOS / iPadOS 26+ | Android 7.0+ |
| **Native UI & GPU** | WinUI 3 / D3D11 | AppKit / Metal | UIKit / Metal | Native Views & M3 / GLES |
| **Color Output** | Monitor ICC / Wide-Gamut | Wide-Gamut (Extended Linear) | Wide-Gamut (Display P3) | Display P3 / sRGB |
| **HEIF Decoding** | 4:2:0 HW HEVC / 4:2:2 Parallel Tile (`libheif` fallback) | System native | System native | 4:2:0 HW HEVC / 4:2:2 Parallel Tile (`libheif` fallback) |
| **RAW Decoding** | System WIC RAW | System native | System native | Bundled LibRaw |

### Supported Formats

| Category | Formats | Preview | In-Place Rating Write-Back | Notes |
| :--- | :--- | :---: | :---: | :--- |
| **RAW** | `.ARW`, `.CR2`, `.CR3`, `.NEF`, `.DNG`, `.ORF`, `.RW2`, `.SRW`, `.RAF` | ✅ Platform RAW Engine | ✅ Sony `.ARW` *(other embedded-XMP RAW unverified; `.RAF` read-only)* | See warning below before rating non-Sony RAW |
| **HEIF (incl. 10-bit 4:2:2)** | `.HIF`, `.HEIC`, `.HEIF`, `.AVIF` | ✅ Accelerated | ✅ Embedded XMP | Fast, high-bit-depth preview companion for RAW shoots |
| **Standard Photos** | `.JPG` / `.JPEG`, `.WebP`, `.TIFF`, `.PNG`, `.BMP`, `.GIF` | ✅ | ✅ JPEG / WebP / TIFF *(PNG / BMP / GIF read-only)* | Matching `RAW + HEIF / JPG` pairs auto-grouped |
| **XMP Sidecar** | Existing `.XMP` | — | ✅ In-place update | Synced if present; never created automatically |

> [!WARNING]
> **Non-Sony RAW Rating Notice:** Only **Sony** (`ARW` / `HIF` / `JPG`) has been verified against actual camera bodies and official vendor software for in-place rating write-back. Other RAW formats use standard embedded XMP writes and have **not** yet been verified on camera or in vendor tools — **always test on backups first** before rating non-Sony RAW files.

---

## Download & Installation

Prebuilt releases are available on [GitHub Releases](https://github.com/XiaoJHcc/Pikro/releases):

- **Windows (`win-x64`)**: Download `Pikro-<version>-win-x64.exe` and run it directly (portable single-file executable, no installer needed). *Currently unsigned; Windows SmartScreen may display a warning.*
- **macOS 26+ (Apple Silicon)**: Download `Pikro-<version>-mac-arm64.dmg` and drag `Pikro.app` to `Applications`. *Developer ID signed and Apple notarized.*
- **Android (`arm64`)**: Download and install `Pikro-<version>-android-arm64.apk`.
- **iOS / iPadOS**: Not yet on the App Store. See [DEV.md](DEV.md) to build and install via Xcode on macOS.

---

## Roadmap

- **More Camera Brands**: Expand camera-verified RAW write-back and add MakerNote and AF focus-point support for Canon, Nikon, Fujifilm, and other brands.
- **Sony Wireless Connectivity**: Connect directly to Sony cameras over Wi-Fi to browse and cull on location without pulling memory cards.
- **Camera RAW-Compatible Color Grading**: Custom RAW processing and color grading engine compatible with Adobe Camera RAW / XMP workflows.
- **File Management**: Folder organization, batch renaming, and "Open With" handoff to external editors.
- **AI-Assisted Culling *(Future Vision)***: Optional on-device AI for similarity clustering, burst/bracket grouping, blur screening, and future aesthetic scoring — built as a lightweight companion that never gets in the way of fast manual culling.

---

## Documentation

Build instructions, architecture guides, and UI specifications live in separate docs:

- **[DEV.md](DEV.md)** — Build environment, running, testing, and release packaging
- **[docs/backend-architecture.md](docs/backend-architecture.md)** — Backend architecture & module map
- **[Design/README.md](Design/README.md)** — Cross-platform UI design specifications & tokens
- **[AGENTS.md](AGENTS.md)** — Repository layout & module index

---

## License & Acknowledgments

Pikro is licensed under the **[GNU General Public License v3.0](LICENSE)**.

This project builds upon open-source imaging and metadata libraries:
- **[libheif](https://github.com/strukturag/libheif)** — Fallback HEIF decoder
- **[ExifTool](https://github.com/exiftool/exiftool)** — EXIF & vendor metadata tag reference
- **[FFmpeg](https://ffmpeg.org/)** (LGPL-2.1, HEVC-decoder-only build) — Bundled on Windows and Android for parallel HEIF tile decoding
- **[LibRaw](https://www.libraw.org/)** (0.22.2, dual-licensed LGPL-2.1 / CDDL-1.0) — Bundled on Android for RAW decoding (license included in `PhotoViewer.Android/NativeLibs/arm64-v8a/pvraw-LibRaw-LICENSE.txt`)
