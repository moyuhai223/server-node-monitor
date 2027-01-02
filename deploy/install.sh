#!/bin/sh
# Offline install for trusted, verified Lightning Monitor bundles. Run from any directory.
set -eu
PATH=/usr/sbin:/usr/bin:/sbin:/bin; export PATH
LC_ALL=C; export LC_ALL
umask 077
fail() { echo "lightning: $*" >&2; exit 1; }
usage() { fail 'usage: install.sh verify | setup [master|agent [HTTPS_ORIGIN]] | install master | install agent HTTPS_ORIGIN < agent.key | upgrade master|agent | rollback master|agent | uninstall master|agent | reinstall master|agent'; }
cd -P "$(dirname "$0")"
case $(uname -sm) in 'Linux x86_64') arch=amd64 ;; 'Linux aarch64'|'Linux arm64') arch=arm64 ;; *) fail 'unsupported platform' ;; esac
[ "$(cat ARCH)" = "$arch" ] || fail 'wrong architecture'
sha256sum -c SHA256SUMS >/dev/null || fail 'package checksums failed'
version=$(cat VERSION)
for app in lightning-master lightning-agent; do
    [ "$(./"$app" --version)" = "$app $version" ] || fail 'version mismatch'
done
if [ "$#" = 1 ] && [ "$1" = verify ]; then echo "verified Linux $arch $version"; exit 0; fi
[ "$(id -u)" = 0 ] || fail 'root required'
[ -d /run/systemd/system ] && command -v systemctl >/dev/null || fail 'systemd required'
valid_port() {
    case "$1" in ''|*[!0-9]*|0*|??????*) fail 'invalid port' ;; esac
    [ "$1" -le 65535 ] || fail 'invalid port'
}
read_key() {
    if [ -t 0 ]; then
        [ "$guided" = yes ] || fail 'redirect the key file to stdin'
        tty_mode=$(stty -g) || fail 'cannot read terminal settings'
        trap 'stty "$tty_mode"; printf "\n" >&2' EXIT
        trap 'exit 1' HUP INT TERM
        stty -echo || fail 'cannot disable echo'
        printf 'Node key (hidden): ' >&2
        IFS= read -r key || fail 'missing key'
        stty "$tty_mode"; trap - EXIT HUP INT TERM
        printf '\n' >&2
    else
        key=$(head -c 66)
    fi
    case "$key" in *[!a-fA-F0-9]*) fail 'invalid key' ;; esac
    [ "${#key}" = 64 ] || fail 'expected 64 hex characters'
}
guided=no
if [ "${1:-}" = setup ]; then
    guided=yes
    [ "$#" -le 2 ] || { [ "$#" = 3 ] && [ "$2" = agent ]; } || usage
    if [ "$#" = 1 ]; then
        printf 'Role (master/agent): ' >&2
        IFS= read -r choice || usage
        set -- setup "$choice"
    fi
    case "$2" in
        master)
            printf 'Local port on 127.0.0.1 [9999]: ' >&2
            IFS= read -r listen || usage
            listen=${listen:-9999}; valid_port "$listen"
            set -- install master ;;
        agent)
            if [ "$#" = 3 ]; then
                origin=$3
            else
                printf 'Master HTTPS origin: ' >&2
                IFS= read -r origin || usage
            fi
            set -- install agent "$origin" ;;
        *) usage ;;
    esac
fi
case "${1:-}:${2:-}:$#" in
    install:master:2|upgrade:master:2|rollback:master:2|upgrade:agent:2|rollback:agent:2) ;;
    uninstall:master:2|uninstall:agent:2|reinstall:master:2|reinstall:agent:2) ;;
    install:agent:3)
        # Strict allowlist; never interpolate arbitrary input into an EnvironmentFile.
        case "$3" in *[!a-zA-Z0-9.:/-]*) fail 'invalid origin' ;; esac
        printf '%s\n' "$3" | grep -Eq '^(https://[A-Za-z0-9][A-Za-z0-9.-]*|http://127\.0\.0\.1)(:[0-9]{1,5})?$' || fail 'use an HTTPS origin, no path or credentials'
        host=${3#*://}; case "$host" in *:*) valid_port "${host##*:}" ;; esac
        read_key ;;
    *) usage ;;
esac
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
enable_service() {
    install -D -m 0755 "$app" "$bin"
    install -D -m 0644 "$app.service" "$unit"
    systemctl daemon-reload
    systemctl enable --now "$app.service"
    healthy || fail "check journalctl -u $app; configuration retained"
    echo "installed $app $version; key: $secret"
}
if [ -e "$conf" ]; then
    [ -d "$conf" ] && [ "$(stat -c '%u:%a' "$conf")" = 0:755 ] || fail 'expected root-owned /etc/lightning with mode 0755'
fi
if [ "$1" = reinstall ]; then
    for f in "$bin" "$bin.previous" "$unit"; do
        [ ! -e "$f" ] || fail "already exists: $f"
    done
    [ "$(id -u "$app")" -gt 0 ] && [ "$(stat -c '%u:%G:%a' "$secret")" = "0:$app:640" ] || fail 'check retained account and key'
    if [ "$role" = agent ] || [ -e "$conf/$role.env" ]; then
        [ "$(stat -c '%u:%a' "$conf/$role.env")" = 0:600 ] || fail 'check retained environment'
    fi
    enable_service
    exit 0
fi
if [ "$1" = install ]; then
    for f in "$bin" "$bin.previous" "$unit" "$secret" "$conf/$role.env"; do
        [ ! -e "$f" ] || fail "already exists: $f; use upgrade or inspect manually"
    done
    [ -d "$conf" ] || mkdir -m 0755 "$conf"
    if id "$app" >/dev/null 2>&1; then
        fail "account $app already exists; inspect manual installation"
    fi
    useradd --system --user-group --no-create-home --home-dir /nonexistent --shell /usr/sbin/nologin "$app"
    temp=$(mktemp "$conf/.$role.XXXXXX")
    if [ "$role" = master ]; then
        ./lightning-master keygen > "$temp"
        if [ "$guided" = yes ]; then
            printf 'LM_LISTEN=127.0.0.1:%s\n' "$listen" > "$conf/master.env"
        fi
    else
        printf '%s\n' "$key" > "$temp"; unset key
        printf 'LM_SERVER=%s\n' "$3" > "$conf/agent.env"
    fi
    chown "root:$app" "$temp"; chmod 0640 "$temp"; mv "$temp" "$secret"; temp=
    enable_service
    exit 0
fi
[ -x "$bin" ] && [ -f "$secret" ] && [ -f "$unit" ] || fail 'not installed'
cmp -s "$app.service" "$unit" || fail 'service definition differs; review it manually'
if [ "$1" = uninstall ]; then
    # No purge mode: config, service account, SQLite, verifier and backups survive.
    for f in "$bin" "$bin.previous"; do
        [ ! -e "$f" ] || [ "$(stat -c '%u:%a' "$f")" = 0:755 ] || fail "unexpected owner or mode: $f"
    done
    systemctl disable --now "$app.service"
    rm -f -- "$unit" "$bin" "$bin.previous"
    systemctl daemon-reload
    echo "removed $app service and programs; retained account, configuration, keys and data"
    exit 0
fi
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
