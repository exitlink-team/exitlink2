#!/usr/bin/env bash
# ExitLink 一键自动部署 / 升级脚本
#
# 自动判断这台机器该怎么装：
#   1) 系统够新（glibc >= 2.34）且有 systemd（Debian 12 / Ubuntu 22.04+ / AlmaLinux 9 等）
#      → 走原生 systemd 安装，数据在 /opt/exitlink/data，HTTPS 面板；
#   2) 系统太老（CentOS 7 / 8、Rocky 8、Ubuntu 20.04 等，glibc < 2.34）
#      → 走 Docker 方案：不升级系统，只用一个 Debian 12 的运行环境跑程序，
#        程序目录 /root/exitlink-app，数据 /opt/exitlink/data，面板 http://IP:5080。
#
# 用法（root 执行）：
#   bash exitlink-deploy.sh                     # 自动判断，装最新版
#   bash exitlink-deploy.sh --check             # 只看这套机器会走哪条路，不动手
#   bash exitlink-deploy.sh --dry-run           # 打出要执行的步骤，不动手
#   bash exitlink-deploy.sh --native            # 强制原生安装
#   bash exitlink-deploy.sh --docker            # 强制 Docker 方案
#   bash exitlink-deploy.sh --version v1.6.1    # 指定版本（默认最新）
#   bash exitlink-deploy.sh --port 5080         # 面板端口（默认 5080，仅 Docker 方案可改）
#   bash exitlink-deploy.sh --package ./exitlink-linux-x64.tar.gz   # 用本地包（GitHub 下不动时）
#   bash exitlink-deploy.sh --rebuild-image     # 强制重建 Docker 运行环境镜像
#   bash exitlink-deploy.sh --self-signed       # 原生安装时不用公网证书（浏览器提示不安全，免开 80 端口）
#   bash exitlink-deploy.sh --loopback          # 原生安装时只监听本机（走 SSH 转发访问）
#   bash exitlink-deploy.sh --public=1.2.3.4    # 原生安装时指定公网 IP 签证书
#
# 升级就是重跑同一条命令：程序目录会被新版本覆盖，appsettings.json 与数据目录保留。
set -euo pipefail

REPO="${EXITLINK_REPO:-lkxkk7680-eng/exitlink2}"
APP_DIR="${EXITLINK_APP_DIR:-/root/exitlink-app}"
DATA_DIR="${EXITLINK_DATA_DIR:-/opt/exitlink/data}"
IMAGE_DIR="${EXITLINK_IMAGE_DIR:-/root/exitlink-image}"
IMAGE="${EXITLINK_IMAGE:-exitlink:base}"
CONTAINER="${EXITLINK_CONTAINER:-exitlink}"
PORT="${EXITLINK_PORT:-5080}"
DOCKER_STATIC_VERSION="${EXITLINK_DOCKER_VERSION:-24.0.9}"

MODE=auto
TARGET_VERSION=
LOCAL_PKG=
DRY_RUN=0
CHECK_ONLY=0
REBUILD_IMAGE=0
NO_FIREWALL=0
INSTALL_FLAGS=()

CLEANUP_DIRS=()
cleanup() {
    local d
    for d in "${CLEANUP_DIRS[@]:-}"; do
        [[ -n $d && $d == /tmp/exitlink-* ]] && rm -rf -- "$d"
    done
}
trap cleanup EXIT

say() { printf '\n==> %s\n' "$*"; }
ok()  { printf '    [ok] %s\n' "$*"; }
warn() { printf '    [注意] %s\n' "$*" >&2; }
die() { printf '\n[失败] %s\n' "$*" >&2; exit 1; }

# dry-run 时只打印命令
run() {
    if [[ $DRY_RUN -eq 1 ]]; then
        printf '    $ %s\n' "$*"
        return 0
    fi
    "$@"
}

run_sh() {
    if [[ $DRY_RUN -eq 1 ]]; then
        printf '    $ %s\n' "$*"
        return 0
    fi
    bash -c "$*"
}

usage() {
    awk 'NR>1 && /^#/ {sub(/^# ?/, ""); print; next} NR>1 {exit}' "$0"
    exit 0
}

