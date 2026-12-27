#!/usr/bin/env bash
# Pikro 矢量文字 Logo 可视化调参器与 CLI 生成器启动脚本。
#
# 用法：
#   ./Tools/wordmark-studio.sh                         # 启动原生 macOS 可视化调参窗口
#   ./Tools/wordmark-studio.sh --cli                   # 按 Assets/wordmark-source.json 无头重建 Assets/pikro-wordmark.svg
#   ./Tools/wordmark-studio.sh --cli --render out.png  # 重建并导出透明底高分辨率预览图
#   ./Tools/wordmark-studio.sh --help                  # 查看全部参数

set -euo pipefail

SCRIPT_DIR="$(cd "$(dirname "$0")" && pwd)"
REPO_ROOT="$(cd "$SCRIPT_DIR/.." && pwd)"
SOURCE_SWIFT="$SCRIPT_DIR/generate-wordmark.swift"
CACHE_DIR="${TMPDIR:-/tmp}/pikro-tools-cache"
BIN_PATH="$CACHE_DIR/pikro-wordmark-studio"

mkdir -p "$CACHE_DIR"

if [[ ! -x "$BIN_PATH" || "$SOURCE_SWIFT" -nt "$BIN_PATH" ]]; then
  swiftc -O "$SOURCE_SWIFT" -o "$BIN_PATH"
fi

export PIKRO_REPO_ROOT="$REPO_ROOT"

if [[ $# -eq 0 ]]; then
  exec "$BIN_PATH" --gui
fi

if [[ "$1" == "--cli" ]]; then
  shift
  exec "$BIN_PATH" "$@"
fi

exec "$BIN_PATH" "$@"
