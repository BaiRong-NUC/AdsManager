# Tracking · 把一次广告的事实关联起来

[架构总览](../Analyzes/广告SDK代码分层.md) · [AdTracker](../../Core/Tracking/AdTracker.cs) · [事件字段](../../Core/Tracking/Events/AdEvent.cs) · [事件类型](../../Core/Tracking/Events/AdEventType.cs)

**输入**：决策、加载、库存和展示回调。**输出**：按发生顺序分发的 `AdEvent`。Tracking 不选档、不计算统计指标，也不直接调用 Firebase。

```mermaid
flowchart TD
    A[决策与库存] --> B[AdLifecycleEvents]
    C[展示与收益] --> D[AdShowOpportunity]
    B --> T[AdTracker · 编号与分发]
    D --> T
    T --> S[Decision/Features · AdStatisticsSink]
    T --> L[AdJsonLinesSink · 明细文件]
    T --> R[宿主指定的 IAdEventSink]
```

## Samples 的两种用途

[AdSampleSource](../../Core/Tracking/Samples/AdTrainingSample.cs) 提供宿主输入。关闭事件采集后，Decision 仍可直接读它。启用采集时，[AdSampleCapture](../../Core/Flow/Sampling/AdSampleCapture.cs) 同时记录当时的候选库存，推理复用同一份环境和玩家快照。

| 数据 | 当前模型使用 | 仅作事件上下文的例子 |
| --- | --- | --- |
| `AdEnvironment` | 国家、品牌、系统主版本、语言、安装天数 | 实验组、配置版本、网络类型 |
| [AdPlayerSnapshot](../../Core/Tracking/Samples/AdPlayerSnapshot.cs) | 近七天活跃天数、本次会话秒数、今日游戏秒数 | 当前关卡、付费情况 |
| `AdCandidate` | 无 | 候选单元、底价、库存状态、缓存年龄 |

以上 8 项宿主输入加上请求格式、10 项本地历史组成 [19 项模型输入](Decision.md)。事件快照不等于完整的模型输入，能否上传取决于接收器映射。

## 先找对 ID

| 关联键 | 标识什么 | 何时变化 |
| --- | --- | --- |
| `DecisionId` | 当前正式采用的目标 | 每轮采用时变化。预测期间允许为空 |
| `LoadDecisionId` | 实际库存发单时所属决策 | 跨轮复用时仍保持原值 |
| `LoadId` | 一次真实加载及其库存 | 每次发单新建；自动重试用 `ParentLoadId` 指向上次失败 |
| `ShowId` | 一次进入采集流程的业务展示机会 | 每次请求新建，即使无库存也能记录 |
| `RevenueId` | 一次收益记录 | 不能假定与游戏既有收益事件共享 |
| `SessionId`、`Sequence`、`EventId` | 运行周期、周期内顺序、单条事件 | 同毫秒按序号区分，同一条事件分发到多个接收器时 ID 不变 |

同轮退档沿用 `DecisionId` 和原始 `TargetTier`，`ActualTier` 记录实际档位。`LowerTier` 发单获得新 `LoadId`，不算同档 `Retry`。梯度加载沿用原 `PredictedEcpm`，独立基准加载留空。低档可用不会把原目标的 `DecisionResolved` 改成成功。

## 按阶段查事件

| 来源 | 事件 | 读法 |
| --- | --- | --- |
| [决策与库存转换](../../Core/Tracking/AdLifecycleEvents.cs) | `DecisionSelected`、`DecisionResolved` | 采用目标与确认结果分开记录 |
| 发单 | `LoadRequested` → `LoadSucceeded` / `LoadFailed` | 复用请求不重复计数，等待中的请求还没有结果 |
| 维护 | `LoadRetryScheduled`、`LoadRetryCancelled`、`InventoryExpired` | 安排重试不等于已经再次请求 |
| [展示机会](../../Core/Tracking/AdShowOpportunity.cs) | `ShowRequested` → `ShowRejected` 或 `InventoryReserved` → `ShowSubmitted` | 提交时绑定实际单元与 `LoadId`，被拒时不伪造库存 |
| 展示会话 | `ShowSucceeded`、`ShowFailed`、`ShowClosed`、`RewardReceived` | 展示、结束和奖励是不同事实 |
| 收益 | `RevenuePaid`、`RevenueUnmatched` | 未匹配的收益不能分给最近一次展示 |

## 哪些是输入，哪些是结果

[样本捕获](../../Core/Flow/Sampling/AdSampleCapture.cs)保留当时可见的候选和环境。`PredictionInput` 记录预测前样本，`Sample` 记录事件发生时的快照。模型读取的 [19 项特征](Decision.md) 包含由统计窗口计算的值，事件不逐项复制整个窗口。`DecisionSelected` 的 `PredictedEcpm` 和 `TargetTier` 是输出。当前 Firebase 映射未发送预测价，数据组的 `predicted_value` 仍需在请求映射中接入。

游戏提供玩家快照，宿主补充环境与生效配置，核心采集广告行为。样本里存在字段不代表游戏已经赋值，更不代表已导出到 BigQuery。接收器异常被隔离，其他接收器继续处理；没有启用接收器就没有对应输出。

**对外映射**只看[数据组协议](../Analyzes/广告埋点对接.md)。内部保留多个 ID，不要求数据组接收全部内部字段。
