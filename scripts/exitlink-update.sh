#!/usr/bin/env bash
# =============================================================================
# ExitLink 一键升级（Docker 部署版）
#
#   bash update.sh                 升级到 GitHub 上最新正式版
#   bash update.sh v1.5.0          升级到指定版本
#   bash update.sh --rollback      回滚到最近一次备份
#   bash update.sh --check         只看有没有新版本，不动手
#   bash update.sh --dry-run       把要做的动作打印一遍，不真改
#   bash update.sh --no-restart    只换文件，不重启容器
#
# 做什么：下载 release → 校验 sha256 → 备份当前程序目录 → 覆盖文件 → 保留你本地的
# appsettings.json（深度合并）→ 重启容器 → 健康检查；失败自动回滚。
# 不碰数据目录（默认 /opt/exitlink/data），所以账号、节点、日志都在。
# =============================================================================
set -euo pipefail

REPO="${EXITLINK_REPO:-lkxkk7680-eng/exitlink2}"
APP_DIR="${EXITLINK_APP_DIR:-/root/exitlink-app}"
DATA_DIR="${EXITLINK_DATA_DIR:-/opt/exitlink/data}"
CONTAINER="${EXITLINK_CONTAINER:-exitlink}"
BACKUP_ROOT="${EXITLINK_BACKUP_DIR:-/root/exitlink-app.bak}"
KEEP_BACKUPS="${EXITLINK_KEEP_BACKUPS:-3}"
TAG=""
MODE="update"
DRY_RUN=0
NO_RESTART=0
FORCE=0

say()  { printf '\033[1;34m[%s]\033[0m %s\n' "$(date +%H:%M:%S)" "$*"; }
ok()   { printf '\033[1;32m  ✓\033[0m %s\n' "$*"; }
warn() { printf '\033[1;33m  !\033[0m %s\n' "$*"; }
die()  { printf '\033[1;31m  ✗ %s\033[0m\n' "$*" >&2; exit 1; }

usage() { sed -n '3,15p' "$0" | sed 's/^# \{0,1\}//'; exit 0; }

while [[ $# -gt 0 ]]; do
  case $1 in
    -h|--help) usage ;;
    --rollback) MODE="rollback"; shift ;;
    --check) MODE="check"; shift ;;
    --dry-run) DRY_RUN=1; shift ;;
    --no-restart) NO_RESTART=1; shift ;;
    --force) FORCE=1; shift ;;
    -*) die "未知参数：$1（用 --help 看用法）" ;;
    *) TAG=$1; shift ;;
  esac
done

run() { if [[ $DRY_RUN -eq 1 ]]; then printf '  [dry-run] %s\n' "$*"; else "$@"; fi; }

# ---------- 环境自检 ----------
say "环境自检"
[[ $EUID -eq 0 ]] || die "要用 root 跑：sudo bash $0"
command -v docker >/dev/null || die "没找到 docker 命令"
command -v curl   >/dev/null || die "没找到 curl 命令"
[[ -d $APP_DIR ]] || die "找不到程序目录 $APP_DIR（用 EXITLINK_APP_DIR 指定）"
docker ps -a --format '{{.Names}}' | grep -qx "$CONTAINER" || die "找不到容器 $CONTAINER（用 EXITLINK_CONTAINER 指定）"
CURRENT=$(cat "$APP_DIR/VERSION" 2>/dev/null | tr -d '[:space:]' || true)
ok "程序目录 $APP_DIR，当前版本 ${CURRENT:-未知}，容器 $CONTAINER"

# ---------- 回滚 ----------
if [[ $MODE == rollback ]]; then
  [[ -d $BACKUP_ROOT ]] || die "没有备份目录 $BACKUP_ROOT"
  latest=$(ls -1t "$BACKUP_ROOT"/app-*.tar.gz 2>/dev/null | head -1 || true)
  [[ -n $latest ]] || die "没有可用的备份包"
  say "回滚到 $latest"
  run tar -xzf "$latest" -C "$APP_DIR"
  ok "文件已还原"
  if [[ $NO_RESTART -eq 0 ]]; then
    run docker restart "$CONTAINER" >/dev/null
    ok "容器已重启"
  fi
  exit 0
fi

