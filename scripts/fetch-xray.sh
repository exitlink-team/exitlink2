#!/usr/bin/env bash
# Fetch the release binary, not a moving "latest" build. Digests match the release asset metadata and .dgst files.
set -euo pipefail
version=v26.6.27
case "${1:-$(uname -m)}" in
    x64|x86_64) asset=Xray-linux-64.zip; sha=b3e5902d06d6282fe53cfa2fc426058b9aeaa429b2c812e20887cd47f26d08bf ;;
    arm64|aarch64) asset=Xray-linux-arm64-v8a.zip; sha=13a251379bea366c2cf10363ad71e75734193d401f26f518bf0c25e5c8f8c931 ;;
    *) echo 'Expected linux-x64 or linux-arm64 hardware.' >&2; exit 1 ;;
esac
out=${2:-tools/xray}
archive=$(mktemp)
trap 'rm -f -- "$archive"' EXIT
curl --proto '=https' --proto-redir '=https' --fail -sSL --retry 3 \
    "https://github.com/XTLS/Xray-core/releases/download/$version/$asset" -o "$archive"
printf '%s  %s\n' "$sha" "$archive" | sha256sum --check -
mkdir -p "$out"
unzip -oq "$archive" xray -d "$out"
chmod 755 "$out/xray"
