# 闪电监控 v2.0.0-rc.2 · 发布与验收

主控、探针、Web 资源及工作区版本一致。本版为 [GitHub 预发布版](https://github.com/moyuhai223/server-node-monitor/releases/tag/v2.0.0-rc.2)，不是稳定版。本版主控默认监听 `127.0.0.1:9999`，显式配置 `LM_LISTEN` 优先。`switch-v2.sh` 和校验文件可单独下载，也包含在完整套件中。旧版卸载后全新安装，不复用旧数据库。

## 拿到候选套件后

1. 通过独立可信渠道取得外层 ZIP 的 SHA-256。Linux 用 `sha256sum Lightning-Monitor-v2.0.0-rc.2.zip`，Windows 用 `Get-FileHash .\Lightning-Monitor-v2.0.0-rc.2.zip -Algorithm SHA256`。摘要不一致就停止。校验后解压到私有目录。不信任套件自带的脚本或公钥，除非已验证其来源。
2. `release.pub` 是这一次本地构建的 **P-256 测试公钥**，安装入口固定了相同公钥。这只能验证字节与本次签发相符，不证明项目维护者身份。测试私钥不随源码或安装包分发，不用于正式发布。公钥指纹采用 PEM 文件原始字节的 SHA-256（LF）。
3. 从套件根目录执行 `python release.py verify .`（Python 3.11+、OpenSSL 命令行工具）。它要求三套归档、摘要及签名全部齐全。Linux 可只携带对应架构的三个文件和可信 `quick-install.sh`，执行 `sh quick-install.sh verify`。任何一项失败都不要安装。
4. Windows x64 验证后解开 `lightning-monitor-2.0.0-rc.2-windows-x64.zip`，按内部 README 试跑。Linux 新装从套件根目录运行 `sh quick-install.sh master 9999` 或 `sh quick-install.sh agent`；详见平台包内 `docs/linux.md`。从后台复制探针安装命令后先核实域名。命令不含密钥，不要在末尾追加密钥。

**English:** Check the outer ZIP against an independently trusted SHA-256 before extracting or executing anything. Use `python release.py verify .` in the kit root (Python 3.11+ and OpenSSL) or `sh quick-install.sh verify` on Linux. This per-build test key does not certify a maintainer identity. Do not deploy unsigned CI artifacts as releases.

## 发布者：构建、签名、验证

- 构建前对齐 `Cargo.toml`、`Cargo.lock`、`deploy/release.py` 和安装入口的版本号。运行 `cargo fmt --all -- --check`、`cargo clippy --workspace --all-targets --locked -- -D warnings`、`cargo test --workspace --locked`、`cargo audit --deny warnings`（刷新公告库）。
- 正式发行使用维护者保管的独立密钥。私钥放在受控签名机，不能在源码目录、产物目录、命令参数值或普通 CI 环境中保存私钥内容。用 `openssl pkey -in /secure/release.key -pubout -out deploy/release.pub` 导出公钥，同步替换 `deploy/quick-install.sh` 和 `deploy/switch-v2.sh` 中的 `PUBLIC_KEY` 代码段，审查后再构建。公钥和引导脚本指纹另行分发。轮换时同步更新两个脚本的固定值及文档中的摘要，不允许由下载端自行替换公钥。
- 按 `.github/workflows/native.yml` 编译并调用 `deploy/package.sh`（Linux amd64、arm64）和 `deploy/package-windows.py`（Windows x64）。从受控构建中收集对应平台的归档和 `.sha256` 文件到空的 `dist/`，核对提交、目标平台、双端 `--version` 和文件清单。打包不自动签名，CI 的测试私钥只用于临时样例。

```sh
python3 deploy/test-release.py
python3 deploy/release.py sign dist --key /secure/release.key
python3 deploy/release.py verify dist
```

每个签名为 OpenSSL `dgst -sha256` 生成的独立签名，输入是精确的 `小写SHA256 + 两个空格 + 完整文件名 + LF`。文件名包括版本、系统和架构。`.sha256.sig` 与对应 `.sha256`、归档必须一起分发。签名工具校验公私钥匹配且不覆盖现有签名。重新构建不是原始签名的延续；改动包内容应重新签发并提升候选版本。

## 正式发布前的实机检查

- 在隔离主机设置与服务相同的环境、文件权限和工作目录，分别运行 `lightning-master --check-config`、`lightning-agent --check-config`。预检不读取 systemd 环境文件、不验证远程授权或端口可用性。不要把不可信的环境文件当作 shell 执行。
- 使用真实 systemd 验证新装、升级、回滚、卸载与重装。验证 TLS、登录、SSE、主控版本接口、探针实时上报及断网重连，检查告警渠道和离线数据权限。备份数据库、密钥和轮换校验文件，并演练恢复。
- 使用 `tools/test_config.py`、`tools/workload.py`、`tools/recovery.py` 对隔离实例回归；在代表性主机长时间观察内存、文件句柄、磁盘空间、SQLite 与告警队列。短时本机数据不能作为生产 SLA。
- 未通过签名校验、出现私密字段泄漏、恢复校验失败或持续丢样均阻止发布。由维护者确认正式签名身份和发布范围后，再发布稳定版。
