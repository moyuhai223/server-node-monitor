#!/bin/sh
# Local zh-CN frontend for RC.2. Verify this script separately from the signed Linux archive.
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
    ./install.sh verify >/dev/null || fail '原版安装包校验失败，已停止。'
    # Keep the signed install.sh intact. The translated copy repeats its file checks.
    ( set -C; cat > ./install-zh.sh <<'LIGHTNING_LOCAL_ZH_EOF'
#!/bin/sh
# Offline install for trusted, verified Lightning Monitor bundles. Run from any directory.
set -eu
PATH=/usr/sbin:/usr/bin:/sbin:/bin; export PATH
LC_ALL=C; export LC_ALL
umask 077
fail() { printf '闪电监控：%s\n' "$*" >&2; exit 1; }
usage() {
    cat <<'EOF'
闪电监控 · Linux 离线安装与维护
  sh install.sh verify                       校验安装包，不安装服务
  sh install.sh setup                        交互选择主控或探针
  sh install.sh setup master                 主控：回车使用 127.0.0.1:9999
  sh install.sh setup agent [主控地址]       探针：按提示输入节点密钥
  sh install.sh install master               非交互安装主控
  sh install.sh install agent 主控地址 < agent.key
  sh install.sh upgrade   master|agent       升级指定服务
  sh install.sh rollback  master|agent       恢复上一份程序
  sh install.sh uninstall master|agent       卸载程序，保留配置和数据
  sh install.sh reinstall master|agent       使用保留的配置重新安装
主控地址示例：https://monitor.example.com，不能只填端口或附加路径。
节点密钥来自 v2 后台「添加节点」或「重置密钥」，共 64 个十六进制字符。
请勿使用管理员密钥或旧版密钥，不要将密钥写在命令行里。
EOF
}
bad_usage() { usage >&2; exit 2; }
case "${1:-}:$#" in --help:1|-h:1) usage; exit 0 ;; esac
cd -P "$(dirname "$0")"
case $(uname -sm) in 'Linux x86_64') arch=amd64 ;; 'Linux aarch64'|'Linux arm64') arch=arm64 ;; *) fail '仅支持 Linux amd64 和 arm64。' ;; esac
[ "$(cat ARCH)" = "$arch" ] || fail '安装包与当前 CPU 架构不符，请下载对应版本。'
sha256sum -c SHA256SUMS >/dev/null || fail '文件校验失败，请重新获取并验证安装包。'
version=$(cat VERSION)
for app in lightning-master lightning-agent; do
    [ "$(./"$app" --version)" = "$app $version" ] || fail '主控或探针版本与安装包不一致。'
