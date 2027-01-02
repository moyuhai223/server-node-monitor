#!/bin/sh
# Local zh-CN frontend for RC.2. Verify this script separately from the signed Linux archive.
# Linux bootstrap for the signed release candidate.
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
    case $role in
        verify) sh ./install-zh.sh verify; return ;;
        master) printf '%s\n' "$port" | sh ./install-zh.sh setup master ;;
        agent) sh ./install-zh.sh setup "$@" </dev/tty ;;
        menu) sh ./install-zh.sh setup </dev/tty ;;
    esac
    echo '服务已安装。主控仅监听本机，请配置 HTTPS 反代；探针请在主控后台核对上报。'
}
main "$@"
