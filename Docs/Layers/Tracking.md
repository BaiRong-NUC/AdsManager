# Tracking · 把一次广告的事实关联起来

[架构总览](../Analyzes/广告SDK代码分层.md) · [AdTracker](../../SDK/Runtime/Tracking/AdTracker.cs) · [事件字段](../../SDK/Runtime/Tracking/Events/AdEvent.cs) · [事件类型](../../SDK/Runtime/Tracking/Events/AdEventType.cs)

**输入**：决策、加载、库存和展示回调。**输出**：按发生顺序分发的 `AdEvent`。AdTracker 负责分发，Tracking/Firebase 负责筛选与发送。

## 六个自动上报点位

SDK 初始化时自动连接六个广告点位。展示提交由 `ls_ad_opportunity` 的 `submitted` 状态记录。游戏业务点位按需走[公共上报入口](Runtime.md)。游戏保留原收益入口时可通过自定义接收器合并字段。两条收益路径互斥，见 [Host 配置](Host.md)和[埋点协议](../Analyzes/广告埋点对接.md)。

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
        Decision -->|目标与选档结果| Tracking
        Flow -->|加载需求| Inventory
        Inventory -->|LoadId 与发单来源| Tracking
        Flow -->|ShowId、两份来源、展示、奖励与收益| Tracking
        Tracking --> Contracts
    end

    Host --> Flow
    MAX -->|加载结果| Inventory
    MAX -->|展示结果与收益| Flow
    Contracts --> Local["本地 JSONL v1<br/>决策含预测输入与采用时状态"]
    Contracts -->|配置 TrainingSink 且获授权| Queue[训练明细队列]
    Queue -->|后台再次核对授权| Training[宿主训练接收器 · v1 明细]
    Contracts -->|展示与收益| Features["Decision/Features<br/>本地推理历史"]
    Features -->|同格式历史快照| Next[下一轮 Decision]
    Contracts --> Firebase["FirebaseEventSink<br/>数据组埋点映射"]
    Firebase -->|自动映射| Strategy["FirebaseStrategyEventSink<br/>选档与机会标量映射"]
    Strategy --> Choice["ls_ad_decision"]
    Strategy --> Opportunity["ls_ad_opportunity"]
    Firebase -->|收益二选一| Revenue{"谁负责计收？"}
    Firebase --> Request["ls_ad_request"]
    Firebase --> Load["ls_ad_load"]
    Firebase --> Fail["ls_fail_display"]
    Revenue -->|已有入口| Existing[游戏发送前合并字段]
    Revenue -->|默认 CreateMax| Direct[仅直报已归属收益]
    Existing --> Impression["ad_impression"]
    Direct --> Impression
    Request --> BQ["Firebase Analytics → BigQuery"]
    Load --> BQ
    Fail --> BQ
    Choice --> BQ
    Opportunity --> BQ
    Impression --> BQ

    classDef core fill:#e8f5e9,stroke:#43a047,color:#17324d
    classDef data fill:#e3f2fd,stroke:#4285f4,color:#17324d
    classDef event fill:#fff3e0,stroke:#fb8c00,color:#604020
    classDef cloud fill:#f3e5f5,stroke:#9575cd,color:#493669
    class Decision,Flow,Inventory,Tracking,Contracts core
    class Game,Host,MAX,Local,Features,Queue,Training data
    class Firebase,Revenue,Request,Load,Fail,Impression,Strategy,Choice,Opportunity event
    class BQ cloud
