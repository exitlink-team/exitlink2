#!/usr/bin/env bash
# Run as root. Optionally put --public[=IPv4] or --loopback before the source.
# Installs and upgrades default to public IPv4 HTTPS. Use --loopback to keep a host private.
#   bash install.sh owner/repo [vX.Y.Z]    install or upgrade from a GitHub release
#   bash install.sh --local DIRECTORY      install or upgrade from a local package
#   bash install.sh --uninstall [--purge]  remove the service and program; --purge also deletes data and the user
set -euo pipefail
fail() { echo "ExitLink: $*" >&2; exit 1; }
[[ $(uname -s) == Linux ]] || fail 'Linux with systemd is required.'
base=/opt/exitlink
cli=/usr/local/bin/exitlink
lock_install() {
    # The socket worker already holds this same open file description across the installer handoff.
    if [[ ! /proc/self/fd/9 -ef /run/exitlink-install.lock ]]; then exec 9>/run/exitlink-install.lock; fi
    flock -n 9 || fail 'Another ExitLink installation is running.'
}
remove_update_socket() {
    if [[ -f /etc/systemd/system/exitlink-update.socket ]]; then
        systemctl disable --now exitlink-update.socket
        rm -f /etc/systemd/system/exitlink-update.socket /etc/systemd/system/exitlink-update@.service
        systemctl daemon-reload
    fi
    rm -f /run/exitlink-update.status
}
uninstall() {
    [[ $EUID -eq 0 ]] || fail 'Run as root to uninstall.'
    command -v systemctl >/dev/null || fail 'Missing systemctl'
    if command -v flock >/dev/null; then lock_install; fi
    remove_update_socket
    systemctl disable --now exitlink.service 2>/dev/null || true
    rm -f /etc/systemd/system/exitlink.service
    systemctl daemon-reload
    systemctl reset-failed exitlink.service 2>/dev/null || true
    if [[ -L $cli && $(readlink "$cli") == "$base"/* ]]; then rm -f -- "$cli"; fi
    rm -rf -- "$base/current" "$base"/.current.* "$base/releases" "$base/install-source"
    if [[ $1 != purge ]]; then
        echo "ExitLink was removed. Data and the exitlink user were kept; rerun with --uninstall --purge to delete $base/data."
        return
    fi
    rm -rf -- "$base/data"
    rmdir -- "$base" 2>/dev/null || true
    if id -u exitlink >/dev/null 2>&1 && ! userdel exitlink; then
        echo 'ExitLink: Could not remove the exitlink user. Remove it manually.' >&2
    fi
    if getent group exitlink >/dev/null && ! groupdel exitlink; then
        echo 'ExitLink: Could not remove the exitlink group. Remove it manually.' >&2
    fi
    echo 'ExitLink and its data were removed.'
}
if [[ ${1:-} == --uninstall ]]; then
    [[ $# -eq 1 || ($# -eq 2 && $2 == --purge) ]] || fail 'Usage: bash install.sh --uninstall [--purge]'
    uninstall "${2:+purge}"
    exit 0
fi
# Only a literal address can become a certificate SAN or be printed in an administrator URL.
valid_ip() {
    local part
    [[ $1 =~ ^([0-9]{1,3})\.([0-9]{1,3})\.([0-9]{1,3})\.([0-9]{1,3})$ ]] || return 1
    local octets=("${BASH_REMATCH[@]:1}")
    for part in "${octets[@]}"; do
        [[ $part == 0 || $part != 0* ]] && ((part <= 255)) || return 1
    done
    ((octets[0] > 0 && octets[0] != 127 && octets[0] < 224))
}
public_ip() {
    valid_ip "$1" || return 1
    case $1 in
        10.*|192.168.*|172.1[6-9].*|172.2[0-9].*|172.3[01].*|169.254.*|100.6[4-9].*|100.[7-9]?.*|100.1[01]?.*|100.12[0-7].*) return 1 ;;
    esac
}
# The server-side SSH address is only a hint for choosing the panel IP.
read -r _ _ ssh_host _ <<< "${SSH_CONNECTION:-}"
detect_ip() {
    local addr addresses=()
    read -ra addresses < <(hostname -I 2>/dev/null) || true
    # Prefer the interface the administrator connected to on multihomed hosts.
    if public_ip "$ssh_host" && [[ " ${addresses[*]} " == *" $ssh_host "* ]]; then
        echo "$ssh_host"
        return
    fi
    for addr in "${addresses[@]}"; do
        public_ip "$addr" || continue
        echo "$addr"
        return
    done
    # NAT: the egress IP is a hint, never a bind target. Offline installation must still work.
    if addr=$(curl --noproxy '*' -4fsS --max-time 4 --max-filesize 64 https://api.ipify.org 2>/dev/null) && public_ip "$addr"; then
        echo "$addr"
    else
        echo auto
    fi
}
# Called by the unprivileged service on subsequent starts. Prefer the previous interface if still present.
if [[ ${1:-} == --detect-ip ]]; then
    ssh_host=${2:-}
    detect_ip
    exit 0
fi
acme=yes
if [[ ${1:-} == --self-signed ]]; then acme=no; shift; fi
panel=auto
case ${1:-} in
    --loopback) panel=loopback; shift ;;
    --public) panel=auto; shift ;;
    --public=*) panel=${1#*=}; valid_ip "$panel" || fail 'Expected --public=IPv4'; shift ;;
esac
case $(uname -m) in
    x86_64) arch=x64 ;;
    aarch64|arm64) arch=arm64 ;;
    *) fail 'Supported architectures: x86_64, aarch64.' ;;
esac
[[ $# -ge 1 && $# -le 2 ]] || fail 'Usage: bash install.sh [--self-signed] [--public[=IPv4] | --loopback] (owner/repo [vX.Y.Z] | --local DIRECTORY) | --uninstall [--purge]'
if [[ $1 == --local ]]; then
    [[ $# -eq 2 && -d $2 ]] || fail 'Missing local package directory.'
else
    [[ $1 =~ ^[A-Za-z0-9_-]+/[A-Za-z0-9_.-]+$ ]] || fail 'Use owner/repo as the first argument.'
    [[ $# -eq 1 || $2 =~ ^v[0-9][0-9A-Za-z.-]*$ ]] || fail 'Invalid version tag.'
fi
[[ $EUID -eq 0 ]] || fail 'Run as root, for example with sudo.'
if [[ ! -d /run/systemd/system ]] || ! command -v systemctl >/dev/null; then fail 'systemd is not running.'; fi

# Packages bundle the .NET runtime and Xray, so .NET itself is never installed. The runtime still needs libstdc++,
# libgcc_s and OpenSSL (loaded at run time), outbound TLS needs CA certificates, and this script needs the tools below.
missing_dependencies() {
    local cmd ldconfig libs
    for cmd in curl tar gzip sha256sum install useradd runuser flock; do
        command -v "$cmd" >/dev/null || echo "$cmd"
    done
    ldconfig=$(command -v ldconfig || echo /sbin/ldconfig)
    if [[ -x $ldconfig ]] && libs=$("$ldconfig" -p 2>/dev/null); then
        [[ $libs == *'libstdc++.so.6 '* ]] || echo libstdc++
        [[ $libs == *'libgcc_s.so.1 '* ]] || echo libgcc
        [[ $libs =~ libssl\.so\.(3|1\.1)[[:space:]] ]] || echo openssl
    fi
    [[ -s /etc/ssl/certs/ca-certificates.crt || -s /etc/pki/tls/certs/ca-bundle.crt || -s /etc/ssl/ca-bundle.pem ]] ||
        echo ca-certificates
}
package_for() {
    case $1:$2 in
        *:sha256sum | *:install) echo coreutils ;;
        *:runuser | *:flock) echo util-linux ;;
        apt-get:useradd) echo passwd ;;
        dnf:iproute2 | yum:iproute2) echo iproute ;;
        dnf:tc | yum:tc) echo iproute-tc ;;
        *:tc) echo iproute2 ;;
        zypper:useradd) echo shadow ;;
        *:useradd) echo shadow-utils ;;
        apt-get:libstdc++ | zypper:libstdc++) echo libstdc++6 ;;
        apt-get:libgcc) echo libgcc-s1 ;;
        zypper:libgcc) echo libgcc_s1 ;;
        dnf:openssl | yum:openssl) echo openssl-libs ;;
        # curl, tar, gzip, ca-certificates, libgcc and libstdc++ on dnf/yum; apt and zypper pull libssl with openssl.
        *) echo "$2" ;;
    esac
}
install_packages() {
    local missing=("$@") manager='' packages=() item package
    for item in apt-get dnf yum zypper; do
        if command -v "$item" >/dev/null; then manager=$item; break; fi
    done
    [[ -n $manager ]] || fail "Missing ${missing[*]}. Install them with the system package manager, then rerun."
    for item in "${missing[@]}"; do
        package=$(package_for "$manager" "$item")
        [[ " ${packages[*]} " == *" $package "* ]] || packages+=("$package")
    done
    echo "ExitLink: Installing missing dependencies with $manager: ${packages[*]}"
    case $manager in
        apt-get)
            DEBIAN_FRONTEND=noninteractive apt-get -q -o DPkg::Lock::Timeout=120 update &&
                DEBIAN_FRONTEND=noninteractive apt-get -q -y -o DPkg::Lock::Timeout=120 install --no-install-recommends "${packages[@]}"
            ;;
        dnf | yum) "$manager" -y install "${packages[@]}" ;;
        zypper) zypper --non-interactive install --no-recommends "${packages[@]}" ;;
    esac || fail "Could not install ${packages[*]}. Install them manually, then rerun."
}
ensure_dependencies() {
    local missing
    mapfile -t missing < <(missing_dependencies)
    ((${#missing[@]})) || return 0
    install_packages "${missing[@]}"
    mapfile -t missing < <(missing_dependencies)
    ((${#missing[@]} == 0)) || fail "Still missing after installation: ${missing[*]}"
}
ensure_dependencies
lock_install

# Re-detect on upgrades too. An old loopback installation is not an implicit opt-out.
dynamic=no
if [[ $panel == auto ]]; then dynamic=yes; panel=$(detect_ip); fi
if [[ $panel != loopback ]]; then
    echo 'Public HTTPS will listen on all IPv4 interfaces. Restrict TCP 5080 to trusted administrators.'
    echo 'HTTP on 5080 and, if available, TCP 80 redirects to HTTPS on 5080.'
    if [[ $acme == yes ]]; then
        echo "Automatic IP certificates: this installation accepts the Let's Encrypt subscriber agreement (https://letsencrypt.org/repository/)."
        echo 'Public IPs appear in certificate transparency logs. Use --self-signed to opt out.'
        echo 'Allow inbound TCP 80 for validation and renewals, or TCP 443 if 80 is already in use. No firewall ports are opened.'
    fi
fi

name="exitlink-linux-$arch.tar.gz"
work=$(mktemp -d /tmp/exitlink.XXXXXXXX)
trap '[[ "$work" = /tmp/exitlink.* ]] && rm -rf -- "$work"' EXIT
if [[ $1 == --local ]]; then
    cp -- "$2/$name" "$2/$name.sha256" "$work/"
else
    path=latest/download
    if [[ $# -eq 2 ]]; then path="download/$2"; fi
    for file in "$name" "$name.sha256"; do
        curl --proto '=https' --proto-redir '=https' --fail -sSL --retry 3 \
            "https://github.com/$1/releases/$path/$file" -o "$work/$file"
    done
fi
cd "$work"
read -r digest _ < "$name.sha256"
[[ $digest =~ ^[0-9a-f]{64}$ ]] || fail 'Invalid checksum file.'
printf '%s  %s\n' "$digest" "$name" | sha256sum --check -
install -d -m 755 "$base" "$base/releases"
release=$(mktemp -d "$base/releases/build.XXXXXXXX")
tar -xzf "$name" -C "$release" --no-same-owner
chmod 755 "$release"
# Leave the running version and a fresh host untouched when the package is rejected.
reject() {
    rm -rf -- "$release"
    rmdir -- "$base/releases" "$base" 2>/dev/null || true
    fail "$@"
}
[[ -x $release/ExitLink.Web && -x $release/tools/xray/xray && -x $release/exitlink-server && -x $release/exitlink-cli ]] ||
    reject 'Invalid package layout.'
# Older release archives predate the socket and can still be installed by explicit tag.
if [[ $1 != --local && -f $release/exitlink-update.socket && -f $release/exitlink-update@.service ]]; then
    if [[ $# == 2 && $(cat "$release/VERSION") != "$2" ]]; then reject 'Package version does not match release.'; fi
    printf '%s\n' "$1" > "$release/update-repo"
    chmod 644 "$release/update-repo"
fi
if [[ $panel != loopback ]]; then
    printf '%s\n' "$panel" > "$release/panel-address"
    chmod 644 "$release/panel-address"
    if [[ $dynamic == yes ]]; then touch "$release/panel-dynamic"; fi
    if [[ $acme == yes ]]; then touch "$release/panel-acme"; fi
fi
# Load-check the .NET host and runtime libraries before stopping the running version. A failure here usually means
# glibc is too old. Optional libraries (LTTng tracing, Kerberos) are skipped; OpenSSL was checked above.
if command -v ldd >/dev/null; then
    problems=$(cd "$release" && ldd ExitLink.Web libhostfxr.so libhostpolicy.so libcoreclr.so libclrjit.so libSystem.Native.so \
        libSystem.Security.Cryptography.Native.OpenSsl.so libe_sqlite3.so 2>&1 | grep 'not found' || true)
    [[ -z $problems ]] || reject "The bundled .NET runtime cannot run on this system, usually because glibc is too old." \
        "Use a current distribution such as Debian 12 or Ubuntu 22.04."$'\n'"$problems"
fi
if ! id -u exitlink >/dev/null 2>&1; then
    useradd --system --user-group --home-dir "$base/data" --shell /usr/sbin/nologin exitlink
fi
[[ $(id -u exitlink) != 0 && $(id -gn exitlink) == exitlink ]] || reject 'Expected a dedicated non-root exitlink user and group.'
install -d -m 700 -o exitlink -g exitlink "$base/data"
prepare_qos() {
    # Older packages may ship a different ruleset without these hooks.
    grep -Fq '/exitlink-qos start' "$release/exitlink.service" || return 0
    [[ -x $release/exitlink-qos && -s $release/exitlink.nft ]] || reject 'Missing external IP bandwidth helper or rules.'
    # Some containers forbid CAP_NET_RAW. A missing ambient capability would prevent systemd startup.
    local caps
    caps=$(awk '/^CapBnd:/ {print $2}' /proc/self/status)
    if (( (16#${caps:-0} & 0x2000) == 0 )); then
        sed -i -e 's/ CAP_NET_RAW//g' -e '/^ExecStartPre=.*exitlink-qos /d' -e '/^ExecStopPost=.*exitlink-qos /d' "$release/exitlink.service"
        echo 'ExitLink: CAP_NET_RAW is unavailable. External IP bandwidth limits disabled.' >&2
    else
        echo 'ExitLink: external upstreams only: 5 Mbps up and down per IP via TC, with nftables fallback.'
        if ! command -v tc >/dev/null || ! command -v ip >/dev/null; then
            (install_packages iproute2 tc) || echo 'ExitLink: TC needs iproute2; using nftables fallback.' >&2
        fi
        if ! command -v nft >/dev/null; then
            (install_packages nftables) || echo 'ExitLink: bandwidth limits need nftables. Install it and restart ExitLink.' >&2
        fi
    fi
}
prepare_qos
if [[ $panel != loopback ]]; then
    echo 'Before first setup, restrict TCP 5080 to trusted administrators. The first person to finish setup controls the panel.'
fi
previous=$(readlink "$base/current" || true)
activate() {
    # Stop before daemon-reload so systemd uses the previous release's ExecStopPost, not the new one.
    if [[ -f $base/current/exitlink.nft && -f /etc/systemd/system/exitlink.service ]]; then
        systemctl stop exitlink.service || return 1
    fi
    ln -s "$1" "$base/.current.$$" || return 1
    mv -Tf "$base/.current.$$" "$base/current" || return 1
    install -m 644 "$1/exitlink.service" /etc/systemd/system/exitlink.service || return 1
    systemctl daemon-reload || return 1
    systemctl enable exitlink.service || return 1
    systemctl restart exitlink.service
}
healthy() {
    for _ in {1..30}; do
        if systemctl is-active --quiet exitlink.service && [[ -s $base/data/panel.crt ]] &&
            curl --noproxy '*' -fs -m 2 --cacert "$base/data/panel.crt" https://127.0.0.1:5080/login -o /dev/null; then return 0; fi
        sleep 1
    done
    return 1
}
if ! activate "$release" || ! healthy; then
    if [[ $previous = "$base"/releases/* && -d $previous ]]; then
        echo 'New version did not become ready. Restoring previous executable.' >&2
        if activate "$previous"; then rm -rf -- "$release"; fi
    fi
    fail 'Check journalctl -u exitlink.service. Data was not removed.'
fi
cd "$release"
# Keep the running release and the previous one for rollback. Each release bundles .NET and Xray.
for dir in "$base"/releases/build.*; do
    [[ -d $dir && $dir != "$release" && $dir != "$previous" ]] || continue
    rm -rf -- "$dir"
done
# `exitlink update` reinstalls from the same repository; local packages are upgraded with --local again.
if [[ $1 == --local ]]; then
    rm -f -- "$base/install-source"
else
    printf '%s\n' "$1" > "$base/install-source"
fi
if [[ $1 != --local && -f $release/update-repo ]]; then
    install -m 644 "$release/exitlink-update.socket" "$release/exitlink-update@.service" /etc/systemd/system/
    systemctl daemon-reload
    systemctl enable --now exitlink-update.socket || echo 'ExitLink: Web updates unavailable. Check exitlink-update.socket.' >&2
else
    remove_update_socket
fi
# The management command follows the current release. Never replace a command installed by something else.
if [[ (! -e $cli && ! -L $cli) || (-L $cli && $(readlink "$cli") == "$base"/*) ]]; then
    mkdir -p -- "${cli%/*}"
    ln -sfn "$base/current/exitlink-cli" "$cli"
    manage="sudo exitlink"
else
    echo "ExitLink: $cli already exists and was left unchanged." >&2
    manage="sudo $base/current/exitlink-cli"
fi
version=
if [[ -r $release/VERSION ]]; then read -r version < "$release/VERSION" || true; fi
echo "ExitLink ${version:-(unknown version)} is running. Manage it with: $manage"
url=https://127.0.0.1:5080
if [[ $panel != loopback ]]; then
    if [[ $panel == auto ]]; then
        echo 'Could not detect public IPv4. Substitute your server IP below, or rerun with --public=IPv4 for a matching certificate.'
        panel='<SERVER-IP>'
    fi
    url="https://$panel:5080"
    echo 'Public HTTPS: verify the IP (especially behind NAT). Allow TCP 5080 only from trusted administrator IPs; keep 10085 private.'
    show_fallback=yes
    if [[ $acme == yes ]]; then
        # Wait briefly for initial issuance, never make reachability or installation depend on the CA.
        for _ in {1..15}; do
            if [[ -f /run/exitlink/cert-status ]] &&
                runuser -u exitlink -- grep -Eq '^(ready|retry|skipped) ' /run/exitlink/cert-status; then break; fi
            sleep 1
        done
        "$release/exitlink-cli" cert status || true
        echo "Check: $manage cert status"
        if runuser -u exitlink -- grep -Eq '^(ready|retry|requesting) [0-9]' /run/exitlink/cert-status 2>/dev/null; then
            show_fallback=no
        else
            echo "Wait for a trusted certificate before signing in. After checking TCP 80 (or 443 if 80 is busy), retry with: $manage cert retry"
        fi
    fi
    if [[ $show_fallback == yes ]] && command -v openssl >/dev/null; then
        echo 'Local/fallback self-signed fingerprint only (not the public CA certificate):'
        openssl x509 -in "$base/data/panel.crt" -noout -fingerprint -sha256 || echo 'Check the server certificate before signing in.'
    fi
else
    echo 'Local only: use SSH forwarding or an HTTPS reverse proxy. Use --loopback again on future upgrades to keep it private.'
fi
echo "ExitLink: $url"
echo 'On a fresh installation, open the panel now and complete the administrator setup wizard.'
