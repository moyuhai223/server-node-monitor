#!/bin/sh
# Linux bootstrap for the fixed Rust beta. The archive's install.sh owns system changes.
set -eu
PATH=/usr/sbin:/usr/bin:/sbin:/bin; export PATH
LC_ALL=C; export LC_ALL
unset CDPATH TAR_OPTIONS GZIP UNZIP UNZIPOPT
umask 077
fail() { printf '闪电监控：%s\n' "$*" >&2; exit 1; }
usage() {
    cat <<'EOF'
Lightning Monitor 2.0.0-beta.1 · Linux amd64 / arm64
  sh quick-install.sh                  交互选择角色
  sh quick-install.sh master [PORT]    安装主控，默认 127.0.0.1:5080
  sh quick-install.sh agent            安装探针，交互输入主控地址和节点密钥
  sh quick-install.sh verify           仅下载并校验，不安装服务
安装需要 root 和 systemd。不会卸载 1.x，也不会覆盖已有配置。
EOF
}
fetch() {
    curl -qfsSL --proto '=https' --proto-redir '=https' --connect-timeout 15 \
        --max-time 180 --retry 2 --max-filesize 33554432 -o "$2" "$1"
}
check() {
    printf '%s  %s\n' "$1" "$2" | sha256sum -c - >/dev/null || fail "$2 SHA-256 校验失败，已中止。"
}
get_bundle() {
    # GitHub Actions run 53165781868, tag v2.0.0-beta.1. Never trust a relay's checksum.
    repo=moyuhai223/server-node-monitor
    zip_url="https://nightly.link/$repo/actions/runs/53165781868/lightning-linux-$arch.zip"
    archive=$name.tar.gz
    if fetch "$zip_url" artifact.zip; then
        check "$zip_sha" artifact.zip
        if command -v unzip >/dev/null; then
            unzip -p artifact.zip "$archive" > "$archive"
        else
            python3 -I -c 'import sys,zipfile; sys.stdout.buffer.write(zipfile.ZipFile("artifact.zip").read(sys.argv[1]))' "$archive" > "$archive"
        fi
    else
        # A future release mirror must carry the very same CI tarball, not a rebuild.
        fetch "https://github.com/$repo/releases/download/v$version/$archive" "$archive" ||
            fail '未能取得固定测试包，请检查网络或使用已校验的离线包。'
    fi
    check "$tar_sha" "$archive"
    tar -xzf "$archive"
    cd "$name"
    [ "$(cat VERSION)" = "$version" ] && [ "$(cat ARCH)" = "$arch" ] || fail '版本或架构不匹配。'
}
main() {
    version=2.0.0-beta.1
    role=${1:-menu}
    case "$role:$#" in
        --help:1|-h:1) usage; return ;;
        master:1|master:2)
            port=${2-5080}
            case $port in ''|0*|*[!0-9]*|??????*) fail '端口应为 1–65535。' ;; esac
            [ "$port" -le 65535 ] || fail '端口应为 1–65535。' ;;
        menu:0|agent:1|verify:1) ;;
        *) usage >&2; exit 2 ;;
    esac
    case $(uname -sm) in
        'Linux x86_64')
            arch=amd64
            zip_sha=3f1f34ddb1803f2d23ba3a3d46173fe700749cdf41c2a4d2350bb0ac6c57bf44
            tar_sha=51b465dc4a59a708177cb2fc07e03582b42fcd4c5ba514508368a2a8f8226b28 ;;
        'Linux aarch64'|'Linux arm64')
            arch=arm64
            zip_sha=f42f64e586d56f8c76c39b0f9e9e8d4e77281eb00e8206a25601f4bb780c7392
            tar_sha=4ab7ec14720ce86ebd882c028d54c8e03b0545110c062b633c37458ac7ef5347 ;;
        *) fail '仅支持 Linux amd64 / arm64。' ;;
    esac
    if [ "$role" != verify ]; then
        [ "$(id -u)" = 0 ] || fail '请使用 root 账户运行。'
        [ -d /run/systemd/system ] && command -v systemctl >/dev/null || fail '需要正在运行的 systemd。'
        command -v useradd >/dev/null || fail '缺少 useradd。'
        if [ "$role" != master ]; then
            # With curl | sh, stdin contains shell source, never the node key.
            (test -t 0) 2>/dev/null </dev/tty || fail '交互安装需要终端，请在 SSH 终端中运行。'
        fi
    fi
    for tool in curl sha256sum tar gzip mktemp; do
        command -v "$tool" >/dev/null || fail "缺少 $tool。"
    done
    command -v unzip >/dev/null || command -v python3 >/dev/null || fail '需要 unzip 或 Python 3。'
    name=lightning-monitor-$version-linux-$arch
    work=$(mktemp -d /tmp/lightning-install.XXXXXXXX) || fail '不能创建临时目录。'
    trap 'rm -rf -- "$work"' EXIT
    trap 'exit 1' HUP INT TERM
    cd "$work"
    echo "正在下载并校验 Lightning Monitor $version (Linux $arch)…"
    get_bundle
    case $role in
        verify) ./install.sh verify; return ;;
        master) printf '%s\n' "$port" | ./install.sh setup master ;;
        agent) ./install.sh setup agent </dev/tty ;;
        menu) ./install.sh setup </dev/tty ;;
    esac
    echo '服务已安装。主控仅监听本机，请配置 HTTPS 反代；探针请在主控后台核对上报。'
}
main "$@"
