# NodeGet 风格 · 公开节点看板

本项目内置主题，设计参考 NodeSeekDev 的 NodeGet-StatusShow。数据来自 Server Node Monitor 的公开主题 SDK v1；无需 NodeGet 账号、API 或外部静态资源。

在开发服务器打开 `/themes/nodeget/` 预览，或在 **系统设置 → 大屏主题** 启用。可按节点名称、国家代码或地区名搜索；实时排序默认在线优先。点击节点或通过键盘打开详情，可查看 SDK 保留的最近 60 个采样点，而不是 24 小时历史。

发布包 `snm-theme-nodeget-snm-1.2.1.zip` 使用独立 ID `nodeget-snm`。已有内置 NodeGet 时，可直接启用内置版；如需单独更新，在 **系统设置 → 大屏主题** 上传此 ZIP，选择 **NodeGet 风格 · 独立版** 后保存。不会覆盖内置主题。打包命令：`bash scripts/pack-theme.sh --standalone web/themes/nodeget`。

主题参数可选，例如 `{"defaultView":"table","siteName":"基础设施状态","footer":"运维状态页"}`。已手动选择的卡片/表格视图和深浅色会保存在该浏览器。是否展示硬件规格和流量遵从站点设置。

卡片和表格在国旗旁显示本地 SVG 系统图标。鼠标悬停或键盘聚焦节点可查看公开的系统名称和版本；触屏可点开节点详情。图形来自 Simple Icons (CC0-1.0)，不请求外部图标服务。需 Master v1.2.14 或之后随附的公开 SDK，并在 **系统设置 → 站点 → 大屏显示规格** 打开开关。旧版 Master、未上报或无法识别的系统不显示标签。
