#!/bin/sh
# Retire the official Linux 1.x systemd install. Never source the old env files.
set -eu
PATH=/usr/sbin:/usr/bin:/sbin:/bin; export PATH
LC_ALL=C; export LC_ALL
umask 077
fail() { printf '错误：%s\n' "$*" >&2; exit 1; }
usage() {
    cat <<'EOF'
闪电监控 1.x · Linux / systemd
  sh uninstall-v1.sh [master|agent|all] [--dry-run]
  sudo sh uninstall-v1.sh <master|agent|all> --apply
不带参数仅预览本机主控和探针。执行时停止服务、禁用自启并删除对应服务文件和可执行文件。
保留数据库、备份、配置、密钥、服务账号、反向代理及其他文件；不处理 Rust 2.x。
EOF
}
case ${1:-} in
    -h|--help) usage; exit 0 ;;
    ''|--dry-run) [ "$#" -le 1 ] || { usage >&2; exit 2; }; set -- all ;;
    master|agent|all) ;;
    *) usage >&2; exit 2 ;;
esac
case "$#:${2:-}" in
    1:|2:--dry-run) apply=no ;;
    2:--apply) apply=yes ;;
    *) usage >&2; exit 2 ;;
esac
case $1 in
    all) set -- agent master ;;
    *) set -- "$1" ;;
esac
[ "$(uname -s)" = Linux ] || fail '仅支持 Linux。'
if [ "$apply" = yes ]; then
    [ "$(id -u)" = 0 ] || fail '请使用 sudo 执行。'
    lock=/run/snm-uninstall-v1.lock
    mkdir "$lock" || fail "无法取得卸载锁：$lock"
    trap 'rmdir "$lock"' EXIT
    trap 'exit 1' HUP INT TERM
else
    echo '仅预览，未修改系统。'
fi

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
    [ -z "$overrides" ] || fail "检测到自定义覆盖配置：$service"
}

# Preflight every selected role before stopping even one service.
found=
for role do
    select_role "$role"
    if [ ! -e "$unit" ] && [ ! -L "$unit" ] && [ ! -e "$binary" ] && [ ! -L "$binary" ]; then
        echo "$service：未发现标准安装，跳过。"
        continue
    fi
    check_install "$role"
    echo "$service：停止并禁用，移除 $unit 和 $binary（如存在）。"
    found="$found $role"
done
[ -n "$found" ] || exit 0
echo '保留数据、备份、配置、密钥、账号和反向代理。请先备份，退役节点请在旧主控撤销密钥。'
[ "$apply" = yes ] || exit 0
for role in $found; do
    select_role "$role"
    check_install "$role"
    systemctl stop "$service" || fail "停止失败，未删除 $service 的文件。"
    systemctl disable "$service" || fail "禁用失败，未删除 $service 的文件。"
    rm -f -- "$binary"
    rm -- "$unit"
    systemctl daemon-reload || fail "文件已移除，请手动运行 systemctl daemon-reload。"
    if [ -d "$dir" ]; then rmdir "$dir" 2>/dev/null || echo "保留目录：$dir"; fi
    echo "已卸载 $service。"
done
