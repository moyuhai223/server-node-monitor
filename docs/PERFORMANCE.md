# 性能与告警可靠性：第一批

## 本批范围

- NodeRegistry 启动时批量读取当前日期/账期，不逐节点查库。
- MinuteFlushService 按最多500个节点批量预取流量状态，只查询当前与待结算日期；并发跨日/跨期产生的新键仍走查询回退。数据保存事务和失败重试语义不变。
- NodeGet 1.2.3 复用卡片/表格 DOM，文字和进度条原位更新；排序移动现有节点，保留键盘焦点及 OS 提示。隐藏标签不更新实时视图，切回时刷新；隐私/元数据变更不延迟。
- NotificationOutbox 将通知任务与告警事件提交放到同一事务。SQLite 新增表及索引，升级通过 EF migration 自动应用；不修改已有告警、财务和节点数据。

## 告警投递语义

一个 Master 进程对应一份 SQLite 数据库（不支持多个 Master 共享数据库同时投递）。任务按渠道分开保存；最多8个在途请求，每渠道1个。慢渠道不会阻止其他渠道继续处理新告警。重试时间存入数据库，不用休眠占用发送槽；同一事件的恢复通知等待之前的触发通知结束，其他事件可以先发送。

每条任务最多3次尝试；失败后依次延迟5秒、30秒，最终失败保留任务与投递记录。重启继续处理未完成的任务。禁用渠道暂停发送，删除渠道取消其排队任务；已经发出的 HTTP 请求无法撤回。最终失败任务按通知记录保留天数清理。

待发送内容不复制渠道凭据和真实 AgentKey。发送时使用渠道的当前配置，故修改渠道URL会影响积压任务的投递目标。

Webhook 的 `X-SNM-Delivery` 在重试中保持不变，接收方可据此去重。HTTP 成功后数据库提交前崩溃仍可能重复投递，Telegram 无等价去重保证；这不是 exactly-once。应用程序首次升级以前的内存通知队列不能追溯恢复。

## 可重复验证

```bash
SNM_PERF_OUTPUT=artifacts/perf dotnet test tests/SNM.Master.Tests -c Release \
  --filter FullyQualifiedName~PerformanceBaselineTests
SNM_PERF_OUTPUT=artifacts/perf SNM_PERF_ASSERT=1 node scripts/nodeget-performance.cjs
node scripts/nodeget-browser.cjs
```

浏览器脚本需要 Playwright 与 Chromium。可用 `SNM_PLAYWRIGHT` 指定模块路径、`SNM_CHROMIUM` 指定已安装浏览器路径。测试只用临时 SQLite 和拦截网络的模拟浏览器数据，不访问线上节点。`SNM_PERF_ASSERT=1` 开启 DOM 复用、后台暂停与恢复断言；对比旧代码时不设置该参数。

100、500、1000节点测试验证查询数与流量总量，同时记录耗时。NodeGet 在卡片/表格分别执行连续更新，验证内容、节点保留率、排序、隐私隐藏、切回后台后的刷新。它不是 SignalR 多连接压测，也不是端到端承载能力认证。虚拟机负载、JIT、缓存和浏览器首次布局都会影响耗时，应重复隔离运行后才比较时间。

## 后续批次（未实现）

- 本机多Agent/访客负载基线已在第三批实现，见 [LOAD_TESTING.md](LOAD_TESTING.md)；公网/TLS/反代实测与生产运行时耗时指标仍待补充。
- 线路探测增量协议、长期历史、线路告警。
- 硬件公开字段独立开关（维护模式已在第二批实现，见 [MAINTENANCE.md](MAINTENANCE.md)）。
- 定时备份与恢复 UI、主题历史版本回退。
