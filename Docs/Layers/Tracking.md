# Tracking · 把一次广告的事实关联起来

[架构总览](../Analyzes/广告SDK代码分层.md) · [AdTracker](../../SDK/Runtime/Tracking/AdTracker.cs) · [事件字段](../../SDK/Runtime/Tracking/Events/AdEvent.cs) · [事件类型](../../SDK/Runtime/Tracking/Events/AdEventType.cs)

`AdTracker` 将决策、加载、库存和展示回调按序分发。`Tracking/Firebase` 负责七点位字段和发送条件，`Tracking/Analytics` 从同一笔已归属的实收生成补充收入。初始化时由 [AdTrackingFactory](../../SDK/Runtime/Lifecycle/AdTrackingFactory.cs) 选择一次出口。

## 七个自动上报点位

SDK 初始化时由一个 `FirebaseEventSink` 自动发送七个广告点位。展示提交由 `ls_ad_opportunity` 的 `submitted` 状态记录。游戏业务点位按需走[公共上报入口](../../SDK/README.md#数据出口)。自定义 `Tracking.Sink` 接管整个广告出口。[埋点协议](../Analyzes/广告埋点对接.md)

```mermaid
flowchart TD
    Game["游戏业务层<br/>提供关卡、对局、版位信息"] --> Host["AdsManager<br/>绑定游戏数据与 Firebase 出口"]
    MAX["Platform · MAX Bidding<br/>提取广告信息与渠道响应"]

    subgraph Core["SDK/Runtime"]
        Decision["Decision · 决策<br/>提供预测 eCPM 和目标单元"]
        Flow["Flow · 流程<br/>管理展示机会和展示会话"]
        Inventory["Inventory · 库存<br/>管理加载 ID、结果和失败次数"]
        Tracking["Tracking · 事件采集<br/>关联请求、加载、展示和收益"]
        Contracts["Tracking/Events · IAdEventSink<br/>订阅广告事件"]
        Decision -->|预测价格与单元| Flow
        Decision -->|目标与选档结果| Tracking
        Flow -->|Base 独立、梯度串行| Inventory
        Inventory -->|每笔请求独立 LoadId、原决策和加载结果| Tracking
        Flow -->|ShowId、两份来源、展示、点击、奖励与收益| Tracking
        Tracking -->|收益等确认展示与首笔有效金额到齐后分发| Contracts
    end

    Host --> Flow
    MAX -.IAdPlatformCallbacks 加载结果.-> Flow
    Flow -->|原单元的加载终态| Inventory
    MAX -.IAdPresentation 展示、点击与收益.-> Flow
    Contracts -->|CanSend 通过后交付已确认的展示业务事件| Observe[Tracking.OnShowEvent]
    Observe -->|原 LoadId、ShowId 及事件字段| Game
    Contracts --> Local["本地 JSONL v1<br/>决策含预测输入与采用时状态"]
    Contracts -->|展示与收益| Features["Decision/Features<br/>本地推理历史"]
    Features -->|同格式历史快照| Next[下一轮 Decision]
    Contracts --> Select{配置 Tracking.Sink？}
    Select -->|是| Custom[自定义接收器]
    Select -->|否| Firebase["FirebaseEventSink<br/>统一映射七个广告点位"]
    Firebase -->|决策摘要和紧凑快照| Ready{Firebase 已就绪？}
    Ready -->|是| Pair[复查每条事件的授权]
    Ready -->|否，首轮已授权| Pending[每格式暂存一组参数]
    Pending -->|本次运行首次就绪| Pair
    Pair -->|同一 decision_id| Choice["ls_ad_decision"]
    Pair -->|同一 decision_id| Snapshot["ls_ad_snapshot"]
    Firebase --> Opportunity["ls_ad_opportunity"]
    Firebase --> Request["ls_ad_request"]
    Firebase --> Load["ls_ad_load"]
    Firebase --> Fail["ls_fail_display"]
    Firebase -->|已确认且唯一归属的实收| Impression["ad_impression"]
    Request --> BQ["Firebase Analytics → BigQuery"]
    Load --> BQ
    Fail --> BQ
    Choice --> BQ
    Snapshot --> BQ
    Opportunity --> BQ
    Impression --> BQ
    BQ --> Training[Training · 按决策关联]

    classDef core fill:#e8f5e9,stroke:#43a047,color:#17324d
    classDef data fill:#e3f2fd,stroke:#4285f4,color:#17324d
    classDef event fill:#fff3e0,stroke:#fb8c00,color:#604020
    classDef cloud fill:#f3e5f5,stroke:#9575cd,color:#493669
    class Decision,Flow,Inventory,Tracking,Contracts core
    class Game,Host,MAX,Local,Features,Training,Custom data
    class Firebase,Request,Load,Fail,Impression,Choice,Snapshot,Opportunity event
    class BQ cloud
```

`AdLifecycleEvents` 和 `AdShowOpportunity` 将回调转换为事件，`AdTracker` 通过 `IAdEventSink` 分发。图中 `Decision/Features` 是本地订阅方，与 JSONL 各自按配置启用。两者都不直接上传文件。MAX 的 Bidding 字段含义见[平台适配层](Platform.md)。

`AdShowOpportunity` 暂存早到的首笔收入，先发 `ShowSucceeded`，再按原到账时间发 `RevenuePaid`。本地事件处理顺序用 `Sequence` 核对，收入时间用 `TimestampUtc` 核对。未确认即结束时丢弃暂存值，确认过的会话保留迟到收入的关联。统计读取、上探登记和点位共用初始化时绑定的 UTC 毫秒时钟。

`AdFlow` 在首轮选档前自动绑定标量摘要。内置模型版本由 `Init` 读取，在决策摘要、预测前和采用时快照、决策来源中统一使用。自定义模型版本取 `Tracking.ModelVersion`。`AdDecision` 从已有的宿主输入复制国家特征，`AdLifecycleEvents` 在正式采用时与目标一起发布。常规末价回退只在 `reference_ecpm` 记录参考价。`ShowRequested` 到 `ShowClosed` 的各次状态变化沿用同一 `ShowId`。详见[点位协议](../Analyzes/广告埋点对接.md)。

## Firebase 出口

`new FirebaseEventSink(log)` 将七个点位交给同一个发送方法。主文件处理[请求、加载、失败和收益](../../SDK/Runtime/Tracking/Firebase/FirebaseEventSink.cs)，同一类的[策略文件](../../SDK/Runtime/Tracking/Firebase/FirebaseEventSink.Strategy.cs)处理决策、快照和展示机会。快照与渠道响应分别由[快照编码器](../../SDK/Runtime/Tracking/Firebase/FirebaseSnapshotEncoder.cs)和[响应编码器](../../SDK/Runtime/Tracking/Firebase/NetworkResponseEncoder.cs)生成。每条事件独立处理发送异常。

**首轮暂存**只由托管运行时对默认 `FirebaseEventSink` 启用。Firebase 依赖检查尚未成功时，各格式首次正式选档先检查 `Tracking.CanSend`。允许时保存已经编码的摘要和快照，拒绝时该格式的首轮位置也随之关闭。每次运行最多保存插屏、激励各一组标量参数。首次就绪后先取出并清空待发集合，再通过公共发送入口逐条尝试。退出时释放待发数据。后续决策及其他事件沿用即时发送规则。[启动回归](../../Test/AI.Test/Tracking/StartupDecisionTest.cs)

[UnityFirebaseReporter](../../SDK/Runtime/Tracking/Firebase/UnityFirebaseReporter.cs) 在每次发送前检查 `FirebaseReady` 与 `Tracking.CanSend`。公共入口 `FirebaseReporter` 和默认广告出口使用同一个接收器。原生调用只经 [IFirebaseAnalytics](../../SDK/Runtime/Platform/Contracts/IFirebaseAnalytics.cs) 进入 [FirebasePlatform](../../SDK/Runtime/Platform/Firebase/FirebasePlatform.cs)。`null` 参数值省略，布尔值转 1/0，整数转 `long`，浮点转 `double`。公共入口遇到参数超过 25 个、名称超长、字符串超过 100 字符、类型不支持或数值非有限时跳过整条事件并告警。

开启 `Tracking.LocalFiles` 后，`UnityFirebaseReporter` 在默认出口的 `IFirebaseAnalytics.LogEvent` 正常返回时通过 `AdsLog.Info` 打印本地调用记录。仅保留对应点位名、已知的 `ad_format` 和可用的 SDK 匿名关联键。过滤、调用失败和自定义广告出口由各自实际处理结果决定。观测台据此与本地事件核对，Firebase 入库情况由分析平台确认。[点位与回调核对](../Tools/AdsMonitor.md#怎么判断-sdk-是否正常)

## 全屏与 Banner 收入

```mermaid
flowchart TD
    Full[AdShowOpportunity] -->|原展示首次有效实收| Tracker[AdTracker]
    Tracker -->|RevenuePaid| Choice{配置自定义 Sink 吗}
    Banner[BannerFlow] -->|已展示素材首笔有效实收| Choice
    Choice -->|是| Custom[自定义出口]
    Choice -->|否| Event[FirebaseEventSink]
    Event -->|单次标准收入| Normal[ad_impression]
    Event -->|配置 Revenue| Extra[AdRevenueMapper]
    Extra -->|归因就绪且金额为正| Adjust[AdjustPlatform]
    Extra -->|Firebase 允许时| Single[Ad_Impression_Revenue]
    Single -->|受理的正金额| Total[AdRevenueAccumulator]
    Total -->|达到阈值交付全额| Threshold[Total_Ads_Revenue_001]
    Total -->|保存未达阈值余额或清零| Store[Storage/KeyValue]
```

全屏通过 `IAdEventSink` 投递，Banner 直接调用所选出口的 [IBannerRevenueSink](../../SDK/Runtime/Tracking/IBannerRevenueSink.cs)。自定义接收器需要接收两者时实现两个接口，负责自己的上报与去重。默认出口的补充收入由 `AdsConfig.Revenue` 启用。Ant 使用原有 `tmp_value` 键和 0.01 USD 阈值。例如先后受理 0.006、0.005、0.002 USD 时，阈值事件只发送一次 0.011 USD，随后余额为 0.002 USD。[映射](../../SDK/Runtime/Tracking/Analytics/AdRevenueMapper.cs) · [累计器](../../SDK/Runtime/Tracking/Analytics/AdRevenueAccumulator.cs) · [回归](../../Test/AI.Test/Tracking/AdRevenueTest.cs)

## 快照订阅与本地 JSONL v1

`AdTrackingFactory.Create` 在初始化时通过 `AdsLog.Info` 记录本轮实际采用的 `Tracking.LocalFiles=True/False`。该值包含构建默认值和宿主显式设置的最终结果。观测台分别显示开关状态、创建或写入失败以及实际读到的分卷，完整选档只使用本次运行的 `DecisionSelected`。[构建与排查](../Tools/AdsMonitor.md#直接查看选档决策)

`AdTracker` 根据接收器声明绑定 [AdSampleCapture](../../SDK/Runtime/Flow/Sampling/AdSampleCapture.cs)。默认策略出口通过 `ICompactSnapshotSink` 订阅预测前输入及两次库存观察。[FirebaseSnapshotEncoder](../../SDK/Runtime/Tracking/Firebase/FirebaseSnapshotEncoder.cs) 在正式选档时提取最多 24 个标量。底价回调仅供本地 JSONL 或自定义 `IAdDecisionSnapshotSink` 的完整明细使用。两类订阅同时启用时共享一次采样，只有普通接收器或统计时跳过候选遍历。[本地文件写入](Storage.md)

本地调试文件 `AdEvent.SchemaVersion` 为整数 `1`，每个内部事件一行。

| 字段 | 读取约定 |
| --- | --- |
| `SchemaVersion`、`SessionId`、`EventId`、`Sequence`、`TimestampUtc` | 逐行校验 `SchemaVersion=1`，按完整 `EventId` 去重。`Sequence` 只在同一运行周期内排序，时间为 UTC 毫秒 |
| `EventType`、`Format` | JSONL 顶层使用名称字符串。`AdEventType` 在代码中从 1 连续编号，`InventoryExpired` 为 8，`ShowRequested` 为 9。`Data` 内部枚举按数值序列化，例如 `ModelInput.Format` 的 `0` 为 `INTER`，`1` 为 `REWARDED` |
| `Data` | [生命周期数据](../../SDK/Runtime/Tracking/Events/AdEvent.cs)。`DecisionSelected` 提供选档摘要和两个采样时点，后续事件通过 ID 关联。未知或未发生的事实保留空值 |
| `RecentShows[].Source`、`ShowSource` | `0` 未知、`1` 普通基准、`2` 常规梯度、`3` 上探高档、`4` 上探基准兜底、`5` 复用上探梯度、`6` 上探失败后原常规档。已结算用 `RevenueUsd` 非空判断，`RevenueUtcMs` 是收入到达时间 |

| `DecisionSelected` 字段 | 记录内容 |
| --- | --- |
| `PredictionInput` | 预测前候选、规范化的 8 项宿主输入 `Context`、实际传给模型的 19 项 `ModelInput`、同格式 `RecentShows`。跳过推理时仅保留采样时点与候选 |
| `Adopted` | 采用结果时的候选。异步期间新到的库存只出现在这个时点 |
| 两个时点共用的结构 | UTC 毫秒、事件截止序号 `ThroughSequence`、策略、配置与模型版本、测试标记。每档记录单元、区间下界、底价、库存状态、退避、禁用、是否可请求、缓存年龄及 `LoadId`。`CanRequest` 反映本地空闲和调度限制，采样不调用平台复核 |
| `SelectionReason`、`PredictedEcpm`、`TargetTier` | 选档原因、原始预测价 P 和原始目标，关闭明细仍可记录。上探 H 和退回的 N 共享 P |
| `DecisionSummary.ReferenceEcpm`、`LatestEcpm`、`ProbeEcpm` | 查常规档的参考价、最新确认展示实收 C、提档判定价 S。上探时参考价为 P，最新展示待结算时 C 留空 |
| `DecisionSummary` | 按值复制的标量摘要，包含决策时刻、国家、策略与配置版本、参考价、常规档、上探候选、跌幅及频次。与可选的候选列表独立 |

`ThroughSequence` 取采集器已开始分发的最后一条序号。若处理关闭事件 3 时又收到收益 4，收益仍在排队，此时同步发起的预测截止到 3。回放以快照截止序号为准。`DecisionSummary.BaseReady` 表示决策时的基准状态，展示机会的 `BaseReady`、`TargetReady`、`IsFirstOpportunity`、`FallbackReason` 表示选库存时的事实。模型独立读取 [19 项输入](Decision.md)。

### BigQuery 决策取数

```mermaid
flowchart TD
    BQ[BigQuery · 按匿名安装和 SDK 运行分组] --> D[ls_ad_decision]
    BQ --> S[ls_ad_snapshot]
    D -->|决策主行| Join[按 decision_id 左关联]
    S -->|校验版本、解码两段库存和展示历史| Join
    BQ --> L[ls_ad_request 与 ls_ad_load]
    L -->|ad_unique_id| Load[真实请求及可选结果]
    Load -->|发单 decision_id| Join
    BQ --> O[ls_ad_opportunity 与 ls_fail_display]
    O -->|阶段按 event_id 去重| Show[按 show_id 合并机会]
    BQ --> R[ad_impression]
    R -->|revenue_id 去重| Show
    Load -->|实际 ad_unique_id| Show
    Show -->|展示 decision_id，保留 load_decision_id| Join
    Join --> Dataset[decisions.parquet 与快照匹配率]
```

[训练入口](../../Training/Dataset/Decisions/decisions.py) 从七个远程点位恢复每轮决策。模型特征只取决策中的国家和格式及快照中的 17 项实际输入。`inventory_adopted`、真实请求、展示和收益单独存放。缺快照、无发单、无展示或暂无收入都保留决策。[命令与字段](../../Training/README.md)

## 先找对 ID

| 关联键 | 标识什么 | 何时变化 |
| --- | --- | --- |
| `DecisionId` | 当前正式采用的目标 | 每轮采用时变化。预测期间允许为空 |
| `LoadDecisionId` | 实际库存发单时所属决策 | 跨轮复用时仍保持原值 |
| `DecisionOrigin`、`LoadOrigin` | 两个时点各自的 `Id`、`Country`、`ConfigVersion`、`PolicyVersion`、`ModelVersion`、`IsProbe` | 在决策和发单时冻结。加载来源在占用后进入展示链，奖励、关闭、失败及迟到收入沿用同一份值 |
| `LoadId` | 一次真实加载及其库存 | 每次发单新建；自动重试用 `ParentLoadId` 指向上次失败 |
| `ShowId` | 一次进入采集流程的业务展示机会 | 每次请求新建，即使无库存也能记录 |
| `RevenueId` | 一次收益记录 | 由 SDK 分配，训练端按此键去重 |
| `SessionId`、`Sequence`、`EventId` | 运行周期、周期内顺序、单条事件 | 同毫秒按序号区分，同一条事件分发到多个接收器时 ID 不变 |

同轮最多两笔梯度请求。常规退一档用 `LowerTier`，上探 H 失败后回到 N 用 `ProbeNormal`。两者沿用 `DecisionId`、原始 `TargetTier` 和 `PredictedEcpm`，按实际档位写 `ActualTier`，分配新 `LoadId`。只有同档 `Retry` 使用 `ParentLoadId`。独立基准加载的预测价留空。原目标的 `DecisionResolved` 仍记录失败。

`ShowSource` 记录实际动作。常规基准和梯度分别取 `Base`、`Normal`。上探轮展示 H、N、Base 分别为 `Probe`、`ProbeNormal`、`ProbeFallback`，下一轮的 `last_probe_result` 分别为 `Displayed`、`NormalFallback`、`Fallback`。跨轮复用 H 或 N 记 `ReusedProbe`。`ShowRequested` 冻结展示决策与游戏快照，选库存后添加首次机会和复核状态，占用后绑定原加载来源。[跨轮时序与远程字段](../Analyzes/广告埋点对接.md)

`IsFallback` 表示梯度目标实际展示了 Base。因基准估值更高选择 Base 时记录 `HigherBaseValue`，梯度在途时记录 `InFlightAtShow`，两次明确失败后记录 `LoadFailed`。未实际复核原目标时 `TargetReady` 为空。

`is_probe=1` 表示已选中目标。统计实际发单时再匹配 `decision_id` 和 `actual_tier=probe_tier`。只有高档 H 的 `request_time_ms` 与本地 `Probe.Starts` 共用取得加载权时的 UTC 毫秒。基准的补货与重试独立于梯度额度。

上探没有正常关闭时，下一轮恢复备货的发单原因为 `ProbeRecovery`。正常关闭后的备货记 `Closed`。最近一次真实上探的结束原因取 `last_probe_result`，只选中、未发单的动作不会覆盖它。

## 按阶段查事件

| 来源 | 事件 | 读法 |
| --- | --- | --- |
| [决策与库存转换](../../SDK/Runtime/Tracking/AdLifecycleEvents.cs) | `DecisionSelected`、`DecisionResolved` | 采用目标与确认结果分开记录 |
| 发单 | `LoadRequested` → `LoadSucceeded` / `LoadFailed` | 复用请求不重复计数，等待中的请求还没有结果 |
| 维护 | `LoadRetryScheduled`、`LoadRetryCancelled`、`InventoryExpired` | 安排重试不等于已经再次请求 |
| [展示机会](../../SDK/Runtime/Tracking/AdShowOpportunity.cs) | `ShowRequested` → `ShowRejected` 或 `ShowSubmitted` | 提交时绑定已占用的实际单元与 `LoadId`，被拒时不伪造库存 |
| 展示会话 | `ShowSucceeded`、`ShowClicked`、`ShowFailed`、`ShowClosed`、`RewardReceived` | 点击事件单独保留 `ClickIndex` 与 `ShowDurationMs`。`ShowClosed` 计时截止在隐藏时刻，单帧内补报的 `RewardReceived` 可晚于关闭，同属原 `ShowId` |
| 收益 | `RevenuePaid`、`RevenueUnmatched` | 未匹配的收益不能分给最近一次展示 |

**对外映射**只看[数据组协议](../Analyzes/广告埋点对接.md)。内部保留多个 ID，不要求数据组接收全部内部字段。