while [[ $# -gt 0 ]]; do
    case $1 in
        --native) MODE=native ;;
        --docker) MODE=docker ;;
        --check) CHECK_ONLY=1 ;;
        --dry-run) DRY_RUN=1 ;;
        --rebuild-image) REBUILD_IMAGE=1 ;;
        --no-firewall) NO_FIREWALL=1 ;;
        --self-signed) INSTALL_FLAGS+=(--self-signed) ;;
        --loopback) INSTALL_FLAGS+=(--loopback) ;;
        --public) INSTALL_FLAGS+=(--public) ;;
        --public=*) INSTALL_FLAGS+=(--public=${1#*=}) ;;
        --version) [[ $# -ge 2 ]] || die '--version 后面要跟版本号，例如 --version v1.6.1'; TARGET_VERSION=$2; shift ;;
        --version=*) TARGET_VERSION=${1#*=} ;;
        --port) [[ $# -ge 2 ]] || die '--port 后面要跟端口号'; PORT=$2; shift ;;
        --port=*) PORT=${1#*=} ;;
        --package) [[ $# -ge 2 ]] || die '--package 后面要跟本地包路径'; LOCAL_PKG=$2; shift ;;
        --package=*) LOCAL_PKG=${1#*=} ;;
        -h|--help) usage ;;
        *) die "不认识的参数：$1（用 --help 看用法）" ;;
    esac
    shift
done

[[ $EUID -eq 0 ]] || die '请用 root 执行（前面加 sudo，或直接 root 登录）。'
[[ $(uname -s) == Linux ]] || die '只支持 Linux。'
[[ $PORT =~ ^[0-9]{2,5}$ ]] || die '--port 必须是数字，例如 5080。'

# ---------------- 系统识别 ----------------
OS_ID=unknown; OS_NAME='未知系统'; OS_VERSION=''
if [[ -r /etc/os-release ]]; then
    # shellcheck disable=SC1091
    . /etc/os-release
    OS_ID=${ID:-unknown}
    OS_NAME=${PRETTY_NAME:-${NAME:-$OS_ID}}
    OS_VERSION=${VERSION_ID:-}
fi

case $(uname -m) in
    x86_64|amd64) ARCH=x64; DOCKER_ARCH=x86_64 ;;
    aarch64|arm64) ARCH=arm64; DOCKER_ARCH=aarch64 ;;
    *) die "不支持的架构 $(uname -m)，目前只发 x64 与 arm64 的包。" ;;
esac

GLIBC=$(ldd --version 2>/dev/null | head -1 | grep -oE '[0-9]+\.[0-9]+$' || true)
[[ -n $GLIBC ]] || GLIBC=0.0
glibc_ok=0
_maj=${GLIBC%%.*}; _min=${GLIBC#*.}; _min=${_min%%.*}
if [[ $_maj -gt 2 ]] || { [[ $_maj -eq 2 ]] && [[ ${_min:-0} -ge 34 ]]; }; then glibc_ok=1; fi

SYSTEMD_OK=0
[[ -d /run/systemd/system ]] && command -v systemctl >/dev/null 2>&1 && SYSTEMD_OK=1

say '这台机器的情况'
printf '    系统      : %s\n' "$OS_NAME"
printf '    架构      : %s（%s）\n' "$(uname -m)" "$ARCH"
printf '    glibc     : %s %s\n' "$GLIBC" "$([[ $glibc_ok -eq 1 ]] && echo '（够新，能跑原生包）' || echo '（太老，原生包装不上）')"
printf '    systemd   : %s\n' "$([[ $SYSTEMD_OK -eq 1 ]] && echo '在跑' || echo '没有/没在跑')"
printf '    内存/磁盘 : %s MB / %s\n' "$(free -m 2>/dev/null | awk '/^Mem:/{print $2}')" "$(df -h / 2>/dev/null | awk 'NR==2{print $4" 可用"}')"

if [[ $MODE == auto ]]; then
    if [[ $glibc_ok -eq 1 && $SYSTEMD_OK -eq 1 ]]; then
        MODE=native
    else
        MODE=docker
    fi
fi

if [[ $MODE == native && ( $glibc_ok -eq 0 || $SYSTEMD_OK -eq 0 ) ]]; then
    warn "你要求原生安装，但这台机器 glibc=$GLIBC、systemd=$([[ $SYSTEMD_OK -eq 1 ]] && echo 有 || echo 无)，原生包里带的 .NET 运行库起不来。"
    die '改用不带 --native 的自动判断（会自动走 Docker 方案）。'
fi

case $MODE in
    native)
        say "结论：走原生 systemd 安装（程序 /opt/exitlink，数据 /opt/exitlink/data，面板 HTTPS :5080）"
        ;;
    docker)
        say "结论：走 Docker 方案（Debian 12 运行环境，程序 $APP_DIR，数据 $DATA_DIR，面板 http://IP:$PORT）"
        ;;
