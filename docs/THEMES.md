# 大屏主题开发指南(THEMES)

> 默认仅启用内置主题。上传和加载用户主题前请按[加固版部署指南](HARDENING.md)配置独立管理域名。

公开大屏(访客界面)与 Master 完全解耦:**主题只负责渲染**,数据、连接、重连、历史缓冲全部由 Master 提供的 **主题 SDK**(`/vendor/snm-client.js`)处理。任何人都可以用纯 HTML/CSS/JS 写一个主题,打成 zip 在后台 **系统设置 → 大屏主题** 上传并一键切换。

## 1. 目录与请求路径

```
web/sdk/            SDK 源码(snm-client.js)+ SignalR 浏览器包;构建后位于 Master 的 /vendor/
web/themes/<id>/    内置主题(default、minimal),构建后位于 wwwroot/themes/<id>/
<DataDir>/themes/<id>/   用户上传的主题(默认 /var/lib/snm-master/themes)
```

| 路径 | 内容 |
|---|---|
| `/` | **当前启用**主题的入口(设置 `site.theme`,默认 `default`) |
| `/<file>` | 当前主题目录内的文件(`style.css`、`theme.js`、图片…) |
| `/themes/<id>/` | 任意已安装主题(预览用;后台"预览"按钮打开的就是它) |
| `/vendor/snm-client.js`、`/vendor/signalr.min.js`、`/vendor/signalr-protocol-msgpack.min.js` | 共享 SDK,**始终用绝对路径引用** |

主题内部的资源用**相对路径**(`href="style.css"`)。在 `/` 上 Master 会给入口页注入 `<base href="/themes/<id>/">`,所以相对资源始终从各自主题的 URL 加载(不同主题不会互相污染浏览器缓存,切换主题只需 reload);自己的 `index.html` 里不要写 `<base>`。禁止访问 `..`,只允许常见静态文件扩展名(html/css/js/json/svg/png/jpg/webp/ico/woff/woff2/ttf/mp4/webm/wasm 等)。

## 2. 主题包结构

```
my-theme/
  theme.json      清单(必需)
  index.html      入口(必需,名字可在清单里改)
  theme.js / style.css / ...   任意
  preview.svg|png 后台卡片预览图(可选)
```

`theme.json`:

```json
{
  "id": "my-theme",          // 2–32 位小写字母/数字/短横线,稳定的升级标识；与内置同名时覆盖内置版
  "name": "我的主题",
  "version": "1.0.0",
  "author": "you",
  "description": "一句话说明",
  "homepage": "https://...",
  "entry": "index.html",     // 主题目录内的 .html
  "preview": "preview.svg",  // 可选
  "sdk": 1                   // 需要的 SDK 版本;高于 Master 支持的版本会被拒绝
}
```

新主题直接放在本仓库 `web/themes/<id>/` 下,构建时作为内置主题随 Master 一起发布。脚手架:`scripts/new-theme.sh my-theme "我的主题"`(从内置 `minimal` 复制出一个可直接运行的主题到 `web/themes/my-theme`,含 README)。

打包:`scripts/pack-theme.sh web/themes/my-theme` → `snm-theme-my-theme-1.0.0.zip`(清单可以在 zip 根或单层子目录内;非白名单扩展名会被跳过/拒绝;解压后 ≤ 20 MB,可用 `Snm:Themes:MaxUploadBytes` 调整)。

## 3. 最小主题

```html
<!DOCTYPE html>
<html lang="zh-CN"><head><meta charset="utf-8"><title>闪电监控</title><link rel="stylesheet" href="style.css"></head>
<body>
  <h1 id="title"></h1><ul id="list"></ul>
  <script src="/vendor/signalr.min.js"></script>
  <script src="/vendor/signalr-protocol-msgpack.min.js"></script>
  <script type="module">
    import { createClient, fmt } from '/vendor/snm-client.js'
    const client = createClient({ theme: 'my-theme' })
    const render = (state) => {
      document.getElementById('title').textContent = state.site.title
      document.getElementById('list').innerHTML = state.nodes.map(n =>
        `<li>${fmt.flag(n.cc)} ${n.name} — ${n.live.online ? '在线' : '离线'} · CPU ${fmt.percent(n.live.cpu)} · ↓${fmt.bps(n.live.rx)}</li>`).join('')
    }
    client.on('snapshot', render); client.on('nodes', render); client.on('update', render)
    client.start()
  </script>
</body></html>
```

