# Linux 原生部署 · Lightning Monitor 2

适合采用 systemd 的新主机，按 `uname -m` 选择：`x86_64` 为 amd64，`aarch64` 为 arm64。压缩包内的主控和探针分别独立运行。新装要求有 `useradd`、`systemctl` 和 GNU coreutils。安装脚本不联网，不安装反向代理，不改变防火墙。只安装本机需要的角色。

## 校验与解包

先从可信渠道核对发布包的 SHA-256，再执行其中的文件。以下以 amd64 为例，ARM64 请替换文件名。将归档和 `.sha256` 文件放在同一个目录中。

```sh
pkg=lightning-monitor-2.0.0-alpha.1-linux-amd64
sha256sum -c "$pkg.tar.gz.sha256"
tar -xzf "$pkg.tar.gz"
cd "$pkg"
./install.sh verify
```

`verify` 不需要 root，检查 CPU 架构、文件摘要和两个程序的版本。内部清单能发现传输损坏，不能替代可信来源。不要在其他用户可写的目录里执行提权安装。

## 安装主控

```sh
sudo ./install.sh install master
systemctl status lightning-master --no-pager
curl -fsS http://127.0.0.1:5080/healthz
```

- 首次安装生成 `/etc/lightning/master.key`（管理员密钥，切勿分发给探针），配置保存在可选的 `/etc/lightning/master.env`，数据库在 `/var/lib/lightning-master/lightning.db`。密钥文件由 root 所有，只有对应服务组可读。不要把密钥写入命令行、日志或仓库。
- 主控只监听本机回环。给公网域名配置同机 HTTPS 反向代理，关闭 `/events` 的响应缓冲，禁止缓存后台和 API。完成后通过 HTTPS 打开 `/admin`，在安全终端中读取管理员密钥登录。新增节点后，将只显示一次的**节点密钥**安全传送至目标机的 `agent.key`（权限 `0600`）。
- 环境文件每行一条 `KEY=value`，由 root 所有，权限 `0600`。修改后 `sudo systemctl restart lightning-master`。生产环境不要开启 `LM_LOCAL_HTTP`。

## 安装探针

在节点机上解压对应架构的包，再执行：

```sh
sudo ./install.sh install agent https://monitor.example.com < agent.key
systemctl status lightning-agent --no-pager
```

将示例域名换成实际 HTTPS 源地址，不含路径或尾部斜杠。同机测试也可以用 `http://127.0.0.1:5080`。脚本从标准输入读取节点密钥，将其单独保存到 `/etc/lightning/agent.key`；地址在 `/etc/lightning/agent.env`。检查管理页面的最后上报时间，不能仅凭进程存活判断密钥和网络可用。已存在账号、密钥或同名服务文件时，新装会拒绝覆盖；中断后先检查现有文件和日志，不要直接删除数据。

## 升级和回退

先备份密钥及环境文件。主控按实际 `LM_DB` 路径备份，示例采用默认值，快照目标必须不存在：

```sh
sudo -u lightning-master env LM_DB=/var/lib/lightning-master/lightning.db \
  /usr/local/bin/lightning-master backup /var/lib/lightning-master/before-upgrade.db
```

在**新包解压目录**执行下列相应命令。仅适用于数据格式与服务单元相同的 Rust 2.x 版本。升级要求服务处于运行中，不替换密钥、环境文件、数据库或 systemd 单元。

```sh
sudo ./install.sh upgrade master     # 或 upgrade agent
# 仅在需要撤销升级时执行：
sudo ./install.sh rollback master    # 或 rollback agent
```

脚本在同一文件系统准备新二进制，重启后等待 2 秒检查进程状态。失败则尝试恢复原二进制并重启。成功后保留一份 `.previous`，相同文件重复升级不会覆盖回退点。此流程不是数据库回滚或长时间健康检查；请另外检查 `/healthz`、上报和日志。若服务单元有变动，请先人工审查。脚本不支持从 1.x 就地升级。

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