esac

if [[ $CHECK_ONLY -eq 1 ]]; then
    ok '只是检查，没有做任何改动。去掉 --check 才会真正安装。'
    exit 0
fi

# 精简版系统（Debian netinst、Debian 12 minimal 等）常常没装 curl，脚本下载安装包要用
ensure_curl() {
    command -v curl >/dev/null 2>&1 && return 0
    say '系统里没有 curl，先装一个（下载安装包要用）'
    if [[ $DRY_RUN -eq 1 ]]; then
        printf '    $ 用 apt-get / dnf / yum / apk / zypper 安装 curl\n'
        return 0
    fi
    if command -v apt-get >/dev/null 2>&1; then
        apt-get update -qq >/dev/null 2>&1 || true
        apt-get install -y --no-install-recommends curl ca-certificates >/dev/null 2>&1 || true
    elif command -v dnf >/dev/null 2>&1; then
        dnf install -y curl ca-certificates >/dev/null 2>&1 || true
    elif command -v yum >/dev/null 2>&1; then
        yum install -y curl ca-certificates >/dev/null 2>&1 || true
    elif command -v apk >/dev/null 2>&1; then
        apk add --no-cache curl ca-certificates >/dev/null 2>&1 || true
    elif command -v zypper >/dev/null 2>&1; then
        zypper -n install curl ca-certificates >/dev/null 2>&1 || true
    fi
    if ! command -v curl >/dev/null 2>&1; then
        warn '自动安装 curl 失败（软件源不通？）'
        die '请手动装 curl 后重跑：apt-get update && apt-get install -y curl（CentOS：yum install -y curl）'
    fi
    ok 'curl 已就绪'
}

ensure_curl

# 这台机器对外的公网 IP（客户浏览器要访问的那个），用于最后打印面板地址。
is_public_v4() {
    [[ $1 =~ ^([0-9]{1,3}\.){3}[0-9]{1,3}$ ]] || return 1
    case $1 in
        10.*|127.*|192.168.*|172.1[6-9].*|172.2[0-9].*|172.3[01].*|169.254.*) return 1 ;;
    esac
    return 0
}

detect_public_ip() {
    local v='' flag
    # 1) 显式 --public=IP 最准
    for flag in "${INSTALL_FLAGS[@]:-}"; do
        [[ $flag == --public=* ]] && { printf '%s' "${flag#--public=}"; return 0; }
    done
    # 2) 当前 SSH 连进来的那个地址（多网卡机器最靠这个）
    local ssh_host=''
    read -r _ _ ssh_host _ <<< "${SSH_CONNECTION:-}" || true
    if is_public_v4 "$ssh_host"; then printf '%s' "$ssh_host"; return 0; fi
    # 3) 云厂商元数据拿弹性 IP
    for v in \
        "$(curl -fsS --max-time 3 http://100.100.100.200/latest/meta-data/eipv4 2>/dev/null || true)" \
        "$(curl -fsS --max-time 3 http://metadata.tencentyun.com/latest/meta-data/public-ipv4 2>/dev/null || true)" \
        "$(curl -fsS --max-time 3 http://169.254.169.254/latest/meta-data/public-ipv4 2>/dev/null || true)"; do
        v=$(printf '%s' "$v" | tr -d '[:space:]')
        if is_public_v4 "$v"; then printf '%s' "$v"; return 0; fi
    done
    # 4) 本机网卡上直接配的公网 IP
    for v in $(hostname -I 2>/dev/null || true); do
        if is_public_v4 "$v"; then printf '%s' "$v"; return 0; fi
    done
    # 5) 公网回显（走 NAT 的机器只能这样拿出口 IP）
    for v in https://api.ipify.org https://ifconfig.me/ip https://ipinfo.io/ip https://ip.sb; do
        v=$(curl --noproxy '*' -4fsS --max-time 4 --max-filesize 64 "$v" 2>/dev/null | tr -d '[:space:]' || true)
        if is_public_v4 "$v"; then printf '%s' "$v"; return 0; fi
    done
    # 6) 实在拿不到，退回第一个本机地址（至少能本机/内网访问）
    v=$(hostname -I 2>/dev/null | awk '{print $1}' || true)
    printf '%s' "$v"
}

