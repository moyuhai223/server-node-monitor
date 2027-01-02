#!/bin/sh
# Linux bootstrap for the signed release candidate. The archive's install.sh owns system changes.
set -eu
PATH=/usr/sbin:/usr/bin:/sbin:/bin; export PATH
LC_ALL=C; export LC_ALL
unset CDPATH TAR_OPTIONS GZIP UNZIP UNZIPOPT
umask 077
fail() { printf '闪电监控：%s\n' "$*" >&2; exit 1; }
usage() {
    cat <<'EOF'
闪电监控 2.0.0-rc.2 · Linux amd64 / arm64
  sh quick-install.sh                  交互选择角色
  sh quick-install.sh master [端口]     安装主控，默认 127.0.0.1:9999
  sh quick-install.sh agent [主控地址]  安装探针，交互输入节点密钥
  sh quick-install.sh verify           仅校验签名、摘要和内容，不安装服务
  sh quick-install.sh commands         生成主控 / 探针安装命令
主控地址示例：https://monitor.example.com，不能只填端口。
节点密钥由 v2 主控后台生成，共 64 个十六进制字符，请勿使用管理员密钥。
优先使用脚本同目录的签名包。需要 OpenSSL，安装另需 root 和 systemd。不会卸载 1.x，也不会覆盖已有配置。
EOF
}
fetch() {
    curl -qfsSL --proto '=https' --proto-redir '=https' --connect-timeout 15 \
        --max-time 180 --retry 2 --max-filesize 33554432 -o "$2" "$1"
}
get_bundle() {
    archive=$name.tar.gz
    checksum=$archive.sha256
    signature=$checksum.sig
    if [ -e "$source_dir/$archive" ] || [ -e "$source_dir/$checksum" ] || [ -e "$source_dir/$signature" ]; then
        # Never mix partial local files with a remote build. Verify a private copy.
        for file in "$archive" "$checksum" "$signature"; do
            [ -f "$source_dir/$file" ] && [ ! -L "$source_dir/$file" ] || fail "本地文件缺失或不安全：$file"
            cp "$source_dir/$file" "$file"
        done
    else
        command -v curl >/dev/null || fail '在线下载需要 curl。'
        base="https://github.com/moyuhai223/server-node-monitor/releases/download/v$version"
        for file in "$archive" "$checksum" "$signature"; do
            fetch "$base/$file" "$file" || fail "无法取得 v$version 签名包，请使用离线候选套件。"
        done
    fi
    # The trust anchor belongs to the reviewed installer, not to the download.
    cat > release.pub <<'PUBLIC_KEY'
-----BEGIN PUBLIC KEY-----
MFkwEwYHKoZIzj0CAQYIKoZIzj0DAQcDQgAEMHuXlMR7ahH98w/pFotV+NIGERpx
KOwY+irLh+gHNZFegSn/isK/h34GtaqTAUuJCoH6+sHscvSXO+bvEfvM9g==
-----END PUBLIC KEY-----
PUBLIC_KEY
    openssl dgst -sha256 -verify release.pub -signature "$signature" "$checksum" >/dev/null ||
        fail '发布签名无效。'
    # Compare the complete canonical record (including version and platform).
    digest=$(sha256sum "$archive") || fail '无法计算摘要。'
    printf '%s  %s\n' "${digest%% *}" "$archive" > expected
    cmp -s expected "$checksum" || fail '发布文件名或 SHA-256 不匹配。'
    tar -xzf "$archive"
    cd "$name"
    [ "$(cat VERSION)" = "$version" ] && [ "$(cat ARCH)" = "$arch" ] || fail '版本或架构不匹配。'
}
main() {
    version=2.0.0-rc.2
    role=${1:-menu}
    case "$role:$#" in
        --help:1|-h:1) usage; return ;;
        master:1|master:2)
            port=${2-9999}
            case $port in ''|0*|*[!0-9]*|??????*) fail '端口应为 1–65535。' ;; esac
            [ "$port" -le 65535 ] || fail '端口应为 1–65535。' ;;
        commands:1)
            printf '%s\n' "# 闪电监控 $version" 'sh quick-install.sh verify' \
                'sh quick-install.sh master 9999' 'sh quick-install.sh agent'
            return ;;
        agent:2) [ -n "$2" ] || fail '主控地址不能为空。' ;;
        menu:0|agent:1|verify:1) ;;
        *) usage >&2; exit 2 ;;
    esac
    case $(uname -sm) in
        'Linux x86_64') arch=amd64 ;;
        'Linux aarch64'|'Linux arm64') arch=arm64 ;;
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
    for tool in openssl sha256sum cmp tar gzip mktemp; do
        command -v "$tool" >/dev/null || fail "缺少 $tool。"
    done
    source_dir=$(cd -P "$(dirname "$0")" && pwd -P)
    name=lightning-monitor-$version-linux-$arch
    work=$(mktemp -d /tmp/lightning-install.XXXXXXXX) || fail '不能创建临时目录。'
    trap 'rm -rf -- "$work"' EXIT
    trap 'exit 1' HUP INT TERM
    cd "$work"
    echo "正在校验闪电监控 $version (Linux $arch)…"
    get_bundle
    case $role in
        verify) ./install.sh verify; return ;;
        master) printf '%s\n' "$port" | ./install.sh setup master ;;
        agent) ./install.sh setup "$@" </dev/tty ;;
        menu) ./install.sh setup </dev/tty ;;
    esac
    echo '服务已安装。主控仅监听本机，请配置 HTTPS 反代；探针请在主控后台核对上报。'
}
main "$@"
