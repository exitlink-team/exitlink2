#!/usr/bin/env bash
# Exercise the actual socket handler with a fake release and installer. No network or root required.
set -euo pipefail
cd "$(dirname "$0")/.."
scratch=$(mktemp -d)
trap 'rm -rf -- "$scratch"' EXIT
sed -e "s|^readonly BASE=.*|readonly BASE=$scratch|" \
    -e "s|^readonly UPDATE_STATUS=.*|readonly UPDATE_STATUS=$scratch/status|" \
    -e "s|^readonly INSTALL_LOCK=.*|readonly INSTALL_LOCK=$scratch/lock|" \
    -e '/^main "\$@"$/d' deploy/exitlink-cli > "$scratch/cli"
# shellcheck disable=SC1091
source "$scratch/cli"
[[ $BASE == "$scratch" && $UPDATE_STATUS == "$scratch/status" && $INSTALL_LOCK == "$scratch/lock" ]]
mkdir "$CURRENT"
echo owner/repo > "$BASE/install-source"
cp "$BASE/install-source" "$CURRENT/update-repo"
echo v1.9.0 > "$CURRENT/VERSION"
# Check that the lock survives the handoff to the release's install.sh.
sed -n '/^lock_install() {$/,/^}$/p' install.sh | sed "s|/run/exitlink-install.lock|$INSTALL_LOCK|g" > "$scratch/installer"
cat >> "$scratch/installer" <<'EOF'
set -eu
fail() { exit 1; }
lock_install
echo "$*" > "$result"
exit "${installer_exit:-0}"
EOF
export result=$scratch/args
curl() {
    if [[ $* == *'%{redirect_url}'* ]]; then
        echo "https://github.com/${source_repo:-owner/repo}/releases/tag/${latest:-v1.10.0}"
    else
        [[ $* == *'https://github.com/owner/repo/releases/download/v1.10.0/install.sh -o '* ]] || return 1
        cp "$scratch/installer" "${!#}"
    fi
}
request() (
    set +e
    web_update <<< "$1" > "$scratch/reply"
)
reject() {
    if request "$1" 2>/dev/null; then echo "Unexpected upgrade: $1" >&2; exit 1; fi
    [[ ! -f $result ]]
}
newer_release v1.10.0-beta.1 v1.10.0
newer_release v1.9.9 v2.0.0
for tag in v1.8.9 v1.9.0 v1.10.0-beta.2 v01.10.0 v1.010.0 v1.10.00 v1.2 v3.0.1000000000 'v1.10.0;false'; do
    reject "$tag"
done
[[ ! -e $UPDATE_STATUS ]]
(exec 8>"$INSTALL_LOCK"; flock -n 8; reject v1.10.0)
[[ ! -e $UPDATE_STATUS ]]
echo other/repo > "$CURRENT/update-repo"
reject v1.10.0
cp "$BASE/install-source" "$CURRENT/update-repo"
latest=v1.11.0 reject v1.10.0
[[ $(<"$UPDATE_STATUS") == 'failed v1.10.0' ]]
source_repo=other/repo reject v1.10.0
request v1.10.0
[[ $(<"$scratch/reply") == accepted && $(<"$result") == '--loopback owner/repo v1.10.0' ]]
[[ $(<"$UPDATE_STATUS") == 'success v1.10.0' ]]
echo 203.0.113.7 > "$CURRENT/panel-address"
request v1.10.0
[[ $(<"$result") == '--self-signed --public=203.0.113.7 owner/repo v1.10.0' ]]
touch "$CURRENT/panel-dynamic" "$CURRENT/panel-acme"
request v1.10.0
[[ $(<"$result") == '--public owner/repo v1.10.0' ]]
if installer_exit=1 request v1.10.0; then exit 1; fi
[[ $(<"$UPDATE_STATUS") == 'failed v1.10.0' ]]
echo 'Panel release upgrade tests passed.'
