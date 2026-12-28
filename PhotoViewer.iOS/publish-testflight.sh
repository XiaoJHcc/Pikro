#!/bin/bash
# 用法：bash publish-testflight.sh --edition standard|ai [--build-number 正整数] [--archive-only]
# 每次只处理一个产品。默认从同 Bundle ID、同版本的最近上传归档递增，首包为 1。
# 可显式指定更高的构建号（例如换机后接续 App Store Connect 的记录）。
# --archive-only 只在 artifacts/scratch 中归档并校验，不导出、不上传。
set -euo pipefail

usage() {
    sed -n '2,5p' "$0" | sed 's/^# \{0,1\}//'
}

EDITION=""
ARCHIVE_ONLY=0
BUILD=""

while [[ $# -gt 0 ]]; do
    case "$1" in
        --edition)
            if [[ $# -lt 2 ]]; then
                echo "--edition 需要 standard 或 ai" >&2
                exit 1
            fi
            EDITION="$2"
            shift 2
            ;;
        --edition=*)
            EDITION="${1#*=}"
            shift
            ;;
        --build-number)
            if [[ $# -lt 2 || ! "$2" =~ ^[1-9][0-9]*$ ]]; then
                echo "--build-number 需要正整数" >&2
                exit 1
            fi
            BUILD="$2"
            shift 2
            ;;
        --archive-only)
            ARCHIVE_ONLY=1
            shift
            ;;
        -h|--help)
            usage
            exit 0
            ;;
        *)
            echo "未知参数：$1" >&2
            usage >&2
            exit 1
            ;;
    esac
done

case "${EDITION}" in
    standard|ai)
        ;;
    both)
        echo "--edition 只能指定一个版本：双变体必须分两次归档。" >&2
        exit 1
        ;;
    "")
        echo "必须显式指定 --edition standard 或 --edition ai：TestFlight 不允许一次构建两个变体。" >&2
        usage >&2
        exit 1
        ;;
    *)
        echo "--edition 只接受 standard 或 ai：${EDITION}" >&2
        exit 1
        ;;
esac

fail() {
    echo "FAIL: $1" >&2
    exit 1
}

SCRIPT_DIR="$(cd "$(dirname "$0")" && pwd)"
REPO_ROOT="$(cd "${SCRIPT_DIR}/.." && pwd)"
BUILD_PROPS="${REPO_ROOT}/Directory.Build.props"
source "${SCRIPT_DIR}/edition-identity.sh"
pv_load_edition_identity "${EDITION}" "${BUILD_PROPS}" \
    || fail "无法从 ${BUILD_PROPS} 读取 ${EDITION} 版产品身份（Bundle ID / 显示名 / 分发名 / DINO 能力）。"
DISPLAY_NAME="${PV_DISPLAY_NAME}"
PACKAGE_PRODUCT="${PV_DISTRIBUTION_NAME}"
PACKAGE_ID="${PV_PACKAGE_ID}"
DINO="${PV_ENABLE_DINO}"
VERSION="$(sed -n 's:.*<AppVersion>\(.*\)</AppVersion>.*:\1:p' "${BUILD_PROPS}" | head -n 1)"
OUTPUT_DIR="${REPO_ROOT}/release/testflight/${EDITION}"
LATEST_BUILD="$(pv_latest_testflight_build "$OUTPUT_DIR" "$PACKAGE_ID" "$VERSION")"
BUILD="${BUILD:-$((LATEST_BUILD + 1))}"
if [[ "$ARCHIVE_ONLY" -eq 0 && "$BUILD" -le "$LATEST_BUILD" ]]; then
    echo "FAIL: $PACKAGE_ID $VERSION 已上传构建 ${LATEST_BUILD}，请指定更高的构建号。" >&2
    exit 1
fi
ARCHIVE_NAME="${PACKAGE_PRODUCT}-${VERSION}-${BUILD}.xcarchive"
ARCHIVE_PATH="${OUTPUT_DIR}/${ARCHIVE_NAME}"
EXPORT_OPTIONS="${SCRIPT_DIR}/ExportOptions.AppStore.Local.plist"
EXPORT_OPTIONS_SAMPLE="${SCRIPT_DIR}/ExportOptions.AppStore.Local.sample.plist"
[[ -n "${VERSION}" && -n "${BUILD}" ]] || fail "未能确定市场版本或 TestFlight 构建号"
command -v python3 >/dev/null 2>&1 || fail "应用图标生成需要 python3"
python3 "${REPO_ROOT}/Tools/generate-app-icons.py"
if [[ "${ARCHIVE_ONLY}" -eq 0 && ! -f "${EXPORT_OPTIONS}" ]]; then
    fail "缺少 ${EXPORT_OPTIONS}；请从同目录 .sample.plist 复制，为两个 Bundle ID 填写描述文件并填入本机 Team ID。"