done
if [ "$#" = 1 ] && [ "$1" = verify ]; then echo "安装包校验通过：Linux $arch，版本 $version。"; exit 0; fi
[ "$(id -u)" = 0 ] || fail '请使用 root 账户执行。'
[ -d /run/systemd/system ] && command -v systemctl >/dev/null || fail '需要正在运行的 systemd。'
valid_port() {
    case "$1" in ''|*[!0-9]*|0*|??????*) fail '端口无效，请输入 1 到 65535 之间的整数，不能以 0 开头。' ;; esac
    [ "$1" -le 65535 ] || fail '端口无效，请输入 1 到 65535 之间的整数，不能以 0 开头。'
}
read_key() {
    if [ -t 0 ]; then
        [ "$guided" = yes ] || fail '请从标准输入读取节点密钥文件，或使用 sh install.sh setup agent 交互安装。'
        printf '%s\n' '请在 v2 主控后台「添加节点」或「重置密钥」，复制该节点的专属密钥。' \
            '只粘贴 64 个十六进制字符，不要使用管理员密钥或旧版密钥。' >&2
        tty_mode=$(stty -g) || fail '无法读取终端设置，请在交互式终端中安装。'
        trap 'stty "$tty_mode"; printf "\n" >&2' EXIT
        trap 'exit 1' HUP INT TERM
        stty -echo || fail '无法隐藏输入，已停止读取密钥。'
        printf '请输入节点密钥（输入时不显示）：' >&2
        IFS= read -r key || fail '未读到节点密钥，已取消安装。'
        stty "$tty_mode"; trap - EXIT HUP INT TERM
        printf '\n' >&2
    else
        key=$(head -c 66)
    fi
    case "$key" in
        '') fail '节点密钥不能为空，请复制 v2 后台生成的节点密钥。' ;;
        *[!a-fA-F0-9]*) fail '节点密钥必须是 64 个十六进制字符（0–9、a–f、A–F），请勿粘贴空格或整条命令。' ;;
    esac
    [ "${#key}" = 64 ] || fail '节点密钥长度不正确，需要 64 个十六进制字符。请从 v2 后台重新复制。'
}
guided=no
if [ "${1:-}" = setup ]; then
    guided=yes
    [ "$#" -le 2 ] || { [ "$#" = 3 ] && [ "$2" = agent ]; } || bad_usage
    if [ "$#" = 1 ]; then
        printf '请选择角色（主控输入 master，探针输入 agent）：' >&2
        IFS= read -r choice || bad_usage
        set -- setup "$choice"
    fi
    case "$2" in
        master)
            if [ -t 0 ]; then printf '请输入主控本机监听端口（127.0.0.1，回车使用默认值）[9999]：' >&2; fi
            IFS= read -r listen || bad_usage
            listen=${listen:-9999}; valid_port "$listen"
            set -- install master ;;
        agent)
            if [ "$#" = 3 ]; then
                origin=$3
            else
                printf '%s\n' '主控地址示例：https://monitor.example.com（不带路径或末尾斜杠）。' \
                    '仅当探针和主控在同一台机器时，可用 http://127.0.0.1:9999。不能只填端口。' >&2
                printf '请输入主控地址：' >&2
                IFS= read -r origin || bad_usage
            fi
            set -- install agent "$origin" ;;
        *) bad_usage ;;
    esac
fi
case "${1:-}:${2:-}:$#" in
    install:master:2|upgrade:master:2|rollback:master:2|upgrade:agent:2|rollback:agent:2) ;;
    uninstall:master:2|uninstall:agent:2|reinstall:master:2|reinstall:agent:2) ;;
    install:agent:3)
        # Strict allowlist; never interpolate arbitrary input into an EnvironmentFile.
        case "$3" in
            '') fail '主控地址不能为空，请输入完整地址，例如 https://monitor.example.com。' ;;
            *[!0-9]*) ;;
            *) fail '不能只填端口。请填写主控完整地址，例如 https://monitor.example.com。' ;;
        esac
        case "$3" in *[!a-zA-Z0-9.:/-]*) fail '主控地址不能包含空格、账号、密码或查询参数。示例：https://monitor.example.com。' ;; esac
        printf '%s\n' "$3" | grep -Eq '^(https://[A-Za-z0-9][A-Za-z0-9.-]*|http://127\.0\.0\.1)(:[0-9]{1,5})?$' || fail '主控地址应为 https://域名，可带端口，不要带路径或末尾斜杠。同机可用 http://127.0.0.1:9999。'
        host=${3#*://}; case "$host" in *:*) valid_port "${host##*:}" ;; esac
        read_key ;;
    *) bad_usage ;;
esac
role=$2
app=lightning-$role
bin=/usr/local/bin/$app
unit=/etc/systemd/system/$app.service
conf=/etc/lightning
secret=$conf/$role.key
lock=/run/$app.install-lock
mkdir "$lock" || fail "操作锁已存在，请先确认是否有其他安装任务：$lock"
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
    [ ! -L "$f" ] || fail "拒绝使用符号链接：$f"
    if [ "$f" != "$conf" ] && [ -e "$f" ]; then [ -f "$f" ] || fail "不是普通文件：$f"; fi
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
    healthy || fail "服务未正常启动，已保留配置。请查看日志：journalctl -u $app"
    echo "已安装 $app $version。密钥文件：$secret"
}
if [ -e "$conf" ]; then
    [ -d "$conf" ] && [ "$(stat -c '%u:%a' "$conf")" = 0:755 ] || fail '请检查 /etc/lightning：所有者应为 root，权限应为 0755。'
