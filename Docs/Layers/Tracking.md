# Tracking · 把一次广告的事实关联起来

[架构总览](../Analyzes/广告SDK代码分层.md) · [AdTracker](../../SDK/Runtime/Tracking/AdTracker.cs) · [事件字段](../../SDK/Runtime/Tracking/Events/AdEvent.cs) · [事件类型](../../SDK/Runtime/Tracking/Events/AdEventType.cs)

**输入**：决策、加载、库存和展示回调。**输出**：按发生顺序分发的 `AdEvent`。AdTracker 负责分发，Tracking/Firebase 负责筛选与发送。

## 五个广告埋点的数据流

默认出口包含三个新增事件、旧 `ls_ad_show` 和更新后的 `ad_impression`。游戏保留收益入口时须替换默认出口。两条收益路径互斥，见 [Host 配置](Host.md)和[埋点协议](../Analyzes/广告埋点对接.md)。

```mermaid
flowchart TD
    Game["游戏业务层<br/>提供关卡、对局、版位信息"] --> Host["AdsManager<br/>绑定游戏数据与 Firebase 出口"]
    MAX["Platform · MAX Bidding<br/>提取广告信息与渠道响应"]

    subgraph Core["SDK/Runtime"]
        Decision["Decision · 决策<br/>提供预测 eCPM 和目标单元"]
        Flow["Flow · 流程<br/>管理展示机会和展示会话"]
        Inventory["Inventory · 库存<br/>管理加载 ID、结果和失败次数"]
        Tracking["Tracking · 事件采集<br/>关联请求、加载、展示和收益"]
        Contracts["Tracking/IAdEventSink<br/>订阅广告事件"]
        Decision -->|预测价格与单元| Flow
        Flow -->|加载需求| Inventory
        Inventory -->|加载事件| Tracking
        Flow -->|展示与收益事件| Tracking
        Tracking --> Contracts
    end

    Host --> Flow
    MAX -->|加载结果| Inventory
    MAX -->|展示结果与收益| Flow
    Contracts --> Local["本地 JSONL<br/>完整事件记录"]
    Contracts --> Features["Decision/Features<br/>本地推理历史"]
    Contracts --> Firebase["FirebaseEventSink<br/>数据组埋点映射"]
    Firebase -->|收益二选一| Revenue{"谁负责计收？"}
    Firebase --> Request["ls_ad_request"]
    Firebase --> Load["ls_ad_load"]
    Firebase --> Show["ls_ad_show"]
    Show --> BQ
    Firebase --> Fail["ls_fail_display"]
    Revenue -->|已有入口| Existing[游戏发送前合并字段]
    Revenue -->|默认 CreateMax| Direct[仅直报已归属收益]
    Existing --> Impression["ad_impression"]
    Direct --> Impression
    Request --> BQ["Firebase Analytics → BigQuery"]
    Load --> BQ
    Fail --> BQ
    Impression --> BQ

    classDef core fill:#e8f5e9,stroke:#43a047,color:#17324d
    classDef data fill:#e3f2fd,stroke:#4285f4,color:#17324d
    classDef event fill:#fff3e0,stroke:#fb8c00,color:#604020
    classDef cloud fill:#f3e5f5,stroke:#9575cd,color:#493669
    class Decision,Flow,Inventory,Tracking,Contracts core
    class Game,Host,MAX,Local,Features data
    class Firebase,Revenue,Request,Load,Show,Fail,Impression event
    class BQ cloud
```

`AdLifecycleEvents` 和 `AdShowOpportunity` 将回调转换为事件，`AdTracker` 通过 `IAdEventSink` 分发。图中 `Decision/Features` 是本地订阅方，与 JSONL 各自按配置启用。两者都不直接上传文件。MAX 的 Bidding 字段含义见[平台适配层](Ads.md)。

## Samples 的两种用途

[AdSampleSource](../../SDK/Runtime/Tracking/Samples/AdTrainingSample.cs) 提供宿主输入。关闭事件采集后，Decision 仍可直接读它。启用采集时，[AdSampleCapture](../../SDK/Runtime/Flow/Sampling/AdSampleCapture.cs) 同时记录当时的候选库存，推理复用同一份环境和玩家快照。

| 数据 | 当前模型使用 | 仅作事件上下文的例子 |
| --- | --- | --- |
| `AdEnvironment` | 国家、品牌、系统主版本、语言、安装天数 | 实验组、配置版本、网络类型 |
| [AdPlayerSnapshot](../../SDK/Runtime/Tracking/Samples/AdPlayerSnapshot.cs) | 近七天活跃天数、本次会话秒数、今日游戏秒数 | 当前关卡、付费情况 |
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
| [决策与库存转换](../../SDK/Runtime/Tracking/AdLifecycleEvents.cs) | `DecisionSelected`、`DecisionResolved` | 采用目标与确认结果分开记录 |
| 发单 | `LoadRequested` → `LoadSucceeded` / `LoadFailed` | 复用请求不重复计数，等待中的请求还没有结果 |
| 维护 | `LoadRetryScheduled`、`LoadRetryCancelled`、`InventoryExpired` | 安排重试不等于已经再次请求 |
| [展示机会](../../SDK/Runtime/Tracking/AdShowOpportunity.cs) | `ShowRequested` → `ShowRejected` 或 `InventoryReserved` → `ShowSubmitted` | 提交时绑定实际单元与 `LoadId`，被拒时不伪造库存 |
| 展示会话 | `ShowSucceeded`、`ShowFailed`、`ShowClosed`、`RewardReceived` | 展示、结束和奖励是不同事实 |
| 收益 | `RevenuePaid`、`RevenueUnmatched` | 未匹配的收益不能分给最近一次展示 |

## 哪些是输入，哪些是结果

[样本捕获](../../SDK/Runtime/Flow/Sampling/AdSampleCapture.cs)保留当时可见的候选和环境。`PredictionInput` 记录预测前样本，`Sample` 记录事件发生时的快照。模型读取的 [19 项特征](Decision.md) 包含由统计窗口计算的值，事件不逐项复制整个窗口。`DecisionSelected` 的 `PredictedEcpm` 和 `TargetTier` 是输出。真实梯度请求把原始预测价映射为 `ls_ad_request.predicted_value`，单位为美元/千次展示。

游戏提供玩家快照，宿主补充环境与生效配置，核心采集广告行为。样本里存在字段不代表游戏已经赋值，更不代表已导出到 BigQuery。接收器异常被隔离，其他接收器继续处理；没有启用接收器就没有对应输出。

**对外映射**只看[数据组协议](../Analyzes/广告埋点对接.md)。内部保留多个 ID，不要求数据组接收全部内部字段。
