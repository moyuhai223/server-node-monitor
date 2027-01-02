# Linux 原生部署 · Lightning Monitor 2

适合采用 systemd 的新主机，按 `uname -m` 选择：`x86_64` 为 amd64，`aarch64` 为 arm64。压缩包内的主控和探针分别独立运行。新装要求有 `useradd`、`systemctl` 和 GNU coreutils。包内离线安装脚本不联网，不安装反向代理，不改变防火墙。只安装本机需要的角色。

## 旧版切换

仅适用于标准 1.x 服务。按[换版指引](../README.md#linux-一键卸载-v1-并安装-v2)下载、校验单独的 `switch-v2.sh`。需 root、systemd、OpenSSL、curl、useradd、cmp、awk、tar、gzip 和 coreutils，探针另需 su 和交互终端。先运行 `sh switch-v2.sh master` 或 `sh switch-v2.sh agent` 预览。确认备份后为选定角色追加 `--apply`。已安装 2.x 的主机请走下方升级流程。

切换前请另行保存数据库和密钥。脚本只备份被替换的旧程序和服务文件；不会导入旧数据。若切换失败，先检查两代服务状态和日志、原有端口、反代配置与备份位置，不要盲目删除新文件或重复运行。

## 换版排错与输入示例

先在旧主控机上预览 `sh switch-v2.sh master`。确认旧库、配置和密钥已独立备份，且没有自定义覆盖项后，再按换版指引执行。旧服务名为 `snm-master.service` 和 `snm-agent.service`，新服务名为 `lightning-master.service` 和 `lightning-agent.service`，无需查找 `shandian_status`。

**提示「检测到自定义覆盖配置」**：脚本拒绝自动替换带有 systemd 补充配置的服务。先在对应主机查看文件路径和运行状态，以下命令不会修改服务：

```sh
systemctl show snm-master.service -p DropInPaths --value
systemctl is-active snm-master.service
```

如果报错的是探针，把服务名换成 `snm-agent.service`。请在本机备份并检查这些文件，确认启动参数、运行用户、数据目录和端口是否经过定制。不要直接删除覆盖文件或绕过检查。无法确认时，保留旧服务，优先在另一台主机全新安装 v2。不要公开包含密钥的配置或日志。

**安装探针前**：先确认 v2 主控运行正常。使用默认端口时，在主控机执行 `curl -fsS http://127.0.0.1:9999/api/v2/version`，应返回 v2 版本信息；远程探针还需要可用的 HTTPS 反代。登录 **v2 管理中心 → 添加节点**，保存后复制该节点专属的密钥，再到旧探针机执行 `sh switch-v2.sh agent --apply`。没有安装过旧版探针的新机器用 `sh quick-install.sh agent`。

| 原版终端提示 | 中文说明 |
| --- | --- |
| `Role (master/agent)` | 安装主控输入 `master`，安装探针输入 `agent`。 |
| `Local port on 127.0.0.1 [9999]` | 主控本机监听端口，按回车使用 `9999`。只有这里填写纯数字端口。 |
| `Master HTTPS origin` | 填写完整的主控地址，例如 `https://monitor.example.com`，替换成自己的域名。只有同机探针才可用 `http://127.0.0.1:9999`。 |
| `Node key (hidden)` | 粘贴 64 个十六进制字符，终端不会显示输入内容，按回车提交。不要使用管理员密钥、旧版密钥或整条安装命令。 |
| `use an HTTPS origin, no path or credentials` | 不要只填 `9999`。地址不能包含路径、末尾斜杠、账号、密码或查询参数。若 HTTPS 使用非标准端口，可填 `https://monitor.example.com:8443`。 |
| `expected 64 hex characters` / `invalid key` | 节点密钥长度或字符不对，只能包含 `0–9`、`a–f`、`A–F`。密钥只显示一次。若确实遗失，可在 v2 后台对对应节点选择「重置密钥」，原密钥将失效。 |

**如果切换未完成**：仅备份旧程序和服务文件不代表已经卸载旧版。输入检查失败时，脚本尚未停止旧探针。先确认 `systemctl is-active snm-agent.service`，检查是否有新版服务或文件残留；不要删除数据库、密钥或备份来强行重试。上报成功后再到管理中心核对节点在线状态。

## 签名套件一键安装

先按[发布清单](release.md)从独立渠道核对套件 SHA-256，解压至受控目录，检查 `quick-install.sh` 和固定的公钥。脚本需要 OpenSSL、tar、gzip 和 cmp。把本架构归档、`.sha256`、`.sha256.sig` 放在脚本同一目录。优先使用本地文件；文件不全或校验失败立即中止，不混用远程构建。三者均不存在时才用 curl 尝试精确版本的 GitHub Release，未能取得完整签名包则中止。

```sh
sh quick-install.sh verify    # 普通用户验证，不安装
sh quick-install.sh commands  # 查看各主机命令
```

以下安装命令需要 root，服务以独立低权限账号运行。选择 `sh quick-install.sh master`（默认 `127.0.0.1:9999`，可在末尾指定其他端口） 或 `sh quick-install.sh agent https://monitor.example.com`，也可执行 `sh quick-install.sh` 交互选择。探针需在终端输入节点密钥。安装前确认旧服务已释放端口。已有同系列服务请走升级流程。

## 手动校验与解包

只在已核对外层套件、可信安装器和公钥的私有目录操作。以下以 amd64 为例，ARM64 请替换架构。**签名覆盖完整摘要行和文件名**，校验失败不要继续。

```sh
set -eu
pkg=lightning-monitor-2.0.0-rc.2-linux-amd64
openssl dgst -sha256 -verify release.pub -signature "$pkg.tar.gz.sha256.sig" "$pkg.tar.gz.sha256"
sha256sum "$pkg.tar.gz" > actual.sha256
cmp actual.sha256 "$pkg.tar.gz.sha256"
tar -xzf "$pkg.tar.gz"
cd "$pkg"
./install.sh verify
```

内部 `verify` 检查 CPU 架构、文件摘要及两程序版本，不替代外部验签。以下命令在解压后的平台包目录执行。

## 交互安装

在已校验的包目录中运行 `./install.sh setup`，输入 `master` 或 `agent`。也可直接执行 `./install.sh setup master` 或 `./install.sh setup agent`。下文非交互安装与向导二选一。

- 主控：按回车选 `127.0.0.1:9999`，或输入 1–65535 的端口（普通服务账号建议使用 1024 以上的空闲端口）。自动生成管理员密钥，只打印文件路径。端口写入 `master.env`；改端口后同步改反代和健康检查地址。
- 探针：输入主控 HTTPS 源地址，再粘贴该节点专属的 64 位十六进制密钥。终端不回显输入；请勿传管理员密钥。安装成功后从后台核实节点在线。

## 安装主控

```sh
./install.sh install master
systemctl status lightning-master --no-pager
curl -fsS http://127.0.0.1:9999/healthz
```

- 首次安装生成 `/etc/lightning/master.key`（管理员密钥，切勿分发给探针），配置保存在可选的 `/etc/lightning/master.env`，数据库在 `/var/lib/lightning-master/lightning.db`。密钥文件由 root 所有，只有对应服务组可读。不要把密钥写入命令行、日志或仓库。
- 主控只监听本机回环。给公网域名配置同机 HTTPS 反向代理，关闭 `/events` 的响应缓冲，禁止缓存后台和 API。完成后通过 HTTPS 打开 `/admin`，在安全终端中读取管理员密钥登录。新增节点后，将只显示一次的**节点密钥**安全传送至目标机的 `agent.key`（权限 `0600`）。
- 环境文件每行一条 `KEY=value`，由 root 所有，权限 `0600`。修改后 `systemctl restart lightning-master`。生产环境不要开启 `LM_LOCAL_HTTP`。

## HTTPS 反代（二选一）

在主控同机为监控站分配独立域名，替换模板中的 `monitor.example.com`，并核实上游端口。不要把整个包目录设为网站静态根目录。下列模板不会由安装脚本自动启用。

- [Nginx](../deploy/nginx.conf)：填入证书和私钥路径，在 `http` 块中包含该文件。运行 `nginx -t`，通过后再重载。模板关闭上游缓存和缓冲，允许 SSE 连续推送。
- [Caddy](../deploy/Caddyfile)：合并到现有 Caddyfile，确保域名解析和证书签发条件就绪。运行 `caddy validate --config /etc/caddy/Caddyfile --adapter caddyfile`，通过后再重载。保持 `/events` 为 `text/event-stream`。

检查 HTTPS 的 `/healthz`、`/api/v2/version` 和 `curl -N https://monitor.example.com/events`（应持续收到 `data:`，按 Ctrl+C 退出）。模板都覆盖 `X-Real-IP`；仅在代理直连客户端、主机上的其他进程也可信时按需启用 `LM_TRUST_PROXY=1`。多层代理须另行设计可信边界。公网入口自行配置频率限制，不要记录认证头、请求体、Cookie 或带敏感参数的 URL。

## 安装探针

在节点机上解压对应架构的包，再执行：

```sh
./install.sh install agent https://monitor.example.com < agent.key
systemctl status lightning-agent --no-pager
```

将示例域名换成实际 HTTPS 源地址，不含路径或尾部斜杠。同机测试也可以用 `http://127.0.0.1:9999`。脚本从标准输入读取节点密钥，将其单独保存到 `/etc/lightning/agent.key`；地址在 `/etc/lightning/agent.env`。检查管理页面的最后上报时间，不能仅凭进程存活判断密钥和网络可用。已存在账号、密钥或同名服务文件时，新装会拒绝覆盖；中断后先检查现有文件和日志，不要直接删除数据。

## 升级和回退

从 RC.2 起，未设置 `LM_LISTEN` 的主控默认监听 `127.0.0.1:9999`。升级不会覆盖已有配置。要将已安装的主控切到新端口，请先确认端口空闲，在 `/etc/lightning/master.env` 中设置 `LM_LISTEN=127.0.0.1:9999`（保留其他项），执行 `systemctl restart lightning-master`，再用 `curl -fsS http://127.0.0.1:9999/healthz` 确认返回 `ok`。同步调整反代上游、监控检查以及直接访问旧端口的同机探针；使用相同 HTTPS 域名的远程探针不用改地址。若要保持原端口，请在升级前显式设置原监听地址。

先备份密钥及环境文件。管理员密钥轮换后还要单独保管最新 `<LM_DB>.admin`；数据库快照不含这个文件。主控按实际 `LM_DB` 路径备份，示例采用默认值，快照目标必须不存在：

```sh
runuser -u lightning-master -- env LM_DB=/var/lib/lightning-master/lightning.db \
  /usr/local/bin/lightning-master backup /var/lib/lightning-master/before-upgrade.db
```

在**新包解压目录**执行下列相应命令。仅适用于数据格式与服务单元相同的 Rust 2.x 版本。升级要求服务处于运行中，不替换密钥、环境文件、数据库或 systemd 单元。

```sh
./install.sh upgrade master     # 或 upgrade agent
# 仅在需要撤销升级时执行：
./install.sh rollback master    # 或 rollback agent
```

脚本在同一文件系统准备新二进制，重启后等待 2 秒检查进程状态。失败则尝试恢复原二进制并重启。成功后保留一份 `.previous`，相同文件重复升级不会覆盖回退点。此流程不是数据库回滚或长时间健康检查；请另外检查 `/healthz`、上报和日志。若服务单元有变动，请先人工审查。脚本不支持从 1.x 就地升级。

## 保留数据卸载与重装

先备份并确认要停止的角色，以下命令以探针为例（主控换成 `master`）：

```sh
./install.sh uninstall agent
# 将来需要重新启用同一角色时，先检查本机保留的账户、配置与密钥，再执行：
./install.sh reinstall agent
```

卸载会停用服务，删除与包内定义一致的服务单元、程序及 `.previous`，保留账号、密钥、环境文件、数据库、校验文件和快照。**不等于吊销探针密钥**；永久下线请在主控轮换或删除该节点。重装不重新生成密钥，要求原服务账号、密钥和权限正确，且程序及单元不存在。若卸载提示服务单元已修改，先人工核对，脚本不会强制删除。无自动清库命令。

## 从源码打包与验证

在目标 CPU 的 Linux 主机安装 Rust、musl-tools、GNU tar、gzip 和 Python 3。于项目根目录执行（ARM64 改用 `aarch64-unknown-linux-musl`、`arm64`）：

```sh
target=x86_64-unknown-linux-musl
rustup target add "$target"
TARGET_CC=musl-gcc cargo build --locked --release --workspace --target "$target"
sh deploy/package.sh amd64 "target/$target/release" dist
sh deploy/test-install.sh dist/lightning-monitor-*-linux-amd64.tar.gz
python3 tools/bench.py "target/$target/release" --clients 4 --nodes 12 --requests 400
```

打包测试仅在临时目录运行，不会安装服务。基准脚本只测新建的本地回环实例：一个真实采样节点，其余为离线记录，分别测节点 API 与首页，预热后统计成功请求及延迟。结果包含 Python 客户端和本机开销，不代表生产容量或新旧版本的性能差异。
