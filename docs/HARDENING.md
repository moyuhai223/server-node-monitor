# 闪电监控（Lightning Monitor） v1.3.5：部署与升级

本版内置「晴岚」默认主题 2.0.1。请选择同一版本的发行包、镜像或标签源码。自动安装脚本和 `latest` 镜像可能指向其他版本，部署前请核对版本号。不要对正在运行的安装目录直接解压覆盖。以下要求优先于历史设计和候选方案文档。

## 先选部署方式

- **只有内置主题**：保持单域，设置正确的 `SNM_PUBLIC_BASE_URL`。默认不扫描、上传或还原用户主题。磁盘文件不删除；同 ID 的内置主题重新生效，找不到对应 ID 时回到 `default`。请不要将用户目录指定为内置目录。
- **需要上传主题**：推荐分开管理端与大屏。准备两张有效证书或覆盖两个主机名的证书；两边都反代到同一 Master，启用 WebSocket。不能仅换端口，不能带路径、用户名或查询参数，标准 443 端口请省略。

```ini
SNM_ADMIN_ORIGIN=https://admin.example.com
SNM_PUBLIC_BASE_URL=https://status.example.com
# 仅当反代与服务同机并通过回环连接时：
SNM_KNOWN_PROXIES=127.0.0.1,::1
```

在 Docker 中请传入上述环境变量，把代理地址改成 Master 实际看到的反代来源 IP，不要信任整个私网。边缘代理仅接受已配置域名，覆盖传入的 `Host`、`X-Forwarded-Host`、`X-Forwarded-Proto`，按代理层数处理 `X-Forwarded-For`。严禁让未受信任的客户端直接连后端端口。分域时管理入口是 `https://admin.example.com/admin/`，管理 API 与 `/hubs/admin` 也在该域；大屏、主题、公共与探针连接、安装链接使用公开域。`/healthz` 供本机或容器检查。可在代理层对管理域增加 VPN 或 IP 白名单。

`SNM_TRUST_SAME_ORIGIN_THEMES=true` 是兼容开关，只能在完全信任已有及未来上传的全部主题代码时使用；它允许主题脚本与管理端同源运行，**不提供隔离**。双域也不能代替对主题代码的审核。

## 初始化与升级顺序

1. 升级前停写，备份数据目录（含数据库、用户主题）、配置及原程序，并验证备份可读。**已有管理员时不会重置密码**。若曾用过示例密码或密码可能留在旧日志，先改密并执行“退出所有设备”；按需轮换探针密钥并清理旧日志。不要把真实凭据提交到仓库。
2. 新库必须先提供唯一 `SNM_ADMIN_PASSWORD`，12–64 字符，不得包含控制字符或首尾空格。手动部署使用受保护的环境文件；Linux 安装器可交互输入或生成，允许字符为英文字母、数字及 `_@%+=.,:!/-`，配置文件 `/etc/snm-master/master.env` 仅 root 可读写。初始化后将密码移入密码管理器，再从服务环境和文件移除并重新启动。不要在命令参数中传密码。
3. 使用本包的 `deploy/docker/docker-compose.yml` 从源码构建，先按文件注释准备持久化目录权限并修改公开域名；新库启动时由外部安全注入初始化变量。确认成功后移除该变量并重建容器。非容器部署先 `bash scripts/build-web.sh`，再 `dotnet publish src/SNM.Master/SNM.Master.csproj -c Release -o ./artifacts/master`；需要 .NET 10、Node 22 及 `web/emerald-snm/package.json` 指定的 pnpm。同步部署后台和 Master，不要复用旧 Web 文件。
4. 管理登录和刷新 JSON 不再包含 `refreshToken`。自建客户端要保留并轮换 `snm_refresh` Cookie，以 `{}` 调用刷新；浏览器使用 HttpOnly、SameSite=Strict、路径 `/api/auth`，识别为 HTTPS 时设置 Secure。授权请求仍用 Bearer 请求头。管理 WebSocket 使用短时一次性票据，获取失败时重试，不回退到带 JWT 的 URL。
5. 检查后台 `site.publicBaseUrl` 与实际公开域一致，`agent.releaseBaseUrl` 指向受信 HTTPS 下载源及本版探针。Agent 远端必须有可信 TLS 证书；升级前移除 `--insecure` 和 `SNM_INSECURE=1`。仅 CLI 本机直连开发允许回环 HTTP，安装模板要求 HTTPS。服务端安装器生成的 Nginx 站点必须先配置 TLS 才能对外开放。
6. 使用 `deploy/nginx/snm.conf` 中的 `snm_safe` 格式，避免记录完整 URL、安装令牌、查询串和请求凭据。安装器生成的站点默认关闭访问日志。CDN、其他代理及错误日志需独立检查，不要开启包含凭据的请求调试日志。

## 验收与回退

检查 `/healthz`、登录、刷新页面、后台实时更新、访客大屏与 Agent 在线情况。分域时确认访客域不提供 `/admin/` 或管理接口，管理域不提供主题；再测试受信主题上传。若升级异常，停服后用升级前配套的程序、配置及数据备份恢复。切换 Git 标签只能恢复源码，不能恢复数据库或服务配置。
