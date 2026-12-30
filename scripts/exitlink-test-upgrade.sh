#!/usr/bin/env bash
# ExitLink 测试通道升级脚本（只认 -test.N 的预发布版，绝不碰正式 latest）
#
#   bash exitlink-test-upgrade.sh            # 有更新的测试版就升，已经是新的就什么都不做
#   bash exitlink-test-upgrade.sh --check    # 只看本机和测试通道各是什么版本
#   bash exitlink-test-upgrade.sh --force    # 不管版本号，重装最新测试版
#   bash exitlink-test-upgrade.sh --tag v1.10.0-test.2   # 装指定的测试版
#
# 适合挂 cron（每天凌晨自己看一次）：
#   30 4 * * * bash /root/exitlink-test-upgrade.sh >> /var/log/exitlink-test-upgrade.log 2>&1
set -euo pipefail

REPO="${EXITLINK_REPO:-lkxkk7680-eng/exitlink2}"
APP_DIR="${EXITLINK_APP_DIR:-/root/exitlink-app}"
DATA_DIR="${EXITLINK_DATA_DIR:-/opt/exitlink/data}"
MODE=auto
CHECK_ONLY=0
FORCE=0
TARGET_TAG=""

say() { printf '\033[36m==>\033[0m %s\n' "$*"; }
ok()  { printf '\033[32m  ✓\033[0m %s\n' "$*"; }
warn(){ printf '\033[33m  !\033[0m %s\n' "$*" >&2; }
die() { printf '\033[31m  ✗ %s\033[0m\n' "$*" >&2; exit 1; }

for arg in "$@"; do
    case $arg in
        --check) CHECK_ONLY=1 ;;
        --force) FORCE=1 ;;
        --tag) MODE=tag ;;
        --tag=*) TARGET_TAG=${arg#*=} ;;
        --help|-h)
            sed -n '2,12p' "$0" | sed 's/^# \{0,1\}//'
            exit 0 ;;
        v*-test.*) TARGET_TAG=$arg ;;
        *) [[ $MODE == tag && -z $TARGET_TAG ]] && TARGET_TAG=$arg || die "看不懂参数：$arg（用 --help 看用法）" ;;
    esac
done
[[ $MODE == tag && -z $TARGET_TAG ]] && die '--tag 后面要跟测试版号，例如 --tag v1.10.0-test.1'

# 不是 root 就自己 sudo 重跑一次，别让用户卡在这句提示上；真起不来再报错并带上实际 uid 方便排查。
UID_NOW=$(id -u 2>/dev/null || echo '?')
if [[ $UID_NOW != 0 ]]; then
    if command -v sudo >/dev/null 2>&1 && { sudo -n true 2>/dev/null || [[ -t 0 ]]; }; then
        say "当前不是 root（uid=$UID_NOW），用 sudo 重跑一次"
        exec sudo -E bash "$0" "$@"
    fi
    die "请用 root 运行（当前 uid=$UID_NOW；试 sudo bash $0）"
fi
command -v curl >/dev/null 2>&1 || die '缺 curl，先装：apt-get update && apt-get install -y curl ca-certificates（CentOS 用 yum）'

# ---------------- 本机现状 ----------------
INSTALLED=""
IN_DOCKER=0
if docker ps --format '{{.Names}}' 2>/dev/null | grep -qx exitlink; then
    IN_DOCKER=1
    INSTALLED=$(docker exec exitlink cat /opt/exitlink/current/VERSION 2>/dev/null | head -1 || true)
elif [[ -f /opt/exitlink/current/VERSION ]]; then
    INSTALLED=$(head -1 /opt/exitlink/current/VERSION)
fi

# ---------------- 测试通道最新版 ----------------
resolve_latest_test() {
    local atom tag
    # 用 releases.atom（不需要 token、不受 api.github.com 的 60 次/小时限流影响），
    # 条目本身就是按发布时间倒序，所以第一条带 -test. 的就是最新测试版。
    atom=$(curl -fsSL --retry 3 --retry-delay 2 --max-time 30 "https://github.com/$REPO/releases.atom") \
        || die '取发行列表失败，检查这台机器能不能出网（curl -I https://github.com）'

    tag=$(printf '%s' "$atom" \
        | grep -oE 'releases/tag/v[0-9][0-9A-Za-z._-]*-test\.[0-9]+' \
        | sed 's|.*releases/tag/||' | head -1 || true)
    [[ -n $tag ]] || die "这个仓库还没有任何测试版（tag 形如 v1.10.0-test.1 且是预发布）。正式版请用 exitlink-deploy.sh。"
    printf '%s' "$tag"
}

