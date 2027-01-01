#!/bin/sh
# Offline install for trusted, verified Lightning Monitor bundles. Run from any directory.
set -eu
PATH=/usr/sbin:/usr/bin:/sbin:/bin; export PATH
LC_ALL=C; export LC_ALL
umask 077
fail() { echo "lightning: $*" >&2; exit 1; }
usage() { fail 'usage: install.sh verify | install master | install agent HTTPS_ORIGIN < agent.key | upgrade master|agent | rollback master|agent'; }
cd -P "$(dirname "$0")"
case $(uname -sm) in 'Linux x86_64') arch=amd64 ;; 'Linux aarch64'|'Linux arm64') arch=arm64 ;; *) fail 'unsupported platform' ;; esac
[ "$(cat ARCH)" = "$arch" ] || fail 'wrong architecture'
sha256sum -c SHA256SUMS >/dev/null || fail 'package checksums failed'
version=$(cat VERSION)
for app in lightning-master lightning-agent; do
    [ "$(./"$app" --version)" = "$app $version" ] || fail 'version mismatch'
done
if [ "$#" = 1 ] && [ "$1" = verify ]; then echo "verified Linux $arch $version"; exit 0; fi
case "${1:-}:${2:-}:$#" in
    install:master:2|upgrade:master:2|rollback:master:2|upgrade:agent:2|rollback:agent:2) ;;
    install:agent:3)
        # Strict allowlist; never interpolate arbitrary input into an EnvironmentFile.
        case "$3" in *[!a-zA-Z0-9.:/-]*) fail 'invalid origin' ;; esac
        printf '%s\n' "$3" | grep -Eq '^(https://[A-Za-z0-9][A-Za-z0-9.-]*|http://127\.0\.0\.1)(:[0-9]{1,5})?$' || fail 'use an HTTPS origin, no path or credentials'
        port=${3#*://}; case "$port" in *:*) port=${port##*:}; [ "$port" -gt 0 ] && [ "$port" -le 65535 ] || fail 'invalid port' ;; esac
        [ ! -t 0 ] || fail 'redirect the key file to stdin'
        key=$(head -c 66)
        case "$key" in *[!a-fA-F0-9]*) fail 'invalid key' ;; esac
        [ "${#key}" = 64 ] || fail 'expected 64 hex characters' ;;
    *) usage ;;
esac
[ "$(id -u)" = 0 ] || fail 'root required'
[ -d /run/systemd/system ] && command -v systemctl >/dev/null || fail 'systemd required'
role=$2
app=lightning-$role
bin=/usr/local/bin/$app
unit=/etc/systemd/system/$app.service
conf=/etc/lightning
secret=$conf/$role.key
lock=/run/$app.install-lock
mkdir "$lock" || fail "operation already running: $lock"
next=; prev=; temp=
cleanup() {
    if [ -n "$next" ]; then rm -f -- "$next"; fi
    if [ -n "$prev" ]; then rm -f -- "$prev"; fi
    if [ -n "$temp" ]; then rm -f -- "$temp"; fi
    rmdir "$lock"
}
trap cleanup EXIT
trap 'exit 1' HUP INT TERM
for f in "$bin" "$bin.previous" "$unit" "$conf" "$secret" "$conf/$role.env"; do
    [ ! -L "$f" ] || fail "refusing symlink $f"
    if [ "$f" != "$conf" ] && [ -e "$f" ]; then [ -f "$f" ] || fail "not a file: $f"; fi
done
healthy() {
    # Check after startup, before the unit's RestartSec delay.
    sleep 2
    systemctl is-active --quiet "$app.service"
}
if [ "$1" = install ]; then
    for f in "$bin" "$bin.previous" "$unit" "$secret" "$conf/$role.env"; do
        [ ! -e "$f" ] || fail "already exists: $f; use upgrade or inspect manually"
    done
    if [ -d "$conf" ]; then
        [ "$(stat -c '%u:%a' "$conf")" = 0:755 ] || fail 'expected root-owned /etc/lightning with mode 0755'
    else
        mkdir -m 0755 "$conf"
    fi
    if id "$app" >/dev/null 2>&1; then
        fail "account $app already exists; inspect manual installation"
    fi
    useradd --system --user-group --no-create-home --home-dir /nonexistent --shell /usr/sbin/nologin "$app"
    temp=$(mktemp "$conf/.$role.XXXXXX")
    if [ "$role" = master ]; then
        ./lightning-master keygen > "$temp"
    else
        printf '%s\n' "$key" > "$temp"; unset key
        printf 'LM_SERVER=%s\n' "$3" > "$conf/agent.env"
    fi
    chown "root:$app" "$temp"; chmod 0640 "$temp"; mv "$temp" "$secret"; temp=
    install -D -m 0755 "$app" "$bin"
    install -D -m 0644 "$app.service" "$unit"
    systemctl daemon-reload
    systemctl enable --now "$app.service"
    healthy || fail "check journalctl -u $app; configuration retained"
    echo "installed $app $version; key: $secret"
    exit 0
fi
[ -x "$bin" ] && [ -f "$secret" ] && [ -f "$unit" ] || fail 'not installed'
cmp -s "$app.service" "$unit" || fail 'service definition differs; review it manually'
systemctl is-active --quiet "$app.service" || fail 'service is not running'
src=$app
if [ "$1" = rollback ]; then src=$bin.previous; [ -x "$src" ] || fail 'no rollback binary'; fi
if cmp -s "$src" "$bin"; then echo "$app already matches"; exit 0; fi
# Stage both files on the same filesystem. Keep the old key, environment, unit and DB.
next=$(mktemp "$bin.next.XXXXXX"); prev=$(mktemp "$bin.save.XXXXXX")
install -m 0755 "$src" "$next"; install -m 0755 "$bin" "$prev"
mv -f "$next" "$bin"; next=
if systemctl restart "$app.service" && healthy; then
    mv -f "$prev" "$bin.previous"; prev=
    echo "$1 complete: $app"
else
    mv -f "$prev" "$bin"; prev=
    systemctl restart "$app.service" && healthy || fail 'previous file restored, service restart failed'
    fail 'startup failed; restored previous binary'
fi
