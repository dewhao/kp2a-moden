#!/usr/bin/env bash
# ---------------------------------------------------------------------------
# apply.sh — 把 qrfix 修复覆盖到 keepass2android/ 源码树（仅构建用）
#
# 用法（在仓库根目录执行）:
#   bash qrfix/build/apply.sh
#
# 说明:
#  - keepass2android/ 是 pristine 的 v1.16-r2 基准克隆，不纳入本工作区 Git 托管；
#  - 本脚本只做"构建期临时覆盖"，执行 qrfix/build/restore.sh 可随时恢复基线；
#  - 修改的权威副本永远保存在 qrfix/src/ 下（由本仓库 Git 托管）。
# ---------------------------------------------------------------------------
set -euo pipefail
cd "$(dirname "$0")/../.."

SRC=qrfix/src/keepass2android-app
DST=keepass2android/src/keepass2android-app

if [ ! -d keepass2android/.git ]; then
  echo "错误: 未找到 keepass2android/ 基准仓库。请先克隆 v1.16-r2。" >&2
  exit 1
fi

echo "基线 commit: $(git -C keepass2android rev-parse HEAD)"
cat qrfix/BASELINE.txt

# 覆盖修改过的文件
cp -v "$SRC/EntryEditActivity.cs"            "$DST/EntryEditActivity.cs"
cp -v "$SRC/keepass2android-app.csproj"      "$DST/keepass2android-app.csproj"
cp -v "$SRC/Resources/values/strings.xml"    "$DST/Resources/values/strings.xml"
cp -v "$SRC/Manifests/AndroidManifest_net.xml"    "$DST/Manifests/AndroidManifest_net.xml"
cp -v "$SRC/Manifests/AndroidManifest_nonet.xml" "$DST/Manifests/AndroidManifest_nonet.xml"
cp -v "$SRC/Manifests/AndroidManifest_debug.xml" "$DST/Manifests/AndroidManifest_debug.xml"

# 新增文件（基线中不存在）
cp -v "$SRC/ScanQrActivity.cs"               "$DST/ScanQrActivity.cs"
cp -v "$SRC/Resources/layout/scan_qr.xml"    "$DST/Resources/layout/scan_qr.xml"

echo
echo "覆盖完成。构建完成后请执行 bash qrfix/build/restore.sh 恢复基线。"
git -C keepass2android status --porcelain || true