```

`AdLifecycleEvents` 和 `AdShowOpportunity` 将回调转换为事件，`AdTracker` 通过 `IAdEventSink` 分发。图中 `Decision/Features` 是本地订阅方，与 JSONL 各自按配置启用。两者都不直接上传文件。MAX 的 Bidding 字段含义见[平台适配层](Ads.md)。

`AdFlow` 在首轮选档前自动绑定标量摘要。`AdDecision` 从已有的宿主输入复制国家特征，`AdLifecycleEvents` 在正式采用时与目标一起发布。`ShowRequested` 到 `ShowClosed` 的各次状态变化沿用同一 `ShowId`。详见[点位协议](../Analyzes/广告埋点对接.md)。

## JSONL v1 与训练明细

当 `Tracking.LocalFiles` 的接收器已创建、`Tracking.TrainingSink` 获授权，或自定义 `Tracking.Sink` 显式实现 `IAdDecisionSnapshotSink` 时，[AdSampleCapture](../../SDK/Runtime/Flow/Sampling/AdSampleCapture.cs) 在预测前和采用时分别读取候选。普通 `IAdEventSink`、Firebase 和本地统计单独启用时跳过明细。各接收器共享只读事件。训练入口还会逐条检查授权。[运行时交付与队列](Runtime.md)

`AdEvent.SchemaVersion` 为整数 `1`。训练接收器可复用 `AdJsonLinesSink.Serialize(item)` 生成和本地同构的一条 JSON，返回值不含换行符。每条记录的字段如下。

| 字段 | 读取约定 |
| --- | --- |
| `SchemaVersion`、`SessionId`、`EventId`、`Sequence`、`TimestampUtc` | 逐行校验 `SchemaVersion=1`，按完整 `EventId` 去重。`Sequence` 只在同一运行周期内排序，时间为 UTC 毫秒 |
| `EventType`、`Format` | 事件名和格式为字符串。`Data` 内部枚举按数值序列化，例如 `ModelInput.Format` 的 `0` 为 `INTER`，`1` 为 `REWARDED` |
| `Data` | [生命周期数据](../../SDK/Runtime/Tracking/Events/AdEvent.cs)。`DecisionSelected` 提供选档摘要和两个采样时点，后续事件通过 ID 关联。未知或未发生的事实保留空值 |
| `RecentShows[].Source`、`ShowSource` | `0` 未知、`1` 普通基准、`2` 常规梯度、`3` 上探、`4` 上探基准兜底、`5` 复用上探库存。已结算用 `RevenueUsd` 非空判断，`RevenueUtcMs` 是收入到达时间 |

| `DecisionSelected` 字段 | 记录内容 |
| --- | --- |
| `PredictionInput` | 预测前候选、规范化的 8 项宿主输入 `Context`、实际传给模型的 19 项 `ModelInput`、同格式 `RecentShows`。跳过推理时仅保留采样时点与候选 |
| `Adopted` | 采用结果时的候选。异步期间新到的库存只出现在这个时点 |
| 两个时点共用的结构 | UTC 毫秒、事件截止序号 `ThroughSequence`、策略、配置与模型版本、测试标记。每档记录单元、区间下界、底价、库存状态、退避、禁用、是否可请求、缓存年龄及 `LoadId`。`CanRequest` 反映本地空闲和调度限制，采样不调用平台复核 |
| `SelectionReason`、`PredictedEcpm`、`TargetTier` | 选档原因、预测价和原始目标，关闭明细仍可记录 |
| `DecisionSummary` | 按值复制的标量摘要，包含决策时刻、国家、策略与配置版本、参考价、常规档、上探候选、跌幅及频次。与可选的候选列表独立 |

`ThroughSequence` 取采集器已开始分发的最后一条序号。若处理关闭事件 3 时又收到收益 4，收益仍在排队，此时同步发起的预测截止到 3。回放以快照截止序号为准。`DecisionSummary.BaseReady` 表示决策时的基准状态，展示机会的 `BaseReady`、`TargetReady`、`IsFirstOpportunity`、`FallbackReason` 表示选库存时的事实。模型独立读取 [19 项输入](Decision.md)。

### 首版明细校验和训练端关联

```mermaid
flowchart TD
    Files[本地 JSONL 分卷] --> Check{SchemaVersion 为整数 1<br/>且记录结构有效？}
    Receiver[授权训练接收器导出] --> Check
    Check -->|否| Error[报告文件和行号]
    Check -->|是| Reader[逐行按 EventId 核对重传]
    Reader -->|DecisionSelected| Index[按 DecisionId 建索引]
    Index -->|PredictionInput.ModelInput| Inputs[当时可见的 19 项输入]
    Index -->|Adopted| Result[采用状态与候选]
    Points[已展开广告点位] -->|decision_id| Current[本轮决策与展示]
    Points -->|load_decision_id| Source[实际库存来源]
    Index --> Current
    Index --> Source
