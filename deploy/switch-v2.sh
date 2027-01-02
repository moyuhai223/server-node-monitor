#!/bin/sh
# Verified Linux 1.x -> 2.0.0-rc.2 replacement. No database or credential migration.
set -eu
PATH=/usr/sbin:/usr/bin:/sbin:/bin; export PATH
LC_ALL=C; export LC_ALL
unset CDPATH TAR_OPTIONS GZIP UNZIP UNZIPOPT
umask 077
fail() { printf '闪电监控：%s\n' "$*" >&2; exit 1; }
usage() {
    cat <<'EOF'
闪电监控：Linux systemd 1.x → Rust 2.0.0-rc.2（amd64 / arm64）
  sh switch-v2.sh master [--apply [端口]]   主控，默认 127.0.0.1:9999
  sh switch-v2.sh agent  [--apply]          探针，先确认 v2 主控已上线
主控地址示例：https://monitor.example.com，不能只填端口。
节点密钥由 v2 主控后台生成，共 64 个十六进制字符，请勿使用管理员密钥。
不带 --apply 只预览。一次只处理一个角色，请先备份旧库和配置。
先验签、核对 SHA-256 并备份旧程序和服务文件，再切换服务；新版通过检查后才移除旧版服务文件和程序。
保留 1.x 数据、配置、账号和反代；不会导入旧数据或复用密钥。
EOF
}
# All paths come from the fixed role list, never from a unit, environment or CLI path.
select_role() {
    name=snm-$1
    service=$name.service
    unit=/etc/systemd/system/$service
    dir=/opt/$name
    binary=$dir/$name
    start=$binary
    if [ "$1" = agent ]; then start="$binary run"; fi
}
trusted() {
    [ ! -L "$1" ] || fail "拒绝符号链接：$1"
    case $(stat -c '%u:%a' "$1") in
        0:?[0145][0145]) ;;
        *) fail "路径不属于 root 或权限不安全：$1" ;;
    esac
}
property() { systemctl show "$service" -p "$1" --value; }
check_install() {
    for path in /etc /etc/systemd /etc/systemd/system /opt "$dir" "$unit" "$binary"; do
        if [ -e "$path" ] || [ -L "$path" ]; then trusted "$path"; fi
    done
    [ -f "$unit" ] || fail "缺少标准服务文件，需手动核对：$unit"
    if [ -e "$binary" ]; then [ -f "$binary" ] || fail "程序路径异常：$binary"; fi
    # Reject overrides, multiple starts, extra stop hooks and linked units.
    awk -v user="$name" -v start="$start" -v env="/etc/$name/$1.env" '
        /^\[/ { service = ($0 == "[Service]") }
        /\\$/ || /^[[:space:]]*(Also|Alias|ExecStop|ExecStopPost)[[:space:]]*=/ { bad=1 }
        /^[[:space:]]*ExecStart[[:space:]]*=/ { if (!service || $0 != "ExecStart=" start) bad=1; x++ }
        /^[[:space:]]*User[[:space:]]*=/ { if (!service || $0 != "User=" user) bad=1; u++ }
        /^[[:space:]]*EnvironmentFile[[:space:]]*=/ { if (!service || $0 != "EnvironmentFile=" env) bad=1; e++ }
        END { exit (bad || x!=1 || u!=1 || e!=1) }
    ' "$unit" || fail "不是标准 1.x 服务：$unit"
    [ -d /run/systemd/system ] && command -v systemctl >/dev/null || fail '需要 systemd。'
    [ "$(property Id)" = "$service" ] && [ "$(property FragmentPath)" = "$unit" ] &&
        [ "$(property NeedDaemonReload)" = no ] || fail "systemd 加载的服务不匹配或需要重载：$service"
    overrides=$(property DropInPaths) || fail "无法核对覆盖配置：$service"
    if [ -n "$overrides" ]; then
        printf '检测到自定义覆盖配置：%s。为避免丢失配置，已中止自动切换。\n' "$service" >&2
        printf '查看覆盖文件路径：systemctl show %s -p DropInPaths --value\n' "$service" >&2
        fail '请先备份并在本机核对覆盖项，不要直接删除覆盖文件或强制卸载。'
    fi
}

fetch() {
    curl -qfsSL --proto '=https' --proto-redir '=https' --connect-timeout 15 \
        --max-time 180 --retry 2 --max-filesize 33554432 -o "$2" "$1"
}
get_bundle() {
    archive=$bundle.tar.gz
    checksum=$archive.sha256
    signature=$checksum.sig
    if [ -n "$source_dir" ] && { [ -e "$source_dir/$archive" ] || [ -e "$source_dir/$checksum" ] || [ -e "$source_dir/$signature" ]; }; then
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
    cd "$bundle"
    [ "$(cat VERSION)" = "$version" ] && [ "$(cat ARCH)" = "$arch" ] || fail '版本或架构不匹配。'
}
check_target() {
    check_install "$role"
    [ -f "$binary" ] && [ -x "$binary" ] || fail "旧程序缺失，不能安全切换：$binary"
    for path in /usr/local/bin/"$new" /usr/local/bin/"$new.previous" "$newunit" "$newunit.d" \
        /etc/lightning/"$role.key" /etc/lightning/"$role.env" /run/"$new.install-lock" /var/lib/"$new"; do
        [ ! -e "$path" ] && [ ! -L "$path" ] || fail "发现已有 2.x 文件，拒绝覆盖：$path"
    done
    if id "$new" >/dev/null 2>&1; then fail "账号 $new 已存在，请人工检查。"; fi
    [ ! -L /etc/lightning ] || fail '拒绝链接目录 /etc/lightning。'
    if [ -e /etc/lightning ]; then
        [ -d /etc/lightning ] && [ "$(stat -c '%u:%a' /etc/lightning)" = 0:755 ] || fail '请检查 /etc/lightning 的权限。'
    fi
    state=$(systemctl show "$new.service" -p LoadState --value) || [ "$state" = not-found ] || fail '无法检查新版服务状态。'
    [ "$state" = not-found ] || fail "已存在 $new.service，拒绝覆盖。"
}
cleanup() {
    status=$?
    trap - EXIT HUP INT TERM
    set +e
    if [ "$pending" = yes ]; then
        echo '切换未完成。如已生成新版文件，将保留供排查。' >&2
        if [ "$old_stopped" = no ]; then echo "本次操作尚未停止旧服务 $service。" >&2; fi
        if [ -f "$newunit" ] && cmp -s "$new.service" "$newunit"; then
            systemctl disable --now "$new.service" || echo "请手动检查 $new.service 是否已停止。" >&2
        fi
        if [ "$was_active" = active ] && [ "$old_stopped" = yes ]; then
            if systemctl start "$service" && systemctl is-active --quiet "$service"; then
                echo "已重新启动 $service。" >&2
            else
                echo "旧服务未能恢复，请立即检查 systemctl status $service。" >&2
            fi
        fi
    fi
    cd /
    if [ -n "$work" ]; then rm -rf -- "$work"; fi
    rmdir "$lock"
    exit "$status"
}
stop_old() {
    old_stopped=yes
    systemctl stop "$service" || fail "无法停止 $service。"
}
main() {
    version=2.0.0-rc.2
    role=${1:-}
    apply=no
    case "$role:$#:${2:-}" in
        :0:|--help:1:|-h:1:) usage; return ;;
        master:1:|agent:1:) ;;
        master:2:--apply|master:3:--apply|agent:2:--apply) apply=yes ;;
        *) usage >&2; exit 2 ;;
    esac
    port=${3-9999}
    case $port in ''|0*|*[!0-9]*|??????*) fail '端口应为 1–65535。' ;; esac
    [ "$port" -le 65535 ] || fail '端口应为 1–65535。'
    case $(uname -sm) in
        'Linux x86_64') arch=amd64 ;;
        'Linux aarch64'|'Linux arm64') arch=arm64 ;;
        *) fail '仅支持 Linux amd64 / arm64。' ;;
    esac
    [ "$(id -u)" = 0 ] || fail '请在 root 终端中执行。'
    select_role "$role"
    new=lightning-$role
    newunit=/etc/systemd/system/$new.service
    check_target
    echo "$service → $new.service ($version / $arch)。旧数据仅保留，不迁移。"
    if [ "$role" = master ]; then echo "新主控监听 127.0.0.1:$port"; fi
    if [ "$apply" = no ]; then echo '仅预览，未下载、停服或安装。确认后追加 --apply。'; return; fi
    bundle=lightning-monitor-$version-linux-$arch
    # Piped input must not pick up a package from an arbitrary working directory.
    source_dir=
    case $0 in *.sh) source_dir=$(cd -P "$(dirname "$0")" && pwd -P) ;; esac
    for tool in openssl sha256sum tar gzip mktemp useradd cmp install; do
        command -v "$tool" >/dev/null || fail "缺少 $tool。"
    done
    if [ "$role" = master ]; then
        command -v curl >/dev/null || fail '本机健康检查需要 curl。'
    else
        command -v su >/dev/null || fail '探针上报自检需要 su。'
        (test -t 0) 2>/dev/null </dev/tty || fail '请在 SSH 终端运行，准备好 2.x 节点密钥。'
    fi
    lock=/run/snm-uninstall-v1.lock
    pending=no; work=; old_stopped=no
    mkdir "$lock" || fail "无法取得换版锁：$lock"
    trap cleanup EXIT
    trap 'exit 1' HUP INT TERM
    work=$(mktemp -d /tmp/lightning-switch.XXXXXXXX)
    cd "$work"
    get_bundle
    ./install.sh verify
    check_target
    was_active=$(property ActiveState)
    case $was_active in active|inactive|failed) ;; *) fail "旧服务状态不稳定：$was_active" ;; esac
    if [ ! -d /var/backups ]; then mkdir -m 0755 /var/backups; fi
    trusted /var/backups
    backup=$(mktemp -d /var/backups/"$name"-1x.XXXXXXXX)
    cp -p "$unit" "$binary" "$backup/"
    cmp -s "$unit" "$backup/$service" && cmp -s "$binary" "$backup/$name" || fail '备份校验失败，未停服。'
    echo "旧版程序和服务文件备份：$backup"
    pending=yes
    if [ "$role" = master ]; then
        stop_old
        printf '%s\n' "$port" | ./install.sh setup master
        result=$(curl -qfsS --noproxy '*' --max-time 6 "http://127.0.0.1:$port/healthz") || fail '新主控健康检查失败。'
        [ "$result" = ok ] || fail '新主控健康检查响应异常。'
        info=$(curl -qfsS --noproxy '*' --max-time 6 "http://127.0.0.1:$port/api/v2/version") || fail '主控版本检查失败。'
        [ "$info" = "{\"version\":\"$version\"}" ] || fail '不是预期版本的主控。'
    else
        # No listening port to release. Keep the old agent up until a real v2 heartbeat succeeds.
        echo '请先确认 v2 主控已上线。主控地址填完整网址，不能只填端口；节点密钥请从 v2 后台复制。' >&2
        ./install.sh setup agent </dev/tty
        origin=$(sed -n 's/^LM_SERVER=//p' /etc/lightning/agent.env)
        # Offset the one-shot heartbeat from the service's two-second send interval.
        sleep 1
        (cd / && LM_SERVER="$origin" LM_KEY_FILE=/etc/lightning/agent.key \
            su -s /bin/sh lightning-agent -c 'exec /usr/local/bin/lightning-agent --once') || fail '新探针上报失败。请检查主控地址、HTTPS 证书和该节点的 v2 密钥。'
        echo '新探针已成功上报。'
        stop_old
    fi
    check_install "$role"
    cmp -s "$unit" "$backup/$service" && cmp -s "$binary" "$backup/$name" || fail '切换期间旧文件发生变化，拒绝清理。'
    systemctl is-active --quiet "$new.service" || fail '新服务未保持运行。'
    systemctl disable "$service" || fail '禁用旧服务失败。'
    pending=no
    rm -- "$unit" "$binary" || fail '新服务已启动，请人工检查旧服务残留文件。'
    systemctl daemon-reload || fail '新服务已启动，请手动运行 systemctl daemon-reload。'
    echo "已卸载 $service，已启用 $new.service。旧数据库和配置保留在原处。"
    if [ "$role" = master ]; then echo '管理员密钥：/etc/lightning/master.key，请核对 HTTPS 反代。'; fi
}
main "$@"
