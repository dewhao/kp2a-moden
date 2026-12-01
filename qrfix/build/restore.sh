#!/usr/bin/env bash
# ---------------------------------------------------------------------------
# restore.sh — 把 keepass2android/ 源码树恢复为干净的 v1.16-r2 基线
#
# 用法（在仓库根目录执行）:
#   bash qrfix/build/restore.sh
#
# 说明: 删除的是构建期临时覆盖/新增的文件（权威副本仍在 qrfix/src/ 下，
# 由本仓库 Git 托管），并 checkout 基准仓库的被修改文件。
# ---------------------------------------------------------------------------
set -euo pipefail
cd "$(dirname "$0")/../.."

DST=keepass2android/src/keepass2android-app

# 删除构建期新增的文件（qrfix/src/ 中留有权威副本）
rm -fv "$DST/ScanQrActivity.cs" "$DST/Resources/layout/scan_qr.xml"

# 恢复被覆盖的文件到基线
git -C keepass2android checkout -- .

echo
echo "恢复完成，基准仓库状态（应为空）:"
git -C keepass2android status --porcelain
echo "OK"