```

[训练端读取器](../../Training/Dataset/decision_details.py) 要求 `DecisionSelected.Data` 同时包含 `PredictionInput` 和 `Adopted` 两个键，未采集的快照允许显式为 `null`。只有 `PredictionInput.ModelInput` 提供训练特征。两份快照都存在时，截止序号须满足 `0 ≤ 预测前 ThroughSequence ≤ 采用时 ThroughSequence < 决策事件 Sequence`。[Python 使用示例](../../Training/README.md)

## 先找对 ID

| 关联键 | 标识什么 | 何时变化 |
| --- | --- | --- |
| `DecisionId` | 当前正式采用的目标 | 每轮采用时变化。预测期间允许为空 |
| `LoadDecisionId` | 实际库存发单时所属决策 | 跨轮复用时仍保持原值 |
| `DecisionOrigin`、`LoadOrigin` | 两个时点各自的 `Id`、`Country`、`ConfigVersion`、`PolicyVersion`、`ModelVersion`、`IsProbe` | 在决策和发单时冻结。加载来源在占用后进入展示链，奖励、关闭、失败及迟到收入沿用同一份值 |
| `LoadId` | 一次真实加载及其库存 | 每次发单新建；自动重试用 `ParentLoadId` 指向上次失败 |
| `ShowId` | 一次进入采集流程的业务展示机会 | 每次请求新建，即使无库存也能记录 |
| `RevenueId` | 一次收益记录 | 不能假定与游戏既有收益事件共享 |
| `SessionId`、`Sequence`、`EventId` | 运行周期、周期内顺序、单条事件 | 同毫秒按序号区分，同一条事件分发到多个接收器时 ID 不变 |

同轮退档沿用 `DecisionId` 和原始 `TargetTier`，`ActualTier` 记录实际档位。`LowerTier` 发单获得新 `LoadId`，不算同档 `Retry`。梯度加载沿用原 `PredictedEcpm`，独立基准加载留空。低档可用不会把原目标的 `DecisionResolved` 改成成功。

`ShowSource` 记录实际动作。常规基准和梯度分别取 `Base`、`Normal`。当策略选择上探时，目标展示和基准兜底分别为 `Probe`、`ProbeFallback`，后续轮次复用该梯度为 `ReusedProbe`。`ShowRequested` 仅冻结当时已知的展示决策与游戏快照。实际选库存后才添加首次机会和复核状态，成功占用后才绑定库存加载来源。[跨轮时序与远程字段](../Analyzes/广告埋点对接.md)

## 按阶段查事件

| 来源 | 事件 | 读法 |
| --- | --- | --- |
| [决策与库存转换](../../SDK/Runtime/Tracking/AdLifecycleEvents.cs) | `DecisionSelected`、`DecisionResolved` | 采用目标与确认结果分开记录 |
| 发单 | `LoadRequested` → `LoadSucceeded` / `LoadFailed` | 复用请求不重复计数，等待中的请求还没有结果 |
| 维护 | `LoadRetryScheduled`、`LoadRetryCancelled`、`InventoryExpired` | 安排重试不等于已经再次请求 |
| [展示机会](../../SDK/Runtime/Tracking/AdShowOpportunity.cs) | `ShowRequested` → `ShowRejected` 或 `ShowSubmitted` | 提交时绑定已占用的实际单元与 `LoadId`，被拒时不伪造库存 |
| 展示会话 | `ShowSucceeded`、`ShowFailed`、`ShowClosed`、`RewardReceived` | 展示、结束和奖励是不同事实 |
| 收益 | `RevenuePaid`、`RevenueUnmatched` | 未匹配的收益不能分给最近一次展示 |

**对外映射**只看[数据组协议](../Analyzes/广告埋点对接.md)。内部保留多个 ID，不要求数据组接收全部内部字段。
