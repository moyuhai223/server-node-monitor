# 本机验证工具

在仓库根目录执行 `cargo build --release --locked --workspace`。下面的工具只依赖 Python 3 标准库，仅启动测试子进程并使用临时数据库，不能传入远端 URL。它们不是主控或探针的运行依赖。使用自定义构建目录时，请替换 `target/release`。仅在独立测试环境运行。

| 命令 | 检查内容 |
| --- | --- |
| `python tools/test_config.py target/release` | 两种角色的有效配置和 15 个错误输入。断言检查过程不创建文件，也不在输出包含测试密钥。 |
| `python tools/bench.py target/release` | 创建一组节点，首个节点使用真实 Agent 采样，测试公开首页和 API。 |
| `python tools/workload.py target/release --nodes 256 --clients 8 --rounds 3 --reads 200` | 对每个节点发送合成 MessagePack 心跳，复核字节数、采样总量、SQLite `quick_check`，然后测 4 个读接口。各接口分别计时，不混合读写。 |
| `python tools/recovery.py target/release` | 在真实 Agent 正常上报后强制停止临时 Master，等待 6 秒，再用同一地址、同一数据库启动 Master。检查原 Agent 是否自动重连、收到新的采样、SQLite 完整性和外键约束。 |

`workload.py` 的首轮心跳用于设置计数器基线，后续每轮每个节点一次。每轮之间等待 320 毫秒，避免触发单节点节流。写速率分母是测量轮次的总执行时间，不含等待。读端每个接口先预热 4 次，每个客户端复用自己的连接。延迟分位数按单次请求起始到读完响应的耗时排序，使用最近秩法；同一秒内未发生写入的公开页面与列表可能命中缓存。请保留各次原始结果，使用相同的参数交替运行两个版本，按接口取各轮中位数。不要将单机回环结果当作公网容量、持续写入吞吐或生产 SLA。
