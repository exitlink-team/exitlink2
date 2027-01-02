#!/usr/bin/env bash
set -euo pipefail
cd "$(dirname "$0")/.."
case ${1:-} in x64|arm64) arch=$1 ;; *) echo 'Usage: bash scripts/package.sh x64|arm64' >&2; exit 1 ;; esac
echo 'Release policy: ExitLink.Commercial.Policy.dll (pinned runtime component for account verification)'
(cd components && sha256sum --check ExitLink.Commercial.Policy.dll.sha256)
mkdir -p artifacts
stage=$(mktemp -d "$PWD/artifacts/stage.XXXXXXXX")
trap '[[ "$stage" = "$PWD"/artifacts/stage.* ]] && rm -rf -- "$stage"' EXIT
dotnet publish src/ExitLink.Web -c Release --self-contained true -r "linux-$arch" -o "$stage" -p:DebugType=None -p:ExitLinkCommercialPolicy=true
bash scripts/fetch-xray.sh "$arch" "$stage/tools/xray"
python3 scripts/bundle.py "$arch" "$stage"