fi
if [ "$1" = reinstall ]; then
    for f in "$bin" "$bin.previous" "$unit"; do
        [ ! -e "$f" ] || fail "文件已存在，拒绝覆盖：$f"
    done
    [ "$(id -u "$app")" -gt 0 ] && [ "$(stat -c '%u:%G:%a' "$secret")" = "0:$app:640" ] || fail '请检查保留的服务账户和密钥文件权限。'
    if [ "$role" = agent ] || [ -e "$conf/$role.env" ]; then
        [ "$(stat -c '%u:%a' "$conf/$role.env")" = 0:600 ] || fail '请检查保留的环境配置文件权限。'
    fi
    enable_service
    exit 0
fi
if [ "$1" = install ]; then
    for f in "$bin" "$bin.previous" "$unit" "$secret" "$conf/$role.env"; do
        [ ! -e "$f" ] || fail "已有文件：$f。请先核对安装状态，已有 v2 请使用 upgrade 升级。"
    done
    [ -d "$conf" ] || mkdir -m 0755 "$conf"
    if id "$app" >/dev/null 2>&1; then
        fail "服务账户 $app 已存在，请先核对原有安装。"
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
[ -x "$bin" ] && [ -f "$secret" ] && [ -f "$unit" ] || fail '未找到完整的安装，请检查程序、密钥及服务文件。'
cmp -s "$app.service" "$unit" || fail '服务定义与安装包不同，请人工核对后再操作。'
if [ "$1" = uninstall ]; then
    # No purge mode: config, service account, SQLite, verifier and backups survive.
    for f in "$bin" "$bin.previous"; do
        [ ! -e "$f" ] || [ "$(stat -c '%u:%a' "$f")" = 0:755 ] || fail "文件所有者或权限异常：$f"
    done
    systemctl disable --now "$app.service"
    rm -f -- "$unit" "$bin" "$bin.previous"
    systemctl daemon-reload
    echo "已卸载 $app 服务和程序，保留账户、配置、密钥和数据。"
    exit 0
fi
systemctl is-active --quiet "$app.service" || fail '服务未运行，无法升级或回退。'
src=$app
if [ "$1" = rollback ]; then src=$bin.previous; [ -x "$src" ] || fail '没有可供回退的上一版程序。'; fi
if cmp -s "$src" "$bin"; then echo "$app 已是目标版本，无需替换。"; exit 0; fi
# Stage both files on the same filesystem. Keep the old key, environment, unit and DB.
next=$(mktemp "$bin.next.XXXXXX"); prev=$(mktemp "$bin.save.XXXXXX")
install -m 0755 "$src" "$next"; install -m 0755 "$bin" "$prev"
mv -f "$next" "$bin"; next=
if systemctl restart "$app.service" && healthy; then
    mv -f "$prev" "$bin.previous"; prev=
    if [ "$1" = rollback ]; then echo "已回退 $app。"; else echo "已升级 $app。"; fi
else
    mv -f "$prev" "$bin"; prev=
    systemctl restart "$app.service" && healthy || fail '已恢复原程序，但服务重启失败，请立即检查服务状态。'
    fail '目标版本启动失败，已恢复原程序并重启服务。'
fi
LIGHTNING_LOCAL_ZH_EOF
    ) || fail '无法在临时目录中创建中文安装向导。'
    sh ./install-zh.sh verify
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
        printf '%s\n' "$port" | sh ./install-zh.sh setup master
        result=$(curl -qfsS --noproxy '*' --max-time 6 "http://127.0.0.1:$port/healthz") || fail '新主控健康检查失败。'
        [ "$result" = ok ] || fail '新主控健康检查响应异常。'
        info=$(curl -qfsS --noproxy '*' --max-time 6 "http://127.0.0.1:$port/api/v2/version") || fail '主控版本检查失败。'
        [ "$info" = "{\"version\":\"$version\"}" ] || fail '不是预期版本的主控。'
    else
        # No listening port to release. Keep the old agent up until a real v2 heartbeat succeeds.
        echo '请先确认 v2 主控已上线。主控地址填完整网址，不能只填端口；节点密钥请从 v2 后台复制。' >&2
        sh ./install-zh.sh setup agent </dev/tty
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