# ---------------- 原生安装 ----------------
if [[ $MODE == native ]]; then
    tag_path=latest/download
    [[ -n $TARGET_VERSION ]] && tag_path="download/$TARGET_VERSION"

    tmp=$(mktemp -d /tmp/exitlink-deploy.XXXXXXXX)
    CLEANUP_DIRS+=("$tmp")

    say '下载官方安装脚本 install.sh'
    installer="$tmp/install.sh"
    if ! curl --proto '=https' --proto-redir '=https' -fsSL --retry 3 \
        "https://github.com/$REPO/releases/$tag_path/install.sh" -o "$installer"; then
        warn '发布页里没有 install.sh 资产，改从仓库源码取。'
        curl --proto '=https' --proto-redir '=https' -fsSL --retry 3 \
            "https://raw.githubusercontent.com/$REPO/feature/http-https-inbound/install.sh" -o "$installer" \
            || die 'install.sh 下载失败，检查网络或代理。'
    fi
    ok "已下载 install.sh（$(wc -c < "$installer") 字节）"

    say '执行安装（会自动装缺的依赖、建服务、发证书；升级时自动保留数据）'
    if [[ -n $LOCAL_PKG ]]; then
        # 原生路线也支持本地包：install.sh 的 --local 要一个目录，里面放包和 .sha256
        [[ -f $LOCAL_PKG ]] || die "本地包不存在：$LOCAL_PKG"
        local_dir=$(mktemp -d /tmp/exitlink-local.XXXXXXXX)
        CLEANUP_DIRS+=("$local_dir")
        staged="$local_dir/exitlink-linux-$ARCH.tar.gz"
        run cp -f "$LOCAL_PKG" "$staged"
        if [[ -f $LOCAL_PKG.sha256 ]]; then
            run cp -f "$LOCAL_PKG.sha256" "$staged.sha256"
        else
            warn '本地包没带 .sha256，按文件实际摘要生成一份（请确认来源可信）'
            if [[ $DRY_RUN -eq 0 ]]; then sha256sum "$staged" > "$staged.sha256"; fi
        fi
        install_args=("${INSTALL_FLAGS[@]}" --local "$local_dir")
    else
        install_args=("${INSTALL_FLAGS[@]}" "$REPO")
        [[ -n $TARGET_VERSION ]] && install_args+=("$TARGET_VERSION")
    fi
    if [[ $DRY_RUN -eq 1 ]]; then
        printf '    $ bash %s %s\n' "$installer" "${install_args[*]}"
    else
        # install.sh 自己会处理锁、备份、健康检查与回滚
        bash "$installer" "${install_args[@]}"
    fi

    say '完成'
    pub_ip=$(detect_public_ip)
    if [[ -z $pub_ip ]]; then
        printf '    面板地址 : https://<服务器IP>:5080（没探测到公网 IP，把 <服务器IP> 换成你的服务器地址）\n'
        printf '               探测失败时也可以重跑：bash exitlink-deploy.sh --public=你的公网IP\n'
    else
        printf '    面板地址 : https://%s:5080（直接复制到浏览器打开）\n' "$pub_ip"
        if [[ $pub_ip =~ ^(10\.|192\.168\.|172\.1[6-9]\.|172\.2[0-9]\.|172\.3[01]\.) ]]; then
            printf '               注意：%s 是内网地址，客户要访问得用云控制台里的弹性公网 IP\n' "$pub_ip"
        fi
    fi
    printf '    数据目录 : /opt/exitlink/data（备份就备它）\n'
    printf '    常用命令 : exitlink status / exitlink logs / exitlink update\n'
    printf '    再升级   : 重跑本脚本即可，例如 bash exitlink-deploy.sh%s\n' "${TARGET_VERSION:+ --version $TARGET_VERSION}"
    exit 0
fi