fi

if [[ "$ARCHIVE_ONLY" -eq 0 ]]; then
    [[ "$(plutil -extract manageAppVersionAndBuildNumber raw "$EXPORT_OPTIONS")" == false ]] \
        || fail "上传配置必须关闭 Xcode 自动改写版本和构建号。"
fi

# 签名资料按 edition 选：ExportOptions 的 provisioningProfiles 以 Bundle ID 为键。
# 上传路径必须使用本机 plist 的双映射；--archive-only 在本地缺该映射时退回仓库内
# .sample.plist 的约定名，仍然按 Bundle ID 校验并打印来源。
PROFILE_PLIST="${EXPORT_OPTIONS}"
PROVISION_PROFILE=""
if [[ -f "${PROFILE_PLIST}" ]]; then
    PROVISION_PROFILE="$(pv_require_profile_mapping "${PROFILE_PLIST}" "${PACKAGE_ID}" "${EDITION}" 2>/dev/null || true)"
fi
if [[ -z "${PROVISION_PROFILE}" && "${ARCHIVE_ONLY}" -eq 1 && -f "${EXPORT_OPTIONS_SAMPLE}" ]]; then
    PROFILE_PLIST="${EXPORT_OPTIONS_SAMPLE}"
    PROVISION_PROFILE="$(pv_require_profile_mapping "${PROFILE_PLIST}" "${PACKAGE_ID}" "${EDITION}" 2>/dev/null || true)"
    if [[ -n "${PROVISION_PROFILE}" ]]; then
        echo "注意：本地签名资料缺少 ${EDITION} 版映射，按仓库内 .sample.plist 的描述文件约定名归档（仅 --archive-only 允许）。"
    fi
fi
if [[ -z "${PROVISION_PROFILE}" ]]; then
    echo "FAIL: ${EXPORT_OPTIONS} 的 provisioningProfiles 必须同时映射两个产品：" >&2
    echo "      cc.xiaojh.pikro → <standard 描述文件名>，cc.xiaojh.pikro.ai → <AI 描述文件名>（见同目录 .sample.plist）。" >&2
    exit 1
fi

SCRATCH="${REPO_ROOT}/artifacts/scratch/ios-testflight-export"
mkdir -p "$SCRATCH"
STAGING_DIR="$(mktemp -d "$SCRATCH/$EDITION-$VERSION-$BUILD.XXXXXX")"
STAGING_ARCHIVE="$STAGING_DIR/$ARCHIVE_NAME"
EXPORT_DIR="$STAGING_DIR/export"

echo "=== ${DISPLAY_NAME} ${VERSION}（${BUILD}，${PACKAGE_ID}，DINO=${DINO}）TestFlight 归档 ==="
echo "描述文件：${PROVISION_PROFILE}（来源 ${PROFILE_PLIST}）"
dotnet publish "${SCRIPT_DIR}/PhotoViewer.iOS.csproj" \
    -c Release \
    -r ios-arm64 \
    -p:PhotoViewerEdition="${EDITION}" \
    -p:AppBuildNumber="$BUILD" \
    -p:ArchiveOnBuild=true \
    -p:ArchiveDir="${STAGING_ARCHIVE}" \
    -p:CodesignKey="Apple Distribution" \
    -p:CodesignProvision="${PROVISION_PROFILE}" \
    -p:AutomaticProvisioning=false

bash "${SCRIPT_DIR}/validate-testflight-archive.sh" "$STAGING_ARCHIVE" --edition "$EDITION" --build-number "$BUILD"

if [[ "$ARCHIVE_ONLY" -eq 1 ]]; then
    echo "本机归档：${STAGING_ARCHIVE}（未导出、未上传）"
    exit 0
fi

echo "=== 导出分发材料 ==="
DESTINATION="$(/usr/libexec/PlistBuddy -c 'Print :destination' "${EXPORT_OPTIONS}" 2>/dev/null || echo "")"
mkdir -p "${EXPORT_DIR}"
xcodebuild -exportArchive \
    -archivePath "${STAGING_ARCHIVE}" \
    -exportOptionsPlist "${EXPORT_OPTIONS}" \
    -exportPath "${EXPORT_DIR}" \
    -allowProvisioningUpdates

if [[ "${DESTINATION}" == "upload" ]]; then
    # 导出或上传失败时，保留上次上传的归档及 dSYM。
    mkdir -p "$OUTPUT_DIR"
    mv "$STAGING_ARCHIVE" "$ARCHIVE_PATH"
    find "$OUTPUT_DIR" -mindepth 1 -maxdepth 1 -name '*.xcarchive' ! -name "$ARCHIVE_NAME" -exec rm -rf {} +
    echo "已上传 App Store Connect，归档及 dSYM：$ARCHIVE_PATH"
else
    echo "本机导出：${EXPORT_DIR}（未上传）"
fi
