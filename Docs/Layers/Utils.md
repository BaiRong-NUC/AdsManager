# Utils · 计时、调度与日志

[架构总览](../Analyzes/广告SDK代码分层.md) · [IScheduler](../../SDK/Runtime/Utils/Scheduling/IScheduler.cs) · [Scheduler](../../SDK/Runtime/Utils/Scheduling/Scheduler.cs) · [AdsLog](../../SDK/Runtime/Utils/Logging/AdsLog.cs)

**输入**：延迟、待执行操作、宿主同步上下文或诊断信息。**输出**：运行内耗时、可取消的一次性任务、统一格式的日志。这里不知道什么是广告档位。

| 需求 | 使用方式 | 边界 |
| --- | --- | --- |
| 加载耗时、缓存年龄 | 在同一调度器上做 `Elapsed` 差值 | 不跨进程比较；事件发生时间另用 UTC |
| 延迟重试、过期复核 | `Schedule(delay, callback)` 返回取消句柄 | 零延迟也排队，避免当前平台回调内同步补货 |
| 撤销维护 | 对自己持有的任务句柄调用 `Dispose()` | 可取消等待中或已排队的回调，不中断已经开始的回调 |
| 日志 | `AdsLog.Info`、`Warn`、`Error` | 统一 `[AdsManager]` 前缀；采集事件不从日志文本反推 |

Unity 宿主创建并释放共享调度器。某个档位不再需要时，库存层只撤销自己的任务。退避秒数、每轮重试次数和过期复核周期由 [Inventory](Inventory.md) 决定，不能在公共工具里写死。
