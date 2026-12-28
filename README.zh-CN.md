<div align="center">

<img src="README-IMG/pikro-logo.png" width="380" alt="Pikro" />

**随时随地，挑出你的最佳 RAW。**  
*全平台原生预览 HEIF / JPG，星级同步写回 RAW 原片。*

[English](README.md) · **简体中文**

[![Release](https://img.shields.io/github/v/release/XiaoJHcc/Pikro?label=Release&color=3b82f6)](https://github.com/XiaoJHcc/Pikro/releases)
[![Platforms](https://img.shields.io/badge/Platforms-Windows%20%7C%20macOS%20%7C%20iOS%20%7C%20Android-2ea043)](#平台与格式支持)
[![License](https://img.shields.io/badge/License-GPL--3.0-f59e0b)](LICENSE)

<br />

![Pikro 桌面端与移动端主屏选片视图](README-IMG/pikro-main.png)

![对焦点 1:1 细节检视、分析栏与 EXIF 详情](README-IMG/pikro-focus-exif.png)

![iPhone 横屏选片、分析栏与多来源星级冲突弹窗](README-IMG/pikro-iphone.png)

</div>

---

## 产品功能

专为拍摄后快速筛片打造，在速度、画质与多端顺手度之间不做妥协。除特别标注的索尼专属项外，以下功能均面向**所有相机品牌通用**。

- **极速翻图与真 1:1 审片**  
  面对成百上千张高像素照片依然切换流畅，支持一键 A/B 往返对比（`Z` / 鼠标中键）及放大态切图保持倍率；放大即看真物理 **1:1** 原片细节与准确色彩。支持自适应行 / 列布局、面板随需收起，以及按文件名 / 拍摄时间 / 大小排序与实时星级筛选。

- **RAW + HEIF / JPG 同名合组与安全写星**  
  同名 `RAW + HEIF / JPG` 自动合为同一张照片管理，以预览图的速度顺畅筛选，并将星级同步写回组内所有关联文件（包含已存在的 `.xmp` sidecar，但不主动新建多余文件）。当同组文件星级不一致时即时提示冲突，可在一处查验并统一各来源评分。

- **审片分析栏与中英双语 EXIF 详情**  
  按需呼出分析栏，一屏核对 **1:1 中心裁剪**、**实时 RGB 直方图**、**锐度热力图**与**抖动拖影矢量**，并支持一键**雾天增强预览**（`E`）。内置中英双语 EXIF 详情表，可在同组 RAW / HEIF / JPG 之间一键切换查验完整参数，控制栏 EXIF 摘要字段同样支持自定义。

- **桌面键盘优先，移动端专为触控优化**  
  覆盖 **Windows**、**macOS**、**iOS / iPadOS** 与 **Android**，四端保持一致的选片逻辑。桌面端键盘优先，每条命令提供主 / 次两组自定义快捷键，控制栏按钮按需定制；手机和平板提供专属竖屏与横屏布局，适配刘海与圆角安全区，支持流畅触控手势、滑选标星及外接键盘，插上读卡器或外接存储即可随时随地完成初筛。

- **索尼相机专属深度适配（其他品牌后续支持）**  
  在通用选片能力之上针对索尼机身做了专项优化：
  - **对焦点 1:1 自动跟随**：一键 100% 放大直接对准相机对焦点，切图时自动跟随焦点移动；分析栏额外提供**对焦点 1:1 裁剪**瓦片。
  - **加密私有元数据解密**：解析索尼加密 MakerNote，还原对焦框、镜头规格与机身姿态等专属参数。
  - **实机验证工作流**：`ARW` + 10-bit 4:2:2 `HIF` / `JPG` 原位写星已完成与索尼机身及原厂软件写法一致的端到端实证。

---

## 技术架构

- **四端原生界面与 GPU 硬件渲染**：拒绝 Web 套壳——各平台均基于原生界面框架与 GPU 渲染管线构建，支持物理 1:1 像素映射（1 源像素对应 1 屏幕物理像素）以及广色域 / 显示器 ICC 色彩管理。
- **分级解码与智能缓存**：切图时先出贴合屏幕分辨率的代理图，放大或打开分析栏时在后台无缝热替换至全分辨率，结合方向预取与内存感知的 GPU 纹理缓存保持持续流畅。
- **结构化原位 XMP 写回**：严格按容器结构定位标准 `xap:Rating` 区间（禁用正则或全文搜索），写前执行预检、仅修改最小原位字节区间并写后回读校验；遇到不支持或结构歧义的文件直接拒写，绝不破坏原片数据。

---

## 平台与格式支持

### 四端原生平台

| 维度 | Windows (x64) | macOS (Apple Silicon) | iOS / iPadOS | Android (arm64) |
| :--- | :---: | :---: | :---: | :---: |
| **系统要求** | Windows 10 / 11 | macOS 26+ | iOS / iPadOS 26+ | Android 7.0+ |
| **原生界面与渲染** | WinUI 3 / D3D11 | AppKit / Metal | UIKit / Metal | 原生视图 & M3 / GLES |
| **色彩输出** | 显示器 ICC / 广色域 | 广色域（扩展线性） | 广色域（Display P3） | Display P3 / sRGB |
| **HEIF 解码** | 4:2:0 硬件 HEVC / 4:2:2 并行瓦片（回落 `libheif`） | 系统原生 | 系统原生 | 4:2:0 硬件 HEVC / 4:2:2 并行瓦片（回落 `libheif`） |
| **RAW 解码** | 系统 WIC RAW | 系统原生 | 系统原生 | 内置 LibRaw |

### 格式支持

| 类别 | 格式 | 预览 | 原位星级写回 | 说明 |
| :--- | :--- | :---: | :---: | :--- |
| **RAW** | `.ARW`、`.CR2`、`.CR3`、`.NEF`、`.DNG`、`.ORF`、`.RW2`、`.SRW`、`.RAF` | ✅ 平台 RAW 引擎 | ✅ 索尼 `.ARW`（其余内嵌 XMP RAW 未做实机验证；`.RAF` 仅只读） | 非索尼 RAW 写星前请务必阅读下方提示 |
| **HEIF（含 10-bit 4:2:2）** | `.HIF`、`.HEIC`、`.HEIF`、`.AVIF` | ✅ 加速解码 | ✅ 内嵌 XMP | RAW 选片的高位深极速预览拍档 |
| **常见图片** | `.JPG` / `.JPEG`、`.WebP`、`.TIFF`、`.PNG`、`.BMP`、`.GIF` | ✅ | ✅ JPEG / WebP / TIFF（PNG / BMP / GIF 仅只读） | 同名 `RAW + HEIF / JPG` 自动合组 |
| **XMP Sidecar** | 已存在的 `.XMP` | — | ✅ 原位更新 | 存在时自动同步写回，不主动新建 |

> [!WARNING]
> **非索尼品牌 RAW 写星注意**：目前仅 **索尼**（`ARW` / `HIF` / `JPG`）完成了与相机机身及原厂软件写法一致的实证验证。其他品牌 RAW 虽支持标准内嵌 XMP 原位写入，但**尚未完成真机与原厂软件兼容性实证**——在正式使用前，**请务必先用备份副本测试**，确认相机与后期软件均可正常识别后再写入原片。

---

## 下载与安装

前往 [GitHub Releases](https://github.com/XiaoJHcc/Pikro/releases) 下载对应平台安装包：

- **Windows（`win-x64`）**：下载 `Pikro-<版本>-win-x64.exe` 直接运行（便携单文件，无需安装）。*当前版本未签名，Windows SmartScreen 可能弹出提示。*
- **macOS 26+（Apple Silicon）**：下载 `Pikro-<版本>-mac-arm64.dmg`，打开并将 `Pikro.app` 拖入 `Applications` 文件夹。*已通过 Developer ID 签名与 Apple 公证。*
- **Android（`arm64`）**：下载并安装 `Pikro-<版本>-android-arm64.apk`。
- **iOS / iPadOS**：暂未上架 App Store，可在 macOS 上参考 [DEV.md](DEV.md) 使用 Xcode 编译安装。

---

## 未来规划

- **更多相机品牌深度适配**：扩展 Canon、Nikon、Fujifilm 等品牌的 RAW 原位标星实机覆盖，并逐步补齐厂商私有元数据与对焦点解析。
- **索尼相机无线连接**：支持与索尼机身无线直连，无需拔卡即可在现场快速浏览与初筛。
- **自研 Camera RAW 兼容调色**：内置自研 RAW 显影与调色引擎，兼容 Camera RAW / XMP 后期工作流。
- **文件管理**：支持文件夹归类整理、批量重命名以及通过外部应用打开照片。
- **AI 辅助选片（长期愿景）**：探索纯端侧、按需启用的视觉辅助能力——包括语义相似聚类、连拍 / 包围曝光自动分组、画质与抖动辅助筛查以及未来的美学评分方向，在绝不拖慢人工极速选片的前提下提供参考。

---

## 文档与开发

环境配置、编译调试、架构说明与设计规范请移步对应文档：

- **[DEV.md](DEV.md)** — 开发环境准备、运行调试、测试与打包发布指南
- **[docs/backend-architecture.md](docs/backend-architecture.md)** — 后台分层架构与代码落点导览
- **[Design/README.md](Design/README.md)** — 跨平台 UI 设计规范与设计令牌
- **[AGENTS.md](AGENTS.md)** — 仓库目录总览与模块手册索引

---

## 许可证与致谢

本项目遵循 **[GNU General Public License v3.0](LICENSE)** 开源许可协议。

底层图像解码与元数据解析依赖以下开源项目：
- **[libheif](https://github.com/strukturag/libheif)** — HEIF 格式解码回落支持
- **[ExifTool](https://github.com/exiftool/exiftool)** — EXIF 及厂商元数据标签参考
- **[FFmpeg](https://ffmpeg.org/)**（LGPL-2.1，仅含 HEVC 解码器）— Windows 与 Android 端内置，用于并行解码 HEIF 瓦片
- **[LibRaw](https://www.libraw.org/)**（0.22.2，双许可 LGPL-2.1 / CDDL-1.0）— Android 端内置，用于 RAW 格式解码（许可原文见 `PhotoViewer.Android/NativeLibs/arm64-v8a/pvraw-LibRaw-LICENSE.txt`）