`web/themes/minimal/` 是一份完整的参考实现(约 80 行 JS)。

## 4. SDK API(`/vendor/snm-client.js`,SDK 1)

```js
import { createClient, fmt, drawSparkline, STATUS, SDK_VERSION } from '/vendor/snm-client.js'
// 也可通过全局 window.SNM 访问(非 module 脚本)
const client = createClient({
  theme: 'my-theme',    // 传入自己的 id:管理员切换到其他主题时页面自动 reload
  autoReload: true,
  historyPoints: 60,    // 每节点保留的实时点数
  hubUrl: '/hubs/public',
})
```

### 事件

| 事件 | 参数 | 时机 |
|---|---|---|
| `snapshot` | `(state)` | 连接建立/重连后的全量数据;站点设置变化时也会重发 |
| `update` | `(state, changedIds)` | 每 ~2 秒一次,只含有变化的节点 id |
| `nodes` | `(state)` | 节点增删改(名称、国家、顺序、规格、限额) |
| `site` | `(site, state)` | 站点信息(标题、副标题、显示开关、主题参数)变化 |
| `connection` | `({ status, error }, state)` | `connecting / connected / reconnecting / disconnected` |
| `tick` | `(now, state)` | 每秒(用于"x 秒前"之类的文字);`tick:false` 可关闭 |

`client.start()` / `client.stop()` / `client.refresh()`(主动拉一次快照)/ `client.state`。

### `state`

```ts
state.site   = { title, subtitle, version, showSpecs, showTraffic, offlineSec, theme, options }   // options = 后台"主题参数"JSON
state.nodes  = Node[]            // 已按 order, id 排序
state.byId   = Map<id, Node>
state.connection, state.lastUpdate, state.serverTs, state.sdkVersion

Node = { id, name, cc, os, osIcon, order, cores, memMb, diskMb, tLimit, live, hist }
live = { status, online, offline, unknown,
         cpu, mem, disk (千分比 0–1000), cpuPct, memPct, diskPct (0–100),
         rx, tx (B/s), up (秒), tUsed (字节), trafficPct (0–100 或 null), ts (最后上报 Unix ms) }
hist = { ts[], cpu[], mem[], rx[], tx[] }   // 最近 60 点(在线时每 2 秒一点)
```

`node.os` 是可选的公开系统短标签（例如 `Debian 12` 或 `Windows Server 2022`）。关闭 `showSpecs` 或未识别时为 `""`，旧 SDK 可能没有这个字段。`node.osIcon` 是用于本地图标的可选标识（例如 `debian`）；与 `os` 一同隐藏，不是 URL。不要从主机名或管理 API 推断系统。

**这是访客可见的全部数据**:没有 IP、主机名、备注、财务、密钥。主题不能也不需要调用 `/api/*`。

### 工具

`fmt.bytes / mb / bps / bits / duration / ago / percent / flag / country / clock`;`drawSparkline(canvas, hist, { dark, cpuColor, rxColor, txColor, points })` 画 CPU 面积 + 上下行折线。

### 主题参数

后台 **大屏主题 → 主题参数** 是一段自由 JSON(设置 `site.themeOptions`),原样出现在 `state.site.options`,由主题自行解释并在 `site` 事件里应用。默认主题支持 `{ "accent": "#2f80ed", "columns": 340, "showClock": true, "showFooter": true }`。

## 5. 管理接口

| 方法 | 路径 | 说明 |
|---|---|---|
| GET | `/api/settings/themes` | `{ active, sdk, userDir, items[] }` |
| POST | `/api/settings/themes` | multipart `file`(zip)或 `application/zip` 原始体;同 id 覆盖,返回 201 |
| DELETE | `/api/settings/themes/{id}` | 移除上传版本；有同 ID 内置版则恢复它，否则活动主题回退到 default |
| POST | `/api/settings/themes/reload` | 重新扫描目录(手动复制主题到 `<DataDir>/themes/` 后使用) |
| PATCH | `/api/settings` | `{ "site": { "theme": "<id>", "themeOptions": "{...}" } }` 切换/配置 |

