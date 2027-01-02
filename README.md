# 闪电监控 · Lightning Monitor

[English](README.en.md) · [更新日志 / Changelog](CHANGELOG.md) · [部署安全检查](docs/security.md)

**2.0.0-rc.2 / Rust 2024**。原生 Master + 只读 Agent。独立的新库、新配置和 MessagePack 协议，不能与 1.x 混用。请在新目录试运行；不要用旧的数据库、安装脚本或密钥。此版本不自动发布、不自动升级。

## v2.0.0-rc.2 候选套件

主控和探针请使用同一版本。**[下载 GitHub 预发布版](https://github.com/moyuhai223/server-node-monitor/releases/tag/v2.0.0-rc.2)**（非稳定版）。 在可信渠道核对套件摘要，再解压到仅自己可写的目录。不要把未签名的 CI 构建或 1.x 当作此候选包。详见[签名验证和发布清单](docs/release.md)。

**主控默认地址：`127.0.0.1:9999`。** 升级不会改写已有的 `LM_LISTEN`。未指定地址的实例升级后会使用新端口，请同步检查反代上游、健康检查和同机探针。详见[升级和回退](docs/linux.md#升级和回退)。

## Linux 一键卸载 v1 并安装 v2

面向官方 1.x systemd 安装（amd64 / arm64）。**先独立备份数据库、配置及密钥。切换会短暂停服，旧数据保留在原处，不导入 v2。** 在各主机上用 root 进入私有空目录，下载并校验[换版脚本](https://github.com/moyuhai223/server-node-monitor/releases/download/v2.0.0-rc.2/switch-v2.sh)，校验失败不要继续：

```sh
curl -fLsS --proto '=https' --proto-redir '=https' https://github.com/moyuhai223/server-node-monitor/releases/download/v2.0.0-rc.2/switch-v2.sh -o switch-v2.sh &&
  echo '7119b7b836fabdc48c4fd0ea3c52a92f2262a5be5eac6af9e3fb31a6d395e384  switch-v2.sh' | sha256sum -c -
```

```sh
sh switch-v2.sh master --apply  # 旧主控机，默认 127.0.0.1:9999，可在末尾追加端口
sh switch-v2.sh agent --apply   # 旧探针机，按提示输入新版 HTTPS 地址和节点密钥
```

**先换主控，再装探针。** 如果提示「检测到自定义覆盖配置」，先运行 `systemctl show snm-master.service -p DropInPaths --value` 查看路径，保留旧服务和配置，不要强行卸载。详见[换版排错与输入示例](docs/linux.md#换版排错与输入示例)。

| 终端提示（含 RC.2 原版） | 应该填写什么 |
| --- | --- |
| 主控地址 `Master HTTPS origin` | 完整网址，例如 `https://monitor.example.com`。不要只填 `9999`，也不要带 `/admin` 或末尾斜杠。 |
| 节点密钥 `Node key (hidden)` | 在 v2 后台「添加节点」后复制的 64 个十六进制字符。粘贴时屏幕不显示，按回车提交。不是旧版密钥或管理员密钥。 |

每台主机只选对应角色，去掉 `--apply` 可只预览。先换主控、检查反代，再登录新后台添加节点，最后逐台换探针。主控与探针同机也需分开执行。新主控的初始管理密钥位于 `/etc/lightning/master.key`，不要给探针使用。

脚本在停服前验签并核对 SHA-256，备份旧程序与 unit 到 `/var/backups/snm-角色-1x.*`。主控通过健康及版本检查、探针上报成功后才删除对应 v1 程序及 unit。切换检查失败时尝试重启原先运行的服务，保留现场供排查。已有 v2 或自定义安装会被拒绝。离线时，从已验证的套件根目录运行随附的 `switch-v2.sh`。

## Linux 全新安装（无 v1）

在套件目录执行，支持 Linux amd64 / arm64。`verify` 不需要 root。安装时以 root 在 systemd 主机执行相应角色的一条命令，不使用提权包装器。需要 OpenSSL、tar、gzip、GNU coreutils、cmp 和 useradd。新装不会卸载 1.x，也不会覆盖现存 2.x 配置。

```sh
sh quick-install.sh verify
sh quick-install.sh master       # 主控机；默认 127.0.0.1:9999，可在末尾追加端口
sh quick-install.sh agent        # 节点机；交互输入地址和密钥
```

主控先配置同机 HTTPS 反代。创建或轮换节点后，后台自动生成带当前 HTTPS 地址的探针命令；核对地址后复制到节点机执行，按提示粘贴节点密钥。也可以用 `sh quick-install.sh commands` 查看命令。升级、回退与保留配置卸载见[运维指南](docs/linux.md)。

## 配置预检

按下文为程序传入部署时的环境，在启动命令末尾追加 `--check-config`。主控检查密钥、回环地址、数据库路径、通知与离线定位配置；探针检查密钥、主控地址、间隔、代理和线路格式。成功时打印版本及 `configuration OK`，主控还显示生效的监听地址，不建库、不监听、不上报。此检查不验证网络、端口占用、数据库可写性或节点授权。

## 卸载旧版 1.x（可选）

只在准备退役的旧主机执行。先备份数据库和配置；停掉旧主控会中断旧探针上报，建议先退役探针并在旧主控撤销密钥。**原始 `v2.0.0-beta.1` 标签不含以下脚本**，可单独复制对应脚本，无需先安装 2.x。

**Linux / systemd**：[卸载脚本](deploy/uninstall-v1.sh) 只处理旧安装器创建的 `snm-master` 和 `snm-agent`。在脚本目录以 root 身份执行：

```sh
sh uninstall-v1.sh                  # 仅预览本机两个角色
sh uninstall-v1.sh master --apply   # 仅卸载旧主控
sh uninstall-v1.sh agent --apply    # 仅卸载旧探针
sh uninstall-v1.sh all --apply      # 两者都卸载，以上三条只选一条
```

停止并禁用对应服务，移除其 unit 和 `/opt/snm-master/` 或 `/opt/snm-agent/` 下的同名可执行文件。保留 `/etc/snm-*`、数据库（默认 `/var/lib/snm-master`）、备份、其他文件、服务账号和反代配置。遇到自定义启动项、覆盖配置或路径异常请人工核对，不要强删目录。

**Windows 探针**：在管理员 PowerShell 中运行 [卸载脚本](deploy/uninstall-v1.ps1) `.\uninstall-v1.ps1` 预览，确认后执行 `.\uninstall-v1.ps1 -Apply`。仅移除匹配的 `SNM Agent` 计划任务和 `snm-agent.exe`，保留 `%ProgramData%\snm-agent\agent.env`。

脚本不迁移数据、不卸载 2.x；新主控复用端口前请核对反向代理的指向。

## 本机快速验证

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

1. 在本机打开 `http://127.0.0.1:9999/admin`，用 `master.key` 内容登录。管理密钥相当于管理员密码，不要发给探针。Windows 请用 NTFS 权限限制密钥、数据库和备份的访问。
2. 添加节点，复制**只显示一次**的节点密钥至该主机的 `agent.key`（纯文本，无 BOM）。除非确实要公开，否则取消“公开展示”。
3. 在第二个终端运行探针。本机 Linux 示例：`LM_SERVER=http://127.0.0.1:9999 LM_KEY_FILE=agent.key ./lightning-agent`。Windows 示例：

```powershell
$env:LM_SERVER = 'http://127.0.0.1:9999'
$env:LM_KEY_FILE = (Resolve-Path .\agent.key).Path
.\lightning-agent.exe --once
.\lightning-agent.exe
```

4. 访问 `/` 检查在线状态、指标和历史趋势。`--once` 仅发送一次；`--sample` 不联网，输出本机指标及地址，请勿公开原始输出。后台修改配置、轮换密钥、删除节点都需当前会话的 CSRF 令牌。轮换后要更新探针并重新启动。

### 验收清单

在主控所在机器访问以下地址，使用默认端口时应得到：

| 检查项 | 预期结果 |
| --- | --- |
| `http://127.0.0.1:9999/healthz` | `ok` |
| `http://127.0.0.1:9999/api/v2/version` | `{"version":"2.0.0-rc.2"}` |
| `/admin` | 持续运行探针后，节点在线，上报时间刷新 |
| `/` | 将节点设为私有后，未登录窗口看不到该节点，后台仍可见 |

## 原生部署

**Linux amd64 / arm64：** [离线安装、升级、回退及保留数据卸载](docs/linux.md)。先核对归档来源和 SHA-256，解包后执行 `./install.sh verify`，再运行 `./install.sh setup` 选择主控或探针。远程使用请先配置 [Nginx](deploy/nginx.conf) 或 [Caddy](deploy/Caddyfile)。下面的手工部署与安装脚本二选一。

- Master 只监听回环地址，默认 `127.0.0.1:9999`。远程使用时配置同机 TLS 反向代理，关闭 `/events` 的响应缓冲，允许长连接。不要缓存后台、密钥页或公开接口。生产环境不要设置 `LM_LOCAL_HTTP=1`；默认管理 Cookie 仅限 HTTPS。建议在反向代理对 `/login` 和 `/api/v2/report` 额外限速。
- Linux 服务样例在源码的 `deploy/systemd/`（Linux 二进制包中为根目录）。分别创建无登录的 `lightning-master`、`lightning-agent` 同名用户和组，将各自二进制放在 `/usr/local/bin/`。配置 `/etc/lightning/master.key`、`/etc/lightning/agent.key`，文件只允许对应账号读取。`/etc/lightning/agent.env` 至少写入 `LM_SERVER=https://你的站点`。按需要把对应 unit 安装到 `/etc/systemd/system/`，执行 `systemctl daemon-reload` 和 `systemctl enable --now lightning-master` 或 `systemctl enable --now lightning-agent`。不要让探针获得管理密钥。
- Windows 使用两个独立的低权限账户，可通过任务计划程序在开机时启动，设置绝对路径。数据库和密钥放在用户专用目录。当前未提供 Windows 服务包装器。

| 变量 | 说明 |
|---|---|
| `LM_ADMIN_FILE` / `LM_ADMIN_KEY` | 管理入口密钥文件优先；用 `lightning-master keygen` 生成 32 字节随机值的十六进制文本。启动仍需此配置；在后台轮换后以数据库旁的 `.admin` 校验文件为准。 |
| `LM_LISTEN` / `LM_DB` | 监听地址和数据库路径，默认 `127.0.0.1:9999`、`data/lightning.db`。单实例独占。 |
| `LM_TRUST_PROXY` | 默认关闭。仅当可信本机反代每次都覆盖 `X-Real-IP` 时设为 `1`。用于后台源地址及可选离线定位，不参与鉴权。 |
| `LM_GEOIP_DB` | 可选，主控读取的 GeoLite2-City 或 GeoIP2-City `.mmdb` 绝对路径；不配置时仍可手动标点。 |
| `LM_WEBHOOK` | 可选 HTTPS 地址，POST JSON `id` 和 `text`。终端按事件编号去重。 |
| `LM_TG_TOKEN` / `LM_TG_CHAT` | 可选，需同时配置。凭据只通过本机服务环境传入，不由页面或探针下发。 |
| `LM_SERVER` | Agent 的 Master 源地址，不带子路径。只允许 HTTPS 或字面量回环 HTTP。 |
| `LM_KEY_FILE` / `LM_AGENT_KEY` | 节点密钥，文件优先。不要把密钥放在命令行。 |
| `LM_INTERVAL` / `LM_INTERFACE` | 1–15 秒，默认 2 秒。默认累计非回环接口；多网卡、桥接或虚拟网卡应显式选择单个计费网卡。 |
| `LM_PROXY` / `LM_TCP_TARGET` | 可选代理、单个授权的 TCP 健康检查目标 `host:port`，仅由探针本机配置。检查每十轮一次，2 秒超时。 |
| `LM_ROUTES` | 可选，探针本机的线路数组，最多 8 条，整段 JSON 不超过 4096 字节。 |

## 系统管理与运维

登录后打开 `/admin/system`：

- **运行概览**：查看主控运行时间、节点数量、数据库分配空间（不含 WAL）和待投递通知。公开站点可分别设置中英文名称，留空恢复默认。页脚仍链接 Lightning Monitor 项目。
- **节点管理**：可以按组筛选，一次选择至多 200 个节点设置分组、排序值或维护状态。同一批操作一起成功或一起撤销。排序值小的在前，同值按节点编号排列；分组名称仅后台可见。Agent 版本来自心跳，只与本机 Master 版本比较，不访问外部更新服务。JSON 清单包含私有节点，不含密钥、地址字段、原始上报、服务商或备注，仍请妥善保管。
- **操作审计**：查看最近 80 条记录。审计默认保留 90 天（可选 30–365 天）；资源、线路历史及事件默认保留 30 天（可选 7–365 天）。每小时自动清理，也可确认后立即清理。仍等待投递的事件会保留。图表仍只提供 1、7、30 天窗口；可用性和日流量分别保留 30 个 UTC 自然日和 12 个自然月。
- **管理密钥**：用 `lightning-master keygen` 生成并安全保存新密钥，输入当前密钥并两次输入新的 64 位十六进制密钥。成功后所有管理会话立即失效，需重新登录。轮换不会改写 `LM_ADMIN_FILE`，也不影响探针密钥。请另行保管最新的 `<LM_DB>.admin`，它不能代替登录密钥。

手动和自动备份共用 `<LM_DB>.backups/`，至少间隔 60 秒。自动备份默认关闭；开启后，在当日 UTC 尚无成功备份时执行。新副本通过完整性校验并登记后，才会按保留份数（默认 7，范围 1–30）清除超限的托管副本。后台不提供数据库下载；请另外制作受保护的异机副本。

## 流量与可用性

登录后打开 **管理中心 → 运营分析**，在近 30 个自然日的流量排行中选择节点，查看每日下载与上传、最近 12 个自然月的收发明细，以及本期已用、剩余和预计耗尽时间。排行包含私有节点，仅管理员可见。日期和账期均按 UTC 计算，刷新页面更新。

- **账期**：编辑节点，在「账期起始日」填写 1–28，「流量上限」填写 GiB，0 表示不限。修改起始日后按现有日统计立即重算，影响流量告警。双向流量相加，跨日增量记在上报当天；首次心跳只建立基线。它不等同于服务商的计费清单。
- **预测**：根据本期首次记录以来的日均用量估算。未满 24 小时、没有流量或节点离线时不外推；若预计到重置仍有额度，则显示「本期预计够用」。
- **节点详情**：公开节点可查看 7 日和 30 日在线率、每日状态、离线次数和时长，不显示排行、额度或账单。在线率只统计有效观测秒数，维护、主控观测中断和首次心跳前的空白不进分母。无有效样本显示「—」。反映的是探针心跳，不代表业务端口一定可用。
- **历史趋势**：1、7、30 天分别按分钟、小时、天汇总。CPU、内存显示各时段平均值和峰值，网络显示双向平均速率与累计流量。相邻时段之间缺数据会断线。长时间断报后收到的流量增量可能形成尖峰。

## 告警与通知中心

在 **管理中心 → 通知中心** 打开 `/admin/notifications`。不配置外部渠道也会记录本地事件；只有管理员可访问。所有时间为 **UTC**。

1. **通知概览**：查看当前告警、最近 60 条恢复记录、触发与恢复时间及持续时长。页面刷新时更新。管理中心底部保留最近的事件流水。
2. **配置渠道**：在主控服务环境中设置 `LM_WEBHOOK`（完整 HTTPS URL），或同时设置 `LM_TG_TOKEN` 与 `LM_TG_CHAT`。Linux 使用只允许管理员写入的 `/etc/lightning/master.env`，Windows 为运行主控的低权限账户设置环境变量，重启主控生效。勿将这些值放入探针、前端或代码仓库。页面只控制启用、暂停和测试，不能修改目标或读取凭据。首次配置默认启用；暂停状态保存在数据库。启用前请确认接收端有权查看节点名称及告警内容。
3. **节点规则**：按节点选择接收渠道，修改阈值后保存。两项渠道均取消时仅记录本地事件。离线告警延时不改变看板的 30 秒在线状态判定。CPU 使用率与节点编辑页共用同一配置。没有额度或到期日时，对应告警不生效。
4. **静默时段**：例如 `23:00` 到 `06:00`，每天跨午夜生效，含起点、不含终点，两项留空关闭。静默只过滤外发，不停止检测；静默中的事件不会在结束后补发。维护模式则跳过该节点告警判断。
5. **测试与投递记录**：点击「发送测试」会向所选渠道发送固定测试消息，每个渠道 60 秒内最多一次，独立于节点静默。入队不表示送达。查看「投递记录」并刷新，HTTP 2xx 代表接收端接受，不代表用户已读。首次、第二次失败后分别等待至少 10 秒、60 秒，最多 3 次；重试前再次检查当前渠道、节点与静默状态。暂停不能撤回已发出的请求。接收端需按事件编号去重。

| 节点告警条件 | 默认 | 设置范围 |
|---|---|---|
| 离线超过 | 30 秒 | 30–3600 秒 |
| CPU 达到 / 持续 | 90% / 60 秒 | 1–100% / 10–3600 秒 |
| 本期流量达到 | 80% | 1–100% |
| 到期前提醒 | 7 天 | 0–90 天 |
| 线路延迟 / 抖动达到 | 300 / 100 ms | 各 1–3000 ms |

## 多线路网络质量

只检测自己管理或已获授权的端点。下面的配置用于主控和探针在同一台机器时自检，不代表公网质量。将这一行写入 Linux 的 `/etc/lightning/agent.env` 后重启 `lightning-agent`；在 PowerShell 中给变量名加 `$env:` 前缀，再启动探针。`--once` 会等待一轮检测并上报。

```ini
LM_ROUTES='[{"label":"本机回环","kind":"icmp","target":"127.0.0.1"},{"label":"本机主控","kind":"tcp","target":"127.0.0.1:9999"}]'
```

- 打开节点详情，选择 **1 天、7 天或 30 天**，展开线路查看延迟、抖动及失败趋势。详情页刷新时更新。每轮并行各试一次，结束后等待 30 秒，独立于系统心跳。`LM_PROXY` 只代理上报，不代理线路检测。
- `icmp` 测量往返延迟和未应答比例，目标为单个 IPv4 / IPv6 地址。丢包率只表示 ICMP 未应答，目标也可能限制回包。使用系统 `ping`，缺失、权限受限或无法识别结果时显示「无法检测」，不计为丢包。请保留低权限服务配置；环境不支持时可改用 TCP。
- `tcp` 测量连接耗时和连接失败率，目标为 `IP:端口`，IPv6 如 `[::1]:9999`，不发送业务数据。拒绝连接或超时不等于丢包。两种模式的响应超时均为 2 秒。
- 默认连续 3 次未应答、连接失败、延迟 ≥ 300 ms 或相邻成功读数间抖动 ≥ 100 ms（可混合）触发告警，连续 3 次正常后恢复。事件在管理中心查看；可选用已有的 Webhook 或 Telegram 渠道。
- **公开节点会显示线路别名和统计数据。** `label` 必须唯一，限 1–24 个字母、数字、汉字、空格、`-` 或 `_`（最多 64 字节），不要填敏感信息。线路目标不随线路数据上报，主控不能下发目标。
- **清理规则**：主控按节点、别名和协议区分线路。收到完整配置后，已移除、改名或切换协议的旧线路历史和告警状态会被清除，既有事件仍按保留策略保存。更换目标时请换别名。设为 `[]` 或移除变量并重启探针会清空该节点所有线路；重要数据请先备份。

## 世界地图和离线定位

进入 **管理中心 → 管理 → 编辑配置 → 地图位置**。默认不展示，包括此前已创建的节点。只有勾选「公开展示」且有可用坐标的节点才会上图；没有可展示的节点时整块地图隐藏。地图和卡片共用搜索与状态筛选，点击标记或旁边的节点可看详情。

- **手动指定**：无需数据库或代理。输入纬度（−90 至 90，北正）、经度（−180 至 180，东正），如 `35.7`、`139.7`。保存和展示取到 0.1°，请勿输入机房或住址的精确坐标。手动模式完全替代自动定位。
- **离线 GeoIP**：使用最新成功上报的出口 IP，而非探针网卡列表。地区栏留空时才尝试自动填写地名。受 NAT、出口代理和库覆盖范围影响，标记不代表服务器真实物理位置。地址不可用或查不到时不标点，不回退到旧坐标。
- **不在地图展示**：移除公开坐标和自动地名，不会隐藏管理员填写的「公开地区」。若要隐藏全部信息，取消「公开展示」。已被访问者看到或保存的数据无法撤回。

启用自动定位时，自备有权使用的 [MaxMind City 数据库](https://dev.maxmind.com/geoip/geolite2-free-geolocation-data/)，主控账户需有读取权限。程序不下载、分发或更新数据库，不向第三方查询节点地址。只在**同机、可信且逐请求覆盖 `X-Real-IP`** 的 TLS 反代后开启信任，例如 Nginx 直面客户端时 `proxy_set_header X-Real-IP $remote_addr;`。不能保证来源可信或主机上有不可信本地用户时，改用手动模式。

Linux 在 `/etc/lightning/master.env` 写入以下配置并重启 `lightning-master`（Windows 设置对应环境变量并替换为绝对路径）：

```ini
LM_GEOIP_DB=/etc/lightning/GeoLite2-City.mmdb
LM_TRUST_PROXY=1
```

主控启动时一次性读取并验证数据库；显式配置无效文件将拒绝启动。更新文件后重启；移除 `LM_GEOIP_DB` 并重启可停用自动定位。数据库不属于 SQLite 备份，请单独管理。底图来自 [Natural Earth](https://www.naturalearthdata.com/) 1:110m 陆地轮廓，不请求在线瓦片。

## 数据与恢复

在与服务相同的 `LM_DB` 设置下运行 `lightning-master backup snapshot.db`。备份会做 SQLite 完整性检查，目标必须不存在。恢复前停服，指定**全新路径**：`LM_DB=restored.db lightning-master restore snapshot.db`。恢复副本不继承旧备份目录的索引。

**如果轮换过管理员密钥，在启动恢复副本前**，请将单独保存的最新 `<原 LM_DB>.admin` 复制为 `restored.db.admin`（仅主控服务账号可读写），即使恢复的是轮换前的旧快照也要执行。不要回退校验文件。已记录轮换的数据库缺少该文件时会拒绝启动。确认路径和权限后再修改服务的 `LM_DB` 并重启。保留原文件，回退只需停服并切回原路径。备份包含节点密钥摘要、地址、财务数据、告警规则、事件与投递队列，不包含管理员密钥和通知凭据，请分开保管。

## 本机性能与恢复验证

编译后回到仓库根目录执行 `python tools/workload.py target/release --nodes 256 --clients 8 --rounds 3 --reads 200`。只需 Python 3 标准库，不接受远端 URL。它启动仅绑定回环的临时主控，以合成心跳验证 SQLite 样本数、双向流量和 `quick_check`，再分别测节点 JSON、单节点详情、历史和首页。不要在生产主机上运行。节点范围 1–1024，并发上限 16。

每个节点首条心跳仅建立基线。上报速率不含轮次等待，读测试不含预热，P95/P99 以毫秒计。读取在集中写入结束后测量，包含同秒快照命中；不能将该速率视为持续混合负载容量。比较版本时保持参数、机器、构建选项一致，多轮交替取中位数。`tools/bench.py` 仍可用于仅一台真实探针上报的简单读测试。

首页、公开列表和实时推送共用公开快照。数据变更会使快照失效，管理页不缓存。浏览器断线后按服务端建议的 3 秒间隔重连；Agent 上报失败时独立退避，恢复后上报最新状态，不补造离线期间的样本。

## 开发

```sh
cargo fmt --all -- --check
cargo clippy --locked --workspace --all-targets -- -D warnings
cargo test --locked --workspace
cargo audit --deny warnings  # 需安装 cargo-audit
```

[架构、协议与已知边界](docs/architecture.md) · [MIT 许可证](LICENSE)
