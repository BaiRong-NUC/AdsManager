# Utils · 计时、调度与日志

[架构总览](../Analyzes/广告SDK代码分层.md) · [IFrameScheduler](../../SDK/Runtime/Utils/Scheduling/IFrameScheduler.cs) · [UnityFrameScheduler](../../SDK/Runtime/Utils/Scheduling/UnityFrameScheduler.cs) · [ImmediateFrameScheduler](../../SDK/Runtime/Utils/Scheduling/ImmediateFrameScheduler.cs) · [IScheduler](../../SDK/Runtime/Utils/Scheduling/IScheduler.cs) · [Scheduler](../../SDK/Runtime/Utils/Scheduling/Scheduler.cs) · [AdsLog](../../SDK/Runtime/Utils/Logging/AdsLog.cs)

**输入**：帧数、延迟、待执行操作、宿主同步上下文或诊断信息。**输出**：按帧推进的初始化步骤、运行内耗时、可取消的一次性延迟任务、统一格式的日志。这里不知道什么是广告档位。

| 需求 | 使用方式 | 边界 |
| --- | --- | --- |
| 初始化固定帧序 | `IFrameScheduler.Schedule(frames, callback)` | 零帧在当前调用内执行；其余帧由宿主逐帧推进，释放后丢弃未到期任务 |
| 加载耗时、缓存年龄 | 在同一调度器上做 `Elapsed` 差值 | 不跨进程比较；事件发生时间另用 UTC |
| 延迟重试、过期复核 | `Schedule(delay, callback)` 返回取消句柄 | 零延迟也排队，避免当前平台回调内同步补货 |
| 撤销维护 | 对自己持有的任务句柄调用 `Dispose()` | 可取消等待中或已排队的回调，不中断已经开始的回调 |
| 日志 | `AdsLog.Info`、`Warn`、`Error` | 统一 `[AdsManager]` 前缀；采集事件不从日志文本反推 |

```mermaid
flowchart LR
    Lifecycle[Lifecycle · AdSdkRuntime] -->|启动后的两次 5 帧及 MAX 就绪后 5 帧| Frame[IFrameScheduler]
    Firebase[FirebaseBootstrap] -->|依赖检查与 Remote Config 超时| Timeout[IScheduler]
    Max[MaxSdkLifecycle] -->|初始化超时| Timeout
    Inventory[Inventory] -->|延迟重试、过期与维护| Timeout
    Frame -.到期通知.-> Lifecycle
    Frame --> UnityFrame[UnityFrameScheduler · UnityEngine.Awaitable.NextFrameAsync]
    Frame -.离线模拟.-> Immediate[ImmediateFrameScheduler · 同步展开]
    Timeout --> Scheduler[Scheduler · Stopwatch + Task.Delay]
    Scheduler -->|Post 回宿主| Context[宿主 SynchronizationContext]
```

## 帧调度

| 实现 | 使用场景 | 执行约定 |
| --- | --- | --- |
| [UnityFrameScheduler](../../SDK/Runtime/Utils/Scheduling/UnityFrameScheduler.cs) | Unity 实机与编辑器运行 | 使用 `UnityEngine.Awaitable.NextFrameAsync()` 推进逻辑帧号；同帧到期任务按登记顺序执行，回调异常只结束本次步骤；队列为空时停止循环，`Dispose()` 清空未到期任务 |
| [ImmediateFrameScheduler](../../SDK/Runtime/Utils/Scheduling/ImmediateFrameScheduler.cs) | 离线模拟与测试 | 不等待真实引擎帧，`Schedule` 立即执行回调，保持旧入口在 `Init` 内同步发起首轮加载的行为 |

帧数必须为非负整数，零帧在当前调用内执行。`UnityFrameScheduler` 的帧号从调度器创建时开始计数，只用于初始化步骤的固定帧序，不承载游戏回合或广告展示计时。

第 0 帧由 `AdSdkRuntime.Start` 直接发起。`UnityFrameScheduler` 的下一帧等待抛错时，通过主线程上下文排队推进本次更新。若登记本身抛错，Lifecycle 在主线程立即执行当前步骤，同一个执行标记会挡住已成功排队的迟到通知。[故障回放](../../Test/AI.Test/Lifecycle/InitializationTest.cs)

## 延迟任务与日志

Unity 宿主创建并释放共享的 `Scheduler`。某个档位不再需要时，库存层只撤销自己的任务。退避秒数、每轮重试次数、过期复核周期以及初始化超时默认值分别由 [Inventory](Inventory.md)、`FirebaseConfig`、`RemoteConfigConfig` 与 `AdsConfig` 决定，不在公共工具里写死。日志统一使用 `AdsLog`，具体调用位置补充格式、单元或操作名称。