自 Master **v1.2.17** 起，主题包的 ID 在版本间保持不变。相同 ID 的上传内容整包替换，不合并旧资源；内置文件原封不动，优先使用数据目录的完整覆盖版，重启或升级 Master 后仍有效。管理员可点「恢复内置版」去掉覆盖层。上传新包前先校验；坏包不会动当前主题。已打开的同 ID 页面刷新即可看到新版。

官方包固定使用 `nodeget`、`emerald`。当且仅当当前启用了对应的 `nodeget-snm` 或 `emerald-snm` 时，成功上传新版才会自动将 `site.theme` 切回原 ID。`site.themeOptions` 不变，旧版目录不会删除。仅升级 Master 不会强制切换独立版。

切换主题后 Master 通过 Public Hub 推送新快照,SDK 检测到 `site.theme` 与自身不一致即 reload,访客无需刷新。

## 6. 版本与兼容

### 延时探测扩展

新版 SDK 在 `Node.probes` 提供最近 60 次线路结果，并触发 `probes(state, nodeId)` 事件。各线路字段为 `{ id, name, kind, interval, points: [{ts, state, us}] }`；协议、统计语义见 [PROBES.md](PROBES.md)。旧版 Agent 的节点可以没有测量结果，主题应显示未测量而不是 0ms。Panorama 主题提供完整的卡片/列表、深浅色和线路曲线参考实现。

- SDK 版本由 `SDK_VERSION` / `/api/settings/themes` 的 `sdk` 字段给出;新增字段和事件不升版本,破坏性变更才升。
- 主题清单的 `sdk` 大于 Master 支持的版本时拒绝安装。
- 主题统一放在本仓库 `web/themes/` 维护;zip 上传通道保留给需要在不升级 Master 的情况下单独分发/覆盖主题的场景。

## Emerald 可选主题

Emerald 的上游原界面保留在独立适配源码 `web/emerald-snm/`，不替换 default、minimal 或 panorama。统一运行 `bash scripts/build-web.sh` 时，以冻结的 pnpm 锁文件构建为 `web/themes/emerald/`；需 Node.js 22 和源码 package.json 指定的 pnpm。CI 和 Docker 使用同一构建步骤，生成产物不提交。

单独构建见 `web/emerald-snm/README.md`；安装包使用 `bash scripts/pack-theme.sh web/themes/emerald`。新增主题不改变当前选择，管理员可在“系统设置 → 大屏主题”自行预览或启用。最近历史、数据可见性及公开字段限制仍以 SDK 为准，地球标记是国家中心点而非 IP 精确位置。

### 全站公开字段

后台「系统设置 → 站点」可分别控制操作系统、国家/地区、探测线路与结果。首次升级将操作系统可见性从原硬件开关复制一次，之后两个开关独立。关闭探测只限制匿名读取，不停止采集或管理员历史查询。关闭开关不能撤回访客已经保存的数据。

## 覆盖安装与回退

管理员在「系统设置 → 大屏主题 → 版本历史」可回退同一 ID 的主题。每次覆盖前归档被替换的主题文件，最多保留最近 5 个历史包。包内容以 SHA-256 区分，版本号相同也可选；回退后，被替换的版本也可再选回。回退不切换当前启用的主题、不覆盖主题参数，静态资源的 ETag 会更新。历史保存在 `<DataDir>/theme-history/`，不是公开主题挂载路径。首次安装且没有同 ID 内置版时，历史为空。

### v1.3.2：网络 Ping 图

在「系统设置 → 延时探测」配置并启用线路，在「站点」打开「大屏显示探测线路与结果」。默认、Minimal、Panorama 在节点卡片或节点行显示，NodeGet 点击节点打开详情，Emerald 在节点详情或延迟弹窗显示。图表使用公共探测窗口（每条线路最近 60 个样本），不是网卡吞吐或后台长期汇总。已配置但还没有上报时显示「等待首个样本」；超时不当作 0 ms。关闭公开开关后图表和线路名都不展示。

升级 Master 会更新内置主题。如果曾上传同 ID 主题，上传版本优先于内置版本：从该 Release 下载对应 `snm-theme-*.zip`，直接覆盖上传，不需要删除主题或重新选择。独立 ZIP 内含绘图所需模块。