# ---------------- Docker 方案 ----------------
if [[ ${#INSTALL_FLAGS[@]} -gt 0 ]]; then
    warn "Docker 方案的面板固定是 http://IP:$PORT，--self-signed / --loopback 这类原生安装参数在这里用不上，已忽略。"
fi
docker_ready() { command -v docker >/dev/null 2>&1 && docker info >/dev/null 2>&1; }

write_docker_unit() {
    cat > /etc/systemd/system/docker.service <<'EOF'
[Unit]
Description=Docker (static)
After=network-online.target

[Service]
Type=notify
# iptables / ip6tables / bridge 必须关：不让 Docker 插自己的 NAT 链和 docker0，
# 否则会冲掉宿主机上已有的端口转发业务。
ExecStart=/usr/bin/dockerd --iptables=false --ip6tables=false --bridge=none --data-root=/var/lib/docker
ExecReload=/bin/kill -s HUP $MAINPID
LimitNOFILE=infinity
TimeoutStartSec=0

[Install]
WantedBy=multi-user.target
EOF
}

ensure_docker() {
    if docker_ready; then
        ok 'Docker 已就绪'
        if [[ -f /etc/systemd/system/docker.service ]] && ! grep -q -- '--bridge=none' /etc/systemd/system/docker.service; then
            warn '现有 Docker 服务没关 iptables/bridge。如果这台机器上有端口转发业务，升级/重启 Docker 前先确认不会冲突。'
        fi
        return 0
    fi

    if command -v docker >/dev/null 2>&1 && command -v dockerd >/dev/null 2>&1; then
        say 'Docker 命令在，但守护进程没起来，先启动它'
        if [[ $DRY_RUN -eq 0 ]]; then
            systemctl daemon-reload || true
            systemctl enable docker >/dev/null 2>&1 || true
            systemctl restart docker || true
            sleep 3
        fi
        docker_ready && { ok 'Docker 已启动'; return 0; }
    fi

    say "安装 Docker 静态版 $DOCKER_STATIC_VERSION（不碰 yum 源，CentOS 7 也能装）"
    url="https://download.docker.com/linux/static/stable/$DOCKER_ARCH/docker-$DOCKER_STATIC_VERSION.tgz"
    tarball=/tmp/docker-$DOCKER_STATIC_VERSION.tgz
    run curl -fL --retry 3 -o "$tarball" "$url" || die "下载 Docker 静态包失败（$url）。网络受限时可先手动下好放到 $tarball 再重跑。"
    run tar xzf "$tarball" -C /tmp
    run cp -f /tmp/docker/* /usr/bin/
    run chmod +x /usr/bin/docker /usr/bin/dockerd || true

    if ! systemctl cat docker.service >/dev/null 2>&1; then
        say '写 docker.service（关掉 iptables / ip6tables / bridge）'
        if [[ $DRY_RUN -eq 1 ]]; then
            printf '    $ cat > /etc/systemd/system/docker.service <<EOF ... EOF\n'
        else
            write_docker_unit
        fi
    fi

    run systemctl daemon-reload
    run systemctl enable docker
    if [[ $DRY_RUN -eq 0 ]]; then
        systemctl restart docker || true
        sleep 3
        docker_ready || die 'Docker 起来了但 docker info 不通，看 systemctl status docker / journalctl -u docker -n 50。'
        ok 'Docker 已安装并启动'
    fi
}

image_entrypoint() {
    docker inspect -f '{{join .Config.Entrypoint " "}}' "$IMAGE" 2>/dev/null || true
}

ensure_image() {
    if [[ $REBUILD_IMAGE -eq 0 ]] && docker image inspect "$IMAGE" >/dev/null 2>&1; then
        local _entry
        _entry=$(image_entrypoint)
        if [[ $_entry == *exitlink-server* ]]; then
            # 老镜像里可能没有 iproute2（tc 命令），那样限速下发到网卡用不了，顺手补一次重建。
            if [[ $DRY_RUN -eq 0 ]] && ! docker run --rm --entrypoint sh "$IMAGE" -c 'command -v tc >/dev/null' >/dev/null 2>&1; then
                warn "运行环境镜像里没有 tc（iproute2），限速下发用不了，自动重建一次镜像。"
                REBUILD_IMAGE=1
            else
                ok "运行环境镜像 $IMAGE 已存在（要重建加 --rebuild-image）"
                return 0
            fi
        else
            # 机器上有一份同名镜像，但不是本脚本构建的（例如别人用 docker run/commit 做过），
            # 它的启动命令可能是 bash —— 没终端时立刻退出，表现为 Restarting (0)、日志空白。
            warn "镜像 $IMAGE 已存在但启动命令不对（entrypoint=\"${_entry:-空}\"，应为 ./exitlink-server），自动重建。"
            REBUILD_IMAGE=1
        fi
    fi

    say "构建运行环境镜像 $IMAGE（Debian 12 + 程序需要的运行库）"
    run mkdir -p "$IMAGE_DIR"
    if [[ $DRY_RUN -eq 1 ]]; then
        printf '    $ 写 %s/Dockerfile\n' "$IMAGE_DIR"
    else
        cat > "$IMAGE_DIR/Dockerfile" <<'EOF'
FROM debian:12
RUN sed -i 's|deb.debian.org|mirrors.aliyun.com|g' /etc/apt/sources.list.d/debian.sources 2>/dev/null || \
    sed -i 's|deb.debian.org|mirrors.aliyun.com|g' /etc/apt/sources.list
RUN apt-get update && apt-get install -y --no-install-recommends \
    libicu72 libssl3 ca-certificates tzdata iproute2 && rm -rf /var/lib/apt/lists/*
WORKDIR /opt/exitlink/current
ENTRYPOINT ["./exitlink-server"]
EOF
    fi

    if [[ $DRY_RUN -eq 0 ]]; then
        if docker build --network host -t "$IMAGE" "$IMAGE_DIR" >/tmp/exitlink-image-build.log 2>&1; then
            ok "镜像构建完成（日志 /tmp/exitlink-image-build.log）"
        else
            warn '用阿里云镜像源构建失败，换回 Debian 官方源重试一次。'
            sed -i 's|mirrors.aliyun.com|deb.debian.org|g' "$IMAGE_DIR/Dockerfile"
            docker build --network host -t "$IMAGE" "$IMAGE_DIR" >/tmp/exitlink-image-build.log 2>&1 \
                || { tail -20 /tmp/exitlink-image-build.log >&2; die '镜像构建失败，看 /tmp/exitlink-image-build.log。'; }
            ok '镜像构建完成（官方源）'
        fi
    fi
}

download_package() {
    pkg="exitlink-linux-$ARCH.tar.gz"
    work=$(mktemp -d /tmp/exitlink-pkg.XXXXXXXX)
    mkdir -p "$work"
    CLEANUP_DIRS+=("$work")

    if [[ -n $LOCAL_PKG ]]; then
        [[ -f $LOCAL_PKG ]] || die "本地包不存在：$LOCAL_PKG"
        say "使用本地包 $LOCAL_PKG"
        run cp -f "$LOCAL_PKG" "$work/$pkg"
        if [[ -f $LOCAL_PKG.sha256 ]]; then
            run cp -f "$LOCAL_PKG.sha256" "$work/$pkg.sha256"
        fi
    else
        tag_path=latest/download
        [[ -n $TARGET_VERSION ]] && tag_path="download/$TARGET_VERSION"
        say "从 GitHub 下载程序包（$REPO ${TARGET_VERSION:-最新版} / $ARCH）"
        for f in "$pkg" "$pkg.sha256"; do
            run curl -fL --retry 3 --retry-delay 2 \
                "https://github.com/$REPO/releases/$tag_path/$f" -o "$work/$f" \
                || die "下载 $f 失败。GitHub 慢时可以先用 --package 指定本地包。"
        done
    fi

    say '校验 sha256'
    if [[ $DRY_RUN -eq 1 ]]; then
        printf '    $ sha256sum %s 与 %s 里的摘要比对\n' "$work/$pkg" "$work/$pkg.sha256"
    elif [[ -f $work/$pkg.sha256 ]]; then
        expected=$(awk 'NR==1{print $1}' "$work/$pkg.sha256")
        actual=$(sha256sum "$work/$pkg" | awk '{print $1}')
        if [[ $expected != "$actual" ]]; then
            die "校验失败：期望 $expected，实际 $actual。包不完整，删掉重下。"
        fi
        ok "校验通过（$actual）"
    elif [[ -n $LOCAL_PKG ]]; then
        warn '本地包没带 .sha256，跳过校验（请确认来源可信）'
    else
        die '下载里没有 .sha256，无法校验完整性。'
    fi

    PKG_FILE="$work/$pkg"
}

# 数据目录搬家：老部署把库放在程序目录里（相对路径 data/exitlink.db），
# 升级会清空程序目录，所以先搬到 $DATA_DIR。
migrate_data_dir() {
    [[ -d $APP_DIR/data ]] || return 0
    mkdir -p "$DATA_DIR"
    say "发现程序目录里还有数据（$APP_DIR/data），搬到 $DATA_DIR（升级时不会丢）"
    local item base
    for item in "$APP_DIR"/data/*; do
        [[ -e $item ]] || continue
        base=$(basename "$item")
        if [[ -e $DATA_DIR/$base ]]; then
            warn "$DATA_DIR/$base 已存在，跳过（保留原有那份）"
            continue
        fi
        run cp -a "$item" "$DATA_DIR/$base"
    done
    if [[ -f $DATA_DIR/exitlink.db ]]; then
        ok "数据库已搬到 $DATA_DIR/exitlink.db"
    fi
    run rm -rf "$APP_DIR/data"
}

fix_config() {
    local f=$APP_DIR/appsettings.json

    # 容器里必须监听 0.0.0.0，否则外面永远连不上
    printf '    Urls 改成 http://0.0.0.0:%s；Sqlite 指向 %s/exitlink.db（原本是绝对路径就不动）\n' "$PORT" "$DATA_DIR"
    [[ $DRY_RUN -eq 1 ]] && return 0

    [[ -f $f ]] || die "程序目录里没有 appsettings.json：$f"

    sed -i "s|\"Urls\"[[:space:]]*:[[:space:]]*\"[^\"]*\"|\"Urls\": \"http://0.0.0.0:$PORT\"|" "$f"

    # 连接串是相对路径时，改成绝对路径指向数据目录，避免升级清空程序目录连库一起没了
    if grep -q '"Sqlite"' "$f"; then
        local current
        current=$(grep '"Sqlite"' "$f" | head -1 || true)
        if [[ $current != *'Data Source=/'* ]]; then
            sed -i "s|\"Sqlite\"[[:space:]]*:[[:space:]]*\"[^\"]*\"|\"Sqlite\": \"Data Source=$DATA_DIR/exitlink.db;Foreign Keys=True;Default Timeout=30\"|" "$f"
            ok "Sqlite 已指向 $DATA_DIR/exitlink.db"
        fi
    fi

    chmod 755 "$APP_DIR/ExitLink.Web" "$APP_DIR/exitlink-server" 2>/dev/null || true
    chmod 755 "$APP_DIR/tools/xray/xray" 2>/dev/null || true
}

open_firewall() {
    [[ $NO_FIREWALL -eq 1 ]] && { warn '按你的要求没动防火墙'; return 0; }
    command -v firewall-cmd >/dev/null 2>&1 || return 0
    systemctl is-active --quiet firewalld 2>/dev/null || return 0
    say "firewalld 在跑，放行面板端口 $PORT/tcp"
    run firewall-cmd --permanent --add-port="$PORT"/tcp >/dev/null || true
    run firewall-cmd --reload >/dev/null || true
}

health_check() {
    local url body i state
    url="http://127.0.0.1:$PORT/"
    say "等面板起来（$url，最多 90 秒）"
    for i in $(seq 1 45); do
        body=$(curl -s -o /dev/null -w '%{http_code}' --max-time 3 "$url" 2>/dev/null || true)
        if [[ $body == 200 || $body == 302 ]]; then
            ok "面板返回 $body，起来了"
            return 0
        fi
        if [[ $i -eq 3 ]]; then
            state=$(docker inspect -f '{{.State.Status}}' "$CONTAINER" 2>/dev/null || echo 'missing')
            if [[ $state == restarting ]]; then
                local _code _entry _logs
                _code=$(docker inspect -f '{{.State.ExitCode}}' "$CONTAINER" 2>/dev/null || echo '?')
                _entry=$(docker inspect -f '{{join .Config.Entrypoint " "}}' "$CONTAINER" 2>/dev/null || echo '?')
                _logs=$(docker logs --tail 40 "$CONTAINER" 2>&1 || true)
                warn "容器在反复重启（退出码 $_code，启动命令 \"${_entry:-空}\"），日志："
                if [[ -n $_logs ]]; then
                    printf '%s\n' "$_logs" | sed 's/^/      /'
                else
                    warn '日志空白 + 退出码 0：容器启动的是 bash 这类没终端的命令，程序根本没跑起来。'
                    warn '这是镜像不对（不是本脚本构建的），自动重建即可：bash exitlink-deploy.sh --rebuild-image'
                fi
                return 1
            fi
        fi
        sleep 2
    done
    warn '90 秒内没起来，下面是最近日志：'
    docker logs --tail 60 "$CONTAINER" 2>&1 | sed 's/^/      /' || true
    return 1
}

say '检查 Docker'
ensure_docker
say '准备运行环境镜像'
ensure_image
download_package
say '放程序文件'
run mkdir -p "$APP_DIR" "$DATA_DIR"

# 先停旧容器，避免程序还在写库时被搬走
if command -v docker >/dev/null 2>&1 && docker ps -a --format '{{.Names}}' | grep -qx "$CONTAINER"; then
    say "停掉旧容器 $CONTAINER"
    run docker rm -f "$CONTAINER"
fi

# 备份现有 appsettings.json（升级时保留你的端口、证书、告警等设置）
KEEP_CFG=/tmp/exitlink-appsettings.keep
if [[ -f $APP_DIR/appsettings.json ]]; then
    say '保留现有 appsettings.json'
    run cp -f "$APP_DIR/appsettings.json" "$KEEP_CFG"
    HAD_CFG=1
else
    HAD_CFG=0
fi

migrate_data_dir

say "覆盖程序目录（清空 $APP_DIR 的内容，不删目录本身）"
if [[ $DRY_RUN -eq 1 ]]; then
    printf '    $ find %s -mindepth 1 -maxdepth 1 -exec rm -rf {} +\n' "$APP_DIR"
    printf '    $ tar xzf %s -C %s\n' "$PKG_FILE" "$APP_DIR"
else
    find "$APP_DIR" -mindepth 1 -maxdepth 1 -exec rm -rf {} +
    tar xzf "$PKG_FILE" -C "$APP_DIR" --no-same-owner
    ok "程序包已解开（$(cat "$APP_DIR/VERSION" 2>/dev/null || echo '版本未知')）"

    if [[ $HAD_CFG -eq 1 ]]; then
        cp -f "$KEEP_CFG" "$APP_DIR/appsettings.json"
        ok 'appsettings.json 已换回你自己的那份'
    fi
fi

say '按 Docker 方式修正配置（监听 0.0.0.0、数据落到数据目录）'
fix_config

say '启动容器'
if [[ $DRY_RUN -eq 0 && ! -x $APP_DIR/exitlink-server ]]; then
    die "程序目录里没有可执行的 exitlink-server（包不完整？ls $APP_DIR 看一眼）"
fi
if [[ $DRY_RUN -eq 1 ]]; then
    printf '    $ docker run -d --name %s --network host --restart unless-stopped \\\n        --cap-add=NET_ADMIN --security-opt label=disable -e TZ=Asia/Shanghai \\\n        -v %s:/opt/exitlink/current -v %s:/opt/exitlink/data \\\n        -w /opt/exitlink/current %s\n' \
        "$CONTAINER" "$APP_DIR" "$DATA_DIR" "$IMAGE"
else
    docker run -d --name "$CONTAINER" \
        --network host \
        --cap-add=NET_ADMIN \
        --restart unless-stopped \
        --security-opt label=disable \
        -e TZ=Asia/Shanghai \
        -v "$APP_DIR":/opt/exitlink/current \
        -v "$DATA_DIR":/opt/exitlink/data \
        -w /opt/exitlink/current \
        "$IMAGE" >/dev/null
    ok "容器 $CONTAINER 已启动"
fi

open_firewall

if [[ $DRY_RUN -eq 1 ]]; then
    say 'Dry-run 结束：上面就是会执行的步骤，什么都没改。'
    exit 0
fi

if health_check; then
    ip=$(detect_public_ip)
    say '完成'
    if [[ -n $ip ]]; then
        printf '    面板地址 : http://%s:%s（直接复制到浏览器打开）\n' "$ip" "$PORT"
    else
        printf '    面板地址 : http://<服务器IP>:%s（没探测到公网 IP，换成你的服务器地址）\n' "$PORT"
    fi
    printf '    程序目录 : %s（升级会被覆盖）\n' "$APP_DIR"
    printf '    数据目录 : %s（数据库/证书/节点都在这里，备份就备它）\n' "$DATA_DIR"
    printf '    看日志   : docker logs -f --tail 100 %s\n' "$CONTAINER"
    printf '    再升级   : 重跑本脚本（数据与 appsettings.json 自动保留）\n'
    printf '    安全组   : 记得在云控制台放行 %s、8080、8443（需要再加 443 / 10086 / 5001）\n' "$PORT"
    exit 0
else
    die "容器起了但面板没响应。先看 docker logs $CONTAINER，再核对 appsettings.json 里的 Urls 是不是 http://0.0.0.0:$PORT。"
fi
