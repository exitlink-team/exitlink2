#!/usr/bin/env bash
# Exercise the real CLI with a temporary config and a file-backed sysctl. No root or network changes.
set -euo pipefail
cd "$(dirname "$0")/.."
scratch=$(mktemp -d)
trap 'rm -rf -- "$scratch"' EXIT
sed -e "s|^readonly BASE=.*|readonly BASE=\$scratch|" \
    -e "s|^readonly BBR_CONF=.*|readonly BBR_CONF=\$scratch/bbr.conf|" \
    -e '/^main "\$@"$/d' deploy/exitlink-cli > "$scratch/cli"
# shellcheck disable=SC1091
source "$scratch/cli"
# BASE comes from the CLI; the installer's lowercase base is a separate path below.
# shellcheck disable=SC2153
[[ $BASE == "$scratch" && $BBR_CONF == "$scratch/bbr.conf" ]] || exit 1
require_root() { :; }

sysctl() {
    case "$1 $2" in
        "-n $TCP_CC")
            [[ ! -e $scratch/unreadable ]] || return 1
            cat "$scratch/current" ;;
        '-n net.ipv4.tcp_available_congestion_control') echo 'reno cubic' ;;
        '-n net.core.default_qdisc') echo fq ;;
        '-n net.netfilter.nf_conntrack_count') echo 125 ;;
        '-n net.netfilter.nf_conntrack_max') echo 500 ;;
        "-w $TCP_CC="*)
            echo "$2" >> "$scratch/writes"
            case ${mode:-} in
                denied) return 1 ;;
                ignored) return 0 ;;
                unreadable) touch "$scratch/unreadable" ;;
            esac
            echo "${2#*=}" > "$scratch/current" ;;
        *) return 1 ;;
    esac
}
tc() {
    [[ $* == 'qdisc show' ]] || return 1
    echo 'qdisc fq 0: dev eth0 root refcnt 2'
}
network() (
    set +e  # Match the CLI's own error handling, including non-interactive confirmation.
    main network "$@" </dev/null
)
reject() {
    if network "$@" > "$scratch/out" 2>&1; then
        echo "Unexpected success: network $*" >&2
        exit 1
    fi
}

echo cubic > "$scratch/current"
status=$(network)
[[ $status == *'cubic'* && $status == *'125 / 500'* && $status == *'25%'* && $status == *'dev eth0'* ]]
reject bbr
reject bbr extra -y
reject bogus -y
[[ ! -e $scratch/writes && ! -e $BBR_CONF ]]

network bbr -y
network bbr --yes
[[ $(<"$scratch/current") == bbr && $(<"$scratch/writes") == "$TCP_CC=bbr" ]]
grep -Fxq "$TCP_CC = bbr" "$BBR_CONF"
[[ $(network status) == *'原值 cubic'* ]]
mode=denied reject restore -y
[[ -f $BBR_CONF && $(<"$scratch/current") == bbr ]]
network restore -y
network restore -y
[[ ! -e $BBR_CONF && $(<"$scratch/current") == cubic ]]

# Unavailable algorithm, ignored write, failed read-back: never persist a failed change.
for failure in denied ignored unreadable; do
    mode=$failure reject bbr -y
    [[ ! -e $BBR_CONF && $(<"$scratch/current") == cubic ]]
    rm -f "$scratch/unreadable"
done
if compgen -G "$BBR_CONF.*" >/dev/null; then exit 1; fi

# Leave pre-existing BBR, a later sysctl change, and other people's files alone.
echo bbr > "$scratch/current"
network bbr -y
network restore -y
[[ ! -e $BBR_CONF && $(<"$scratch/current") == bbr ]]
echo cubic > "$scratch/current"
network bbr -y
echo reno > "$scratch/current"
reject bbr -y
network restore -y
[[ ! -e $BBR_CONF && $(<"$scratch/current") == reno ]]
ln -s "$scratch/current" "$BBR_CONF"
reject bbr -y
reject restore -y
[[ -L $BBR_CONF && $(<"$scratch/current") == reno ]]
unlink "$BBR_CONF"
network bbr -y
echo '# user edit' >> "$BBR_CONF"
reject restore -y
grep -Fxq '# user edit' "$BBR_CONF"
echo 'Network CLI tests passed.'

# Simulate the previous package's stop hook. It must run before the new unit replaces it.
base="$scratch/upgrade"
mkdir -p "$base/old" "$base/new" "$base/system"
ln -s "$base/old" "$base/current"
touch "$base/old/exitlink.nft"
echo 'old unit' > "$base/system/exitlink.service"
cp deploy/exitlink.service "$base/new/"
sed -n '/^activate() {$/,/^}$/p' install.sh | sed "s|/etc/systemd/system/|$base/system/|g" > "$scratch/activate"
# shellcheck disable=SC1091
source "$scratch/activate"
systemctl() {
    echo "$*" >> "$base/actions"
    if [[ $1 == stop ]]; then
        [[ $(readlink "$base/current") == "$base/old" && $(<"$base/system/exitlink.service") == 'old unit' ]]
    else
        cmp deploy/exitlink.service "$base/system/exitlink.service"
    fi
}
activate "$base/new"
[[ $(head -1 "$base/actions") == 'stop exitlink.service' ]]
[[ $(readlink "$base/current") == "$base/new" ]]
unit=$base/system/exitlink.service
grep -Fxq 'ExecStartPre=+/opt/exitlink/current/exitlink-qos start' "$unit"
grep -Fxq 'ExecStopPost=+/opt/exitlink/current/exitlink-qos stop' "$unit"
grep -Fxq 'AmbientCapabilities=CAP_NET_BIND_SERVICE CAP_NET_RAW' "$unit"
if grep -q 'CAP_NET_ADMIN' "$unit"; then exit 1; fi
: > "$base/actions"
activate "$base/new"
[[ $(head -1 "$base/actions") == daemon-reload ]]
echo 'Installer network upgrade checks passed.'

# Packages without the new hook remain installable. Restricted hosts must not request an unavailable capability.
sed -n '/^prepare_qos() {$/,/^}$/p' install.sh | sed "s|/proc/self/status|$scratch/caps|g" > "$scratch/qos-installer"
# shellcheck disable=SC1091
source "$scratch/qos-installer"
release=$base/old
echo 'old unit' > "$release/exitlink.service"
prepare_qos
[[ $(<"$release/exitlink.service") == 'old unit' ]]
release=$base/new
cp deploy/exitlink-qos deploy/exitlink.nft "$release/"
chmod +x "$release/exitlink-qos"
echo 'CapBnd: 0000000000002400' > "$scratch/caps"
ip() { return 1; }
nft() { return 1; }
prepare_qos
cmp "$release/exitlink.service" deploy/exitlink.service
echo 'CapBnd: 0000000000000400' > "$scratch/caps"
prepare_qos
if grep -Eq 'CAP_NET_RAW|exitlink-qos' "$release/exitlink.service"; then exit 1; fi
grep -Fxq 'AmbientCapabilities=CAP_NET_BIND_SERVICE' "$release/exitlink.service"
echo 'External IP bandwidth installer checks passed.'