if [[ -n $TARGET_TAG ]]; then
    [[ $TARGET_TAG == *-test.* ]] || die "测试通道只装 -test.N 的版本，$TARGET_TAG 不是测试版"
    NEW_TAG=$TARGET_TAG
else
    NEW_TAG=$(resolve_latest_test)
fi
NEW_VER=${NEW_TAG#v}

printf '\n  ExitLink 测试通道\n'
printf '  仓库      : %s\n' "$REPO"
printf '  本机版本  : %s\n' "${INSTALLED:-未安装}"
printf '  测试最新  : %s\n\n' "$NEW_TAG"

if [[ $CHECK_ONLY -eq 1 ]]; then
    if [[ -z $INSTALLED ]]; then
        printf '  结论：这台机器还没装 ExitLink。\n'
    elif [[ $INSTALLED == "$NEW_VER" ]]; then
        printf '  结论：已经是测试通道最新版。\n'
    else
        printf '  结论：可以升级（%s → %s）。\n' "$INSTALLED" "$NEW_VER"
    fi
    exit 0
fi

if [[ -n $INSTALLED && $INSTALLED == "$NEW_VER" && $FORCE -eq 0 ]]; then
    ok "已经是 $NEW_VER，不用动。要重装加 --force。"
    exit 0
fi

# 已经装的是正式版时提醒一句：测试通道会把程序目录换成测试包，数据目录不动。
if [[ -n $INSTALLED && $INSTALLED != *-* ]]; then
    warn "本机现在是正式版 $INSTALLED，这个脚本会把它换成测试版 $NEW_VER（数据不受影响，随时可以跑正式部署脚本退回最新正式版）。"
fi

work=$(mktemp -d /tmp/exitlink-test.XXXXXXXX)
trap 'rm -rf -- "$work"' EXIT

ARCH=$(uname -m)
case $ARCH in x86_64|amd64) ARCH=x64 ;; aarch64|arm64) ARCH=arm64 ;; *) die "不支持的架构：$ARCH" ;; esac
PKG="exitlink-linux-$ARCH.tar.gz"

say "下载测试包（$NEW_TAG）"
for f in "$PKG" "$PKG.sha256" exitlink-deploy.sh; do
    curl -fL --retry 3 --retry-delay 2 \
        "https://github.com/$REPO/releases/download/$NEW_TAG/$f" -o "$work/$f" \
        || die "下载 $f 失败。这个测试版可能没传全资产，找发版的人确认。"
done
ok "下载完成（$(wc -c < "$work/$PKG") 字节）"

say '校验 sha256'
expected=$(awk 'NR==1{print $1}' "$work/$PKG.sha256")
actual=$(sha256sum "$work/$PKG" | awk '{print $1}')
[[ $expected == "$actual" ]] || die "校验失败：期望 $expected，实际 $actual"
ok "校验通过（$actual）"

say '执行安装（原生走 systemd，老系统自动走 Docker；数据目录保留）'
bash "$work/exitlink-deploy.sh" --package "$work/$PKG" --version "$NEW_TAG"

say '完成'
installed_after=""
if docker ps --format '{{.Names}}' 2>/dev/null | grep -qx exitlink; then
    installed_after=$(docker exec exitlink cat /opt/exitlink/current/VERSION 2>/dev/null | head -1 || true)
else
    installed_after=$(head -1 /opt/exitlink/current/VERSION 2>/dev/null || true)
fi
printf '  装完版本 : %s（期望 %s）\n' "${installed_after:-未知}" "$NEW_VER"
printf '  数据目录 : %s\n' "$DATA_DIR"
printf '  回到正式 : bash /root/exitlink-deploy.sh（会装回最新正式版）\n'
[[ $installed_after == "$NEW_VER" ]] || warn '版本号对不上，把上面的输出发出来看看。'
