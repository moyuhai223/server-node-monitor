#!/bin/sh
# Non-root smoke test of a Linux bundle. Never starts host services.
set -eu
[ "$#" = 1 ] || exit 2
bundle=$(realpath "$1")
bench=$(realpath "$(dirname "$0")/../tools/bench.py")
work=$(mktemp -d)
trap 'rm -rf -- "$work"' EXIT
tar -xzf "$bundle" -C "$work"
cd "$work"/lightning-monitor-*-linux-*
./install.sh verify
sh deploy/quick-install.sh --help | grep -q 'verify'
sh deploy/quick-install.sh commands | grep -Fxq 'sh quick-install.sh master 9999'
grep -Fq 'reverse_proxy 127.0.0.1:9999' deploy/Caddyfile
grep -Fq 'proxy_pass http://127.0.0.1:9999;' deploy/nginx.conf
for invalid in 0 65536 -1; do
    if sh deploy/quick-install.sh master "$invalid" >/dev/null 2>&1; then exit 1; fi
done
sh deploy/uninstall-v1.sh --help | grep -q -- '--apply'
for file in docs/release.md deploy/release.pub deploy/release.py README.en.md CHANGELOG.md docs/security.md deploy/nginx.conf deploy/Caddyfile; do
    test -s "$file"
done
./lightning-agent --sample | python3 -c 'import json,sys; s=json.load(sys.stdin); assert s["ram"]>0 and s["cores"]>0'
if command -v systemd-analyze >/dev/null; then
    mkdir "$work/units"
    for name in lightning-master lightning-agent; do
        sed "s|^ExecStart=/usr/local/bin/|ExecStart=$PWD/|" "$name.service" > "$work/units/$name.service"
        systemd-analyze verify "$work/units/$name.service"
    done
fi
python3 "$bench" . --requests 20 --clients 2 --nodes 3
printf 'invalid\n' >> lightning-agent.service
if ./install.sh verify >/dev/null 2>&1; then echo 'tamper not detected' >&2; exit 1; fi
echo 'Linux package smoke test passed'