# ---------- 解析目标版本 ----------
if [[ -z $TAG ]]; then
  say "查询 GitHub 最新正式版"
  json=$(curl -fsSL --connect-timeout 10 --max-time 25 "https://api.github.com/repos/$REPO/releases/latest" 2>/dev/null || true)
  TAG=$(printf '%s' "$json" | grep -m1 '"tag_name"' | sed 's/.*: *"//; s/".*//')
  [[ -n $TAG ]] || die "查不到最新版本（GitHub 连不上或仓库没有 release）。可以手动指定：bash $0 v1.5.0"
  ok "最新正式版：$TAG"
else
  say "目标版本：$TAG"
fi

if [[ $MODE == check ]]; then
  if [[ ${CURRENT:-} == "$TAG" ]]; then ok "已经是最新版"; else warn "有新版本：$TAG（当前 ${CURRENT:-未知}），直接跑 bash $0 升级"; fi
  exit 0
fi

if [[ ${CURRENT:-} == "$TAG" && $FORCE -eq 0 ]]; then
  ok "已经是 $TAG，不用更新（要强制重装加 --force）"
  exit 0
fi

BASE="https://github.com/$REPO/releases/download/$TAG"

if [[ $DRY_RUN -eq 1 ]]; then
  say "演练模式，不做任何修改。正式执行时会做："
  cat <<PLAN
    1) 下载 $BASE/exitlink-linux-x64.tar.gz 并校验 sha256
    2) 备份 $APP_DIR → $BACKUP_ROOT/app-$TAG-$(date +%Y%m%d-%H%M%S).tar.gz（保留最近 $KEEP_BACKUPS 份）
    3) 清空 $APP_DIR 内容并把新包解开（保留你本地的 appsettings.json，深度合并）
    4) docker restart $CONTAINER，轮询面板 HTTP 直到起来；90 秒无响应自动回滚
PLAN
  exit 0
fi

# ---------- 下载 + 校验 ----------
WORK=$(mktemp -d /tmp/exitlink-update.XXXXXX)
trap 'rm -rf "$WORK"' EXIT
PKG="$WORK/exitlink-linux-x64.tar.gz"

say "下载 $TAG"
if [[ -n ${EXITLINK_ARCHIVE:-} ]]; then
  [[ -f $EXITLINK_ARCHIVE ]] || die "EXITLINK_ARCHIVE 指向的文件不存在：$EXITLINK_ARCHIVE"
  cp -f "$EXITLINK_ARCHIVE" "$PKG"; ok "使用本地包 $EXITLINK_ARCHIVE"
else
curl -fL --connect-timeout 15 --max-time 900 --retry 3 --retry-delay 2 -o "$PKG" "$BASE/exitlink-linux-x64.tar.gz" \
  || die "下载失败：$BASE/exitlink-linux-x64.tar.gz（网络到不了 GitHub 就手动把包装到服务器，然后用 EXITLINK_ARCHIVE=/路径/包.tar.gz 重跑）"
fi
if [[ -z ${EXITLINK_ARCHIVE:-} ]]; then
  curl -fsSL --connect-timeout 15 --max-time 60 -o "$WORK/pkg.sha256" "$BASE/exitlink-linux-x64.tar.gz.sha256" 2>/dev/null \
    || warn "没取到官方 sha256，跳过校验"
fi
if [[ -s $WORK/pkg.sha256 ]]; then
  want=$(awk '{print $1}' "$WORK/pkg.sha256")
  got=$(sha256sum "$PKG" | awk '{print $1}')
  [[ $want == "$got" ]] || die "sha256 不匹配（期望 $want，实际 $got），包可能被改过，已中止"
  ok "sha256 校验通过"
fi

say "解包检查"
run tar -xzf "$PKG" -C "$WORK"
[[ -f $WORK/VERSION ]] || die "包结构不对：没有 VERSION"
PKG_VERSION=$(tr -d '[:space:]' < "$WORK/VERSION")
[[ $PKG_VERSION == "$TAG" ]] || die "包里的版本是 $PKG_VERSION，和目标 $TAG 不一致，已中止"
for f in ExitLink.Web tools/xray/xray; do
  [[ -f $WORK/$f ]] || die "包结构不对：缺 $f"
done
ok "包版本 $PKG_VERSION，文件齐全"

# ---------- 备份 ----------
STAMP=$(date +%Y%m%d-%H%M%S)
mkdir -p "$BACKUP_ROOT"
say "备份当前程序目录（不含数据）"
run tar -czf "$BACKUP_ROOT/app-$PKG_VERSION-$STAMP.tar.gz" -C "$APP_DIR" .
ok "备份：$BACKUP_ROOT/app-$PKG_VERSION-$STAMP.tar.gz"
ls -1t "$BACKUP_ROOT"/app-*.tar.gz | tail -n +$((KEEP_BACKUPS + 1)) | while read -r old; do
  run rm -f "$old"; ok "清理旧备份 $(basename "$old")"
