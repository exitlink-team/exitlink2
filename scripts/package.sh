#!/usr/bin/env bash
set -euo pipefail
cd "$(dirname "$0")/.."
case ${1:-} in x64|arm64) arch=$1 ;; *) echo 'Usage: bash scripts/package.sh x64|arm64' >&2; exit 1 ;; esac
mkdir -p artifacts
stage=$(mktemp -d "$PWD/artifacts/stage.XXXXXXXX")
trap '[[ "$stage" = "$PWD"/artifacts/stage.* ]] && rm -rf -- "$stage"' EXIT
dotnet publish src/ExitLink.Web -c Release --self-contained true -r "linux-$arch" -o "$stage" -p:DebugType=None
bash scripts/fetch-xray.sh "$arch" "$stage/tools/xray"
python3 scripts/bundle.py "$arch" "$stage"
# 脚本类资产每次打包都从仓库同步到 artifacts，避免上传到 Release 的是旧副本。
cp -f scripts/exitlink-deploy.sh scripts/exitlink-update.sh scripts/exitlink-test-upgrade.sh install.sh artifacts/
