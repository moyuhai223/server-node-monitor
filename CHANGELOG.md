# 更新日志 / Changelog

## 2.0.0-rc.2 — 发布候选 / Release candidate

- 主控、全新安装、v1 换装和反代模板统一使用 `127.0.0.1:9999`，已有 `LM_LISTEN` 配置优先。The master now defaults to loopback port 9999. Explicit settings still take precedence.
- 主控 `--check-config` 显示生效的监听地址，不绑定端口。The configuration check prints the effective listen address without opening a socket.

## 2.0.0-rc.1 — 发布候选 / Release candidate

- 新增独立的 `switch-v2.sh`：按角色替换 Linux 1.x，保留旧数据、配置和反代。Separate verified Linux v1-to-v2 switch script; no automatic data migration.
- 主控与探针共享启动路径上的 `--check-config`，配置错误可在创建数据库和上报前发现。Both binaries support an offline configuration preflight.
- 管理端在创建或轮换节点后生成探针安装命令，密钥仍单独输入。Generated agent commands omit credentials.
- 三平台包增加独立签名，Linux 入口在解包前检查签名、文件名及 SHA-256。Detached signatures bind each archive to its version and platform. The candidate kit uses a test key, not a production identity.

## 2.0.0-beta.1 — 本地候选版 / Test candidate

- **依赖 / Dependencies** — 升级 SQLite 绑定，UTC 日期迁移到 `time`，最低 Rust 版本为 1.89。Updated bundled SQLite via `rusqlite`, replaced `chrono` and raised the Rust minimum to 1.89.
- **安全 / Security** — 拒绝歧义会话及重复上报认证头，增加浏览器同源写入检查和权限策略。Reject ambiguous credentials, check Fetch Metadata on POST, restrict browser capabilities and keep notification delivery independent of environment proxies.
- **部署 / Deployment** — 新增 Linux 主控与探针安装向导、保留数据卸载与重装，附 Nginx、Caddy 模板。Added guided Linux setup, non-destructive uninstall, reinstall and TLS proxy examples.
- **构建 / Packaging** — Linux amd64、arm64 及 Windows x64 产物附 SHA-256；CI 仅生成构建产物，不发布。Checksummed archives for both Linux architectures and Windows x64; CI does not publish releases.

不兼容 1.x；升级前单独备份密钥、配置、数据库与最新 `.admin` 文件。No 1.x migration. Back up credentials, configuration, database and the latest `.admin` verifier separately.