done

# ---------- 覆盖文件（保留本地 appsettings.json） ----------
KEEP_CFG="$WORK/appsettings.local.json"
HAD_CFG=0
if [[ -f $APP_DIR/appsettings.json ]]; then
  cp -f "$APP_DIR/appsettings.json" "$KEEP_CFG"; HAD_CFG=1
fi

say "覆盖程序文件"
# /root/exitlink-app 是容器的 bind 源，只能清空内容，不能删目录本身。
run find "$APP_DIR" -mindepth 1 -maxdepth 1 -exec rm -rf {} +
run cp -a "$WORK"/. "$APP_DIR"/

if [[ $HAD_CFG -eq 1 ]]; then
  if command -v python3 >/dev/null; then
    # 深度合并：新版默认配置打底，用户本地值优先，保证新增的配置项也在。
    if python3 - "$KEEP_CFG" "$APP_DIR/appsettings.json" <<'PY'
import json, sys
local_path, base_path = sys.argv[1], sys.argv[2]
def load(p):
    with open(p, encoding='utf-8-sig') as f:
        return json.load(f)
def merge(b, l):
    out = dict(b)
    for k, v in l.items():
        out[k] = merge(out[k], v) if isinstance(v, dict) and isinstance(out.get(k), dict) else v
    return out
merged = merge(load(base_path), load(local_path))
with open(base_path, 'w', encoding='utf-8') as f:
    json.dump(merged, f, ensure_ascii=False, indent=2)
PY
    then
      ok "appsettings.json 已按「本地值优先」合并（你的 Urls / 连接串不会被覆盖）"
    else
      cp -f "$KEEP_CFG" "$APP_DIR/appsettings.json"; warn "合并失败，已直接用你原来的 appsettings.json"
    fi
  else
    cp -f "$KEEP_CFG" "$APP_DIR/appsettings.json"
    warn "没有 python3，直接用你原来的 appsettings.json（新版新增配置项会走代码默认值）"
  fi
fi

NEW_VERSION=$(tr -d '[:space:]' < "$APP_DIR/VERSION" 2>/dev/null || true)
[[ $NEW_VERSION == "$TAG" ]] || die "落盘后 VERSION 是 $NEW_VERSION，不是 $TAG；备份在 $BACKUP_ROOT，可 --rollback"
ok "文件已就位：$NEW_VERSION"

# ---------- 重启 + 健康检查 ----------
if [[ $NO_RESTART -eq 1 ]]; then
  warn "已跳过重启，新版本在下次重启容器后生效"
  exit 0
fi

say "重启容器"
run docker restart "$CONTAINER" >/dev/null

PORT=$(grep -A3 '"Urls"' "$APP_DIR/appsettings.json" 2>/dev/null | grep -oE ':[0-9]{2,5}' | head -1 | tr -d ':' || true)
PORT=${PORT:-5080}
SCHEME=https
grep -q '"Urls"[[:space:]]*:[[:space:]]*"http://' "$APP_DIR/appsettings.json" 2>/dev/null && SCHEME=http
say "等待面板起来（$SCHEME://127.0.0.1:$PORT，最多 90 秒）"
up=0
for _ in $(seq 1 45); do
  code=$(curl -k -s -o /dev/null -m 3 -w '%{http_code}' "$SCHEME://127.0.0.1:$PORT/" 2>/dev/null || true)
  if [[ $code =~ ^(200|302|401|303)$ ]]; then up=1; break; fi
  sleep 2
done

if [[ $up -eq 1 ]]; then
  ok "面板已响应（HTTP $code），版本 $NEW_VERSION 生效"
  docker logs --tail 5 "$CONTAINER" 2>&1 | sed 's/^/    /' || true
  say "完成。数据目录 $DATA_DIR 没动过；旧版本备份在 $BACKUP_ROOT"
else
  warn "90 秒内没等到面板响应，自动回滚"
  latest=$(ls -1t "$BACKUP_ROOT"/app-*.tar.gz | head -1)
  tar -xzf "$latest" -C "$APP_DIR"
  docker restart "$CONTAINER" >/dev/null || true
  die "已回滚到 $(basename "$latest")。看日志排查：docker logs --tail 80 $CONTAINER"
fi
