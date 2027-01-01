# 闪电监控 · Lightning Monitor

**2.0.0-alpha.1 / Rust 2024**。原生 Master + 只读 Agent。独立的新库、新配置和 MessagePack 协议，不能与 1.x 混用。请在新目录试运行；不要用旧的数据库、安装脚本或密钥。此版本不自动发布、不自动升级。

## 快速验证

使用当前 stable Rust、系统链接器和 C 编译器（SQLite 随包静态编译）。Linux 需安装构建工具；Windows 建议 Rust MSVC 和 Visual Studio C++ Build Tools。无需独立前端构建。已下载二进制包的用户直接从相应目录运行，跳过编译。

```sh
cargo build --locked --release --workspace
cd target/release
```

Linux 本机初次启动（只在**新目录**生成一次密钥；保管好文件）：

```sh
umask 077
[ -f master.key ] || ./lightning-master keygen > master.key
LM_ADMIN_FILE=master.key LM_LOCAL_HTTP=1 ./lightning-master
```

Windows PowerShell 本机初次启动：

```powershell
if (!(Test-Path -LiteralPath .\master.key)) {
    .\lightning-master.exe keygen | Set-Content -Encoding ascii .\master.key
}
$env:LM_ADMIN_FILE = (Resolve-Path .\master.key).Path
$env:LM_LOCAL_HTTP = '1'
.\lightning-master.exe
```

1. 在本机打开 `http://127.0.0.1:5080/admin`，用 `master.key` 内容登录。管理密钥相当于管理员密码，不要发给探针。Windows 请用 NTFS 权限限制密钥、数据库和备份的访问。
2. 添加节点，复制**只显示一次**的节点密钥至该主机的 `agent.key`（纯文本，无 BOM）。除非确实要公开，否则取消“大屏公开”。
3. 在第二个终端运行探针。本机 Linux 示例：`LM_SERVER=http://127.0.0.1:5080 LM_KEY_FILE=agent.key ./lightning-agent`。Windows 示例：

```powershell
$env:LM_SERVER = 'http://127.0.0.1:5080'
$env:LM_KEY_FILE = (Resolve-Path .\agent.key).Path
.\lightning-agent.exe --once
.\lightning-agent.exe
```

4. 访问 `/` 检查在线状态、指标和历史趋势。`--once` 仅发送一次；`--sample` 不联网，输出本机指标及地址，请勿公开原始输出。后台修改配置、轮换密钥、删除节点都需当前会话的 CSRF 令牌。轮换后要更新探针并重新启动。

## 原生部署

**Linux amd64 / arm64：** [离线安装、升级与回退](docs/linux.md)。下载对应架构的包后，先核对散列并执行 `./install.sh verify`。下面的手工部署与安装脚本二选一。

- Master 只监听回环地址，默认 `127.0.0.1:5080`。远程使用时配置同机 TLS 反向代理，关闭 `/events` 的响应缓冲，允许长连接。不要缓存后台、密钥页或公开接口。生产环境不要设置 `LM_LOCAL_HTTP=1`；默认管理 Cookie 仅限 HTTPS。建议在反向代理对 `/login` 和 `/api/v2/report` 额外限速。
- Linux 服务样例在 [deploy/systemd](deploy/systemd)。分别创建无登录的 `lightning-master`、`lightning-agent` 同名用户和组，将各自二进制放在 `/usr/local/bin/`。配置 `/etc/lightning/master.key`、`/etc/lightning/agent.key`，文件只允许对应账号读取。`/etc/lightning/agent.env` 至少写入 `LM_SERVER=https://你的站点`。按需要把对应 unit 安装到 `/etc/systemd/system/`，执行 `systemctl daemon-reload` 和 `systemctl enable --now lightning-master` 或 `systemctl enable --now lightning-agent`。不要让探针获得管理密钥。
- Windows 使用两个独立的低权限账户，可通过任务计划程序在开机时启动，设置绝对路径。数据库和密钥放在用户专用目录。当前未提供 Windows 服务包装器。

| 变量 | 说明 |
|---|---|
| `LM_ADMIN_FILE` / `LM_ADMIN_KEY` | 管理入口密钥文件优先；用 `lightning-master keygen` 生成 32 字节随机值的十六进制文本。更换管理密钥后重启，旧会话失效。 |
| `LM_LISTEN` / `LM_DB` | 监听地址和数据库路径，默认 `127.0.0.1:5080`、`data/lightning.db`。单实例独占。 |
| `LM_TRUST_PROXY` | 默认关闭。仅当可信本机反代每次都覆盖 `X-Real-IP` 时设为 `1`。仅用于后台源地址展示，不参与鉴权。 |
| `LM_WEBHOOK` | 可选 HTTPS 地址，POST JSON `id` 和 `text`。终端按事件编号去重。 |
| `LM_TG_TOKEN` / `LM_TG_CHAT` | 可选，需同时配置。凭据只通过本机服务环境传入，不由页面或探针下发。 |
| `LM_SERVER` | Agent 的 Master 源地址，不带子路径。只允许 HTTPS 或字面量回环 HTTP。 |
| `LM_KEY_FILE` / `LM_AGENT_KEY` | 节点密钥，文件优先。不要把密钥放在命令行。 |
| `LM_INTERVAL` / `LM_INTERFACE` | 1–15 秒，默认 2 秒。默认累计非回环接口；多网卡、桥接或虚拟网卡应显式选择单个计费网卡。 |
| `LM_PROXY` / `LM_TCP_TARGET` | 可选代理、单个授权的 TCP 健康检查目标 `host:port`，仅由探针本机配置。检查每十轮一次，2 秒超时。 |

## 数据与恢复

在与服务相同的 `LM_DB` 设置下运行 `lightning-master backup snapshot.db`。备份会做 SQLite 完整性检查，目标必须不存在。恢复前停服，指定**全新路径**：`LM_DB=restored.db lightning-master restore snapshot.db`；确认成功后修改服务的 `LM_DB` 并重启。保留原文件，回退只需停服并切回原路径。备份包含节点密钥摘要、地址和财务数据，不包含管理员密钥和通知凭据，请分开保管。

## 开发

```sh
cargo fmt --all -- --check
cargo clippy --locked --workspace --all-targets -- -D warnings
cargo test --locked --workspace
```

[架构、协议与已知边界](docs/architecture.md) · [MIT 许可证](LICENSE)
