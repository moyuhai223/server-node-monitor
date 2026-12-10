# 延时探测与 Panorama 主题

## 使用

1. 更新 Master、Web SDK 与需要探测的 Agent。现有性能协议不变，旧 Agent 可继续监控，但不会执行探测。
2. 后台 **系统设置 → 延时探测 → 新增目标**，填写公开线路名称、目标 IP/域名、ICMP/TCP、TCP 端口、间隔及超时，保存。所有已启用节点自动参与，后续新增节点也自动加入，无需手动选择。旧目标保留原分配，打开此页面并保存后会统一切换为全部节点。
3. 后台 **系统设置 → 大屏主题 → Panorama 全景 → 启用**。主题也可在 `/themes/panorama/` 预览。

目标必须由管理员选择实际需要测量的地址。没有内置运营商地址，避免把任意公共 DNS 的网络路径标成某个运营商。支持 IPv4、IPv6、域名；域名优先使用解析到的 IPv4，想固定 IPv6 可直接填 IPv6 地址。

Agent 通常在 30 秒内获取配置；正在进行的批次可能使其延后（最多 16 个目标、4 并发、每次最多 10 秒）。禁止任意命令、脚本和外部 ping 程序。测量始终走节点直连网络，`--proxy` 仅控制与 Master 的连接。

## 指标含义

- ICMP：系统提供的 Echo RTT，毫秒精度；回环可能确实为 0 ms。丢包率为窗口内失败/超时占有效尝试比例，DNS/网络错误也算失败。
- TCP：DNS 解析后的 TCP 建连时间，展示到 0.1 ms，不包括 HTTP、TLS 或业务处理时间。统计名称为“失败率”，不是 IP 丢包率。
- 最近 60 次结果缓存在 Master 内存，首连/重连快照带回缓存；重启 Master 后重新积累。公开看板仍只使用这个实时窗口。后台另存最近 30 天的小时统计，探测告警默认关闭。
- 未测量、节点离线、数据过期、超时、错误、不支持分别显示。失败点断开折线并用红点标记；不支持不计入失败率分母。统计基于最近有效尝试，不把节点未上报期间当作成功或失败。

## Linux ICMP 权限

Linux 一键安装脚本会在 systemd 可授予权限时，将 `CAP_NET_RAW` 仅授予 `snm-agent.service`。新装后可以直接使用 ICMP；已有节点用新版安装脚本重新执行一次即可，无需卸载。使用后台生成的一键命令时，先更新 Master（模板内嵌在 Master 中）；只切换线路或只更新 Agent 二进制不会更新服务权限。

Agent 仍使用 `snm-agent` 非 root 用户和 `NoNewPrivileges=true`，不会对二进制执行 `setcap` 或修改系统全局参数。若容器或宿主不允许授予 `CAP_NET_RAW`，安装时会提示并保留 TCP 和性能监控；不需要开启特权容器。目标屏蔽 ICMP 仍可能超时，不代表安装失败。

可在节点上运行 `systemctl show snm-agent -p CapabilityBoundingSet -p AmbientCapabilities` 核对，启用时两项都应含 `cap_net_raw`。如需保持仅 TCP，可在管理员自定义的 systemd drop-in 中将这两项置空，执行 `systemctl daemon-reload` 后重启服务。安装脚本只更新主 unit，不改管理员的 drop-in。

## 协议与管理接口

- `GET /api/settings/probes`：管理员获取私有目标、节点及当前结果。
- `PUT /api/settings/probes`：管理员整体保存目标数组；最多 16 个，间隔 10–3600 秒，超时 200–10000 ms。界面保存 `allNodes: true`、`nodeIds: []`，动态覆盖所有已启用节点，无需维护节点 ID 列表。旧客户端仍可使用 `allNodes: false`（缺省值）和 1–512 个有效且不重复的 `nodeIds`。仅改变节点数量不会重置已有探测结果。
- Agent `getProbes`：注册后获取仅分配给本节点的 `ProbeConfigDto`；Agent `probe`：独立上报 `ProbeResultDto`。数组型 DTO 使用 AOT 静态 formatter，与现有 9 字段心跳分离。
- 配置含服务端生成的修订标识；目标修改后旧结果被拒绝。结果校验节点归属、当前注册连接、修订、数值范围和上报频率。
- Public Hub 新协议：首连、重连和配置快照带回最近最多 60 点。平时只发 `probeDelta {id,updates:[{id,stream,end,points:[{ts,state,us}]}]}`，每项仅含一条变化线路的新增后缀；首点序号 = end − points.length + 1。stream 是节点进程内的公开窗口编号，与私有配置修订无关。
- SDK 对重叠序号去重，发生缺口或窗口切换时调用 `GetProbeWindow(nodeId,targetId)`，仅补取当前可见线路。主题仍读取 `node.probes` 和监听 SDK 的 `probes(state,nodeId)`。Master 与 SDK 应一起更新；不再发送旧格式的 Hub 事件，不迁移或清除数据库数据。
- `state`：0 成功，1 超时，2 错误，3 不支持；失败时 `us=-1`。公开 DTO 不含目标地址、修订标识或私密资产字段。
- 配置复用 SQLite Settings；通用设置接口不能绕过专用验证修改该内部配置。

## 探测告警

在 **系统设置 → 告警阈值** 开启并保存。每条线路单独计数，只使用启用后新收到的有效采样：连续 3 次超时或错误触发，连续 2 次成功恢复。不支持、超过 3 个探测间隔未上报、维护窗口或 Master 重启会中断未完成的计数；没有数据不会触发故障或恢复。修改目标或关闭规则会静默结束旧事件。历史统计不参与判定。通知沿用 Telegram/Webhook 渠道、冷却及维护静默；指定规则的渠道可勾选“探测失败”。

## 后台历史

进入 **系统设置 → 延时探测 → 探测历史**，选择节点及 24 小时、7 天或 30 天。管理员 API：`GET /api/settings/probes/history/{nodeId}?days=7&page=1`，按最近 UTC 整小时倒序，每页最多 50 行，返回 `hasMore`。没有采样的小时不生成行，不补零。当前未满的一小时包含在范围内。公开 Hub 不提供此接口。

仅从安装此版后成功通过服务端校验的新采样开始统计，不扫描旧实时窗口。每个节点、线路修订和小时单独汇总。成功（含 0ms）、超时、错误、不支持分别计数；平均延迟只取成功样本，失败率为（超时 + 错误）/（成功 + 超时 + 错误），无有效分母时显示“—”。停用、删除或更改目标不改写已有统计；删除节点时级联清除。

采样不逐条写盘。每分钟同现有指标一起事务提交，写入失败会在进程内重试；正常停机尝试最终刷新。异常终止会丢失尚未提交的增量，已提交数据重启后保留。保留包括本小时在内的最近 720 个 UTC 小时桶，读取即时限制范围，后台每小时清理过期桶。

## 主题分发

`web/themes/panorama` 随 Master 构建自动打包。独立 ZIP 分发时应使用未与服务器内置主题冲突的 ID（同时修改 `theme.json` 和 `theme.js` 的客户端主题 ID）；内置主题通过更新 Master/web 资源升级。

主题参数支持 `{ "accent": "#526be8" }`。卡片/列表和深浅色选择保存在浏览器本地。主题布局参考 [Komari 官方前端](https://github.com/komari-monitor/komari-web)，使用本项目原生 HTML/CSS/JS 独立实现。

验证命令：`dotnet test ServerNodeMonitor.slnx -c Release`、`node --test scripts/probes.test.mjs`、`cd web/admin && npm ci && npm run build`。
