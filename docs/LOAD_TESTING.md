# 本机端到端负载基线

本工具只在本机启动独立Master进程并连接字面量127.0.0.1随机端口。不接受外部URL、现有数据库或真实AgentKey。结果不是生产环境最大承载能力认证。

## 执行

```bash
dotnet build tools/SNM.LoadBench -c Release
dotnet run --project tools/SNM.LoadBench -c Release -- --self-test
dotnet tools/SNM.LoadBench/bin/Release/net10.0/snm-load-bench.dll --agents 100 --viewers 10 --seconds 70 --output artifacts/load-results
python scripts/run-load-matrix.py --output artifacts/load-results
```

从仓库内执行。矩阵按100/1、100/10、500/10、1000/10、1000/25（模拟Agent/访客）顺序运行，一次仅一个场景；失败就停止，不自动提高负载。每个场景的stdout、stderr、summary.json与resources.json、master.log保留在唯一运行目录，matrix.json记录命令和退出码。

CLI限制为1–1000 Agent、1–50访客、10–120秒测量；矩阵要求65–120秒，默认70秒，覆盖至少一个分钟落库周期。注册并发最多16，每个Agent间隔2秒并错峰发送；访客与Agent都走真实WebSocket/MessagePack，Agent复用项目静态格式化器。另有固定1个管理连接负责核对终端序号，其资源消耗也在Master测量内。

## 实验配置

每场创建临时SQLite，先迁移并离线写入合成节点，然后启动生产模式Master。这不包含大量节点CRUD的API性能，也没有绕过被测Agent连接鉴权。探针密钥由项目标准生成函数产生，管理员密码随机生成，不写入报告。GeoIP和对外告警关闭，默认日志Warning；资源测量前注册完成并热身8秒。

模拟器与Master共享当前主机CPU、内存与调度器；分别记录两者资源。模拟器是JIT .NET客户端，不运行真实硬件采集，不等同于Native AOT Agent的资源用量。此测试未配置延时探测目标，也不模拟元数据变动、重连风暴或告警风暴；不包含TLS、Nginx、WAN延迟、浏览器DOM渲染或长期运行稳定性。

## 指标含义

- `heartbeatTransportSends`：测量窗口内客户端SendAsync完成数量，不是服务端接受确认。
- `latencyP50Ms/P95Ms/P99Ms`：发送端单调时钟至访客收到对应CPU测试标记的延迟，1ms直方图；初始快照不计入。超过60秒单独记录overflow，不能当作准确60秒。
- `terminalMatched`与`viewersMatched`：停止发送并等待推送后，Master及每个访客的最终序号与发送端匹配。2秒广播可以合并中间值；这不是“每个心跳均推送”或网络零丢包证明。
- `coveredNodeViewerPairs`：测量窗口内确实收到新数据的节点×访客组合数。
- `*SignalRBytes*`：协议帧字节，不包含WebSocket、TCP/IP或TLS开销，不是物理网卡带宽。
- `masterCpuPercentOneCore`：100%表示占满一个逻辑核；`masterCpuPercentMachine`再除以逻辑核数。模拟器CPU单独报告。
- `*PeakSampledWorkingSetBytes`：每秒采样的测量期工作集峰值，不含注册期峰值，也不等于精确瞬时峰值。
- `persistedMetricNodes/Samples`：查询分钟数据表，可能包含热身采样；最后未刷新的分钟不计入。结束时终止的是临时Master，不将最后刷盘作为网络吞吐。

## 验收门槛与边界

默认门槛是没有异常断连/发送错误，所有访客看见所有节点、终端序号一致，实际发送速率至少达到目标90%，推送P95不超过5秒、无超过60秒的延迟样本。65秒以上场景要求每个节点已经有分钟数据。这是本项目回归门槛，不是产品SLA或对部署规模的保证。

每场采样受6分钟取消令牌约束；每个进程工作集超过2GiB时中止。矩阵包装器7分钟超时后结束其自身启动的进程树。取消和失败会尝试关闭连接、终止临时Master并保留失败报告；磁盘不可写等故障可能阻止报告生成。正常完成删除临时数据库，保留报告与日志。不要在这套实验同时运行编译/其他压测，以免结果互相干扰。

普通 `dotnet test ServerNodeMonitor.slnx -c Release` 仅执行工具的参数、直方图和协议一致性单元测试，不自动运行大型负载矩阵。
