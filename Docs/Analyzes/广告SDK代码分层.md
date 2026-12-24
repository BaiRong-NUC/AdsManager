# 广告 SDK 代码分层

游戏通过 `AdsManager.Init(config)` 接入。Unity 包位于 [SDK](../../SDK/README.md)，运行时代码编入 `AdsManager` 程序集。

| 要查什么 | 文档 |
| --- | --- |
| 七个上报点位、手机存档、BigQuery 决策取数及关联 ID | [广告埋点对接与本地数据](广告埋点对接.md) |
| 19 项输入分别由谁提供、如何计算 | [训练与推理特征对照](PixelAntsColony-数据维度对齐.md) |
| 常规选档、美国插屏上探、失败退档及训练标签 | [MAX 变现策略与上探 V1](AppLovin-MAX-广告变现策略总结.md) |
| 当前进度、下一项开发任务、验收用例 | [SDK 改造任务表](插屏主动上探V1任务表.md) |
| 历史收益、价格变化和模型误差 | [收益与特征分析](PixelAntsColony-30天广告特征分析.md) |

## 整体架构

从 Ant 的角度看，配置、对局和业务条件进入 SDK，平台状态和展示结果返回游戏。实线标注请求或输入，虚线标注返回值、事件或回调。箭头描述运行时数据方向，源码依赖由下方表格里的接口限定。

### 初始化与平台接入

```mermaid
flowchart TD
    Boot[AntAppBootstrapper] -->|Gate 开放后提交 AdsConfig| Host[AdsManager.Init]
    Host -->|配置与平台接口| Factory[Lifecycle · AdTrackingFactory]
    Factory -.采集器、统计与收入出口.-> Host
    Host -->|启动配置、时钟与接收器| Runtime[Lifecycle · AdSdkRuntime]
    Runtime -->|第 0 帧发起检查| Firebase[FirebaseBootstrap]
    Runtime -->|第 5 帧启动| Adjust[AttributionBootstrap]
    Runtime -->|第 10 帧启动或复用| Max[MaxSdkLifecycle]
    Firebase -.依赖、远程配置与错误.-> Runtime
    Adjust -.归因就绪或失败.-> Runtime
    Max -.国家、地理区域、ATT 和就绪状态.-> Runtime
    Runtime -.状态变化.-> State[AdSdkState]
    State -.OnStateChanged.-> Game[Ant 游戏配置与页面]
    Runtime -->|MAX 首次就绪后第 5 帧| Banner[BannerFlow · 创建隐藏视图]
    Runtime -->|同一帧开放全屏流程| Full[AdFlow · 首轮选档与预加载]
    Full -->|各格式正式选档，经 AdTracker 分发| Sink[FirebaseEventSink · 默认出口]
    Runtime -.首次 FirebaseReady 或退出.-> Sink
    Sink -->|首轮已获授权且依赖待就绪| Pending[按格式暂存一组已编码的摘要和快照]
    Pending -->|就绪时复查授权后尝试一次| Report[UnityFirebaseReporter]
    Sink -->|已就绪时直接投递| Report
    Game -->|显隐意图| Banner
    Banner -->|创建、显隐、暂停刷新后重试| BannerView[MaxBannerPlatform]
    BannerView -.加载结果与网络失败分类.-> Banner
    Banner -.可见性与布局高度.-> Game
    Game -->|展示请求与对局快照| Full
    Full -.插屏结束或激励三态.-> Game
```

[Ant 单入口与验收](Ant接入新广告SDK第二阶段方案.md) · [平台调用与帧序](../Layers/Lifecycle.md) · [公开类型迁移](../../SDK/README.md#公开类型迁移)

### 选档、库存与采集

```mermaid
flowchart TD
    Game[游戏] -->|配置、对局、版位| Host[AdsManager]
    Host -->|预加载、就绪预览、展示请求| Flow[Flow · 备货与展示]
    Flow -.库存预览与展示提交结果.-> Host
    Host -.就绪状态与提交结果.-> Game
    Flow -.插屏结束或激励最终结果.-> Game
    Host -->|按格式传入开关、单元表和价格分界| Config[AdFlowConfig / AdUnitConfig]
    Config -->|有效梯度与底价顺序确认| Decision[Decision · 选档]
    Host -->|初始化时选择预测入口| Bind{显式设置 Model？}
    Bind -->|是| Custom[宿主委托]
    Bind -->|否，有有效梯度| Resource[Resources/AdsManager/model.bytes]
    Resource -->|启动时读取一次| Local[EcpmPredictor · 共享只读参数]
    Custom -->|AdTierModel| Decision
    Local -->|AdTierModel 和文件版本| Decision
    Host -->|传递 ModelContext 委托| Decision
    Game -->|设备信息、前景时钟、UTC 活动与结算| AntFeatures[AntAdFeatures]
    Host -.MAX 国家码.-> Read[AntAdConfigSource.ReadModelContext]
    AntFeatures -->|三项设备字段和四项游戏统计| Read
    Decision -->|推理前调用一次| Read
    Read -.本轮八项宿主输入.-> Decision
    Features[Decision/Features] -->|同格式历史| Decision
    Decision -->|先按预测价 P 冻结 N| Policy[AdProbePolicy · 实收连跌和频控]
    Policy -.最新实收 C 计算 S 和候选 H.-> Decision
    Flow -->|格式、选档或退档请求| Decision
    Decision -.原始目标、唯一后备档与参考价.-> Flow
    Flow -->|按格式声明需求、请求占用| Inventory[Inventory · 单独维护 Base，串行加载梯度]
    Inventory -.库存估值、占用结果、复核状态或明确加载失败.-> Flow
    Decision -->|H 高于冻结的 N 时复核| Flow
    Flow -->|复核 Base、检查 N 和 H| Inventory
    Inventory -.复核结果.-> Flow
    Flow -.允许或跳过.-> Decision
    Inventory -->|格式、单元和唯一 LoadId| Platform[Platform · MAX Bidding]
    Platform -.IAdPlatformCallbacks 返回加载结果.-> Flow
    Flow -->|转交加载回调，核验原请求| Inventory
    Inventory -->|就绪查询| Platform
    Platform -.就绪状态.-> Inventory
    Flow -->|IAdPresenter 提交展示| Platform
    Platform -.IAdPresentation 返回确认、点击、奖励、关闭与收益.-> Flow
```

```mermaid
flowchart TD
    Decision[Decision] -->|决策事件| Tracking[Tracking · 关联与分发]
    Inventory[Inventory] -->|加载、重试与过期| Tracking
    Flow[Flow] -->|展示机会、点击、奖励及原会话首笔有效收入| Tracking
    Tracking -->|已授权的展示、点击、正常关闭与已归属收益| Observe[Tracking.OnShowEvent]
    Observe -->|实际 LoadId、ShowId 和原会话数据| Game[游戏]
    Inventory -->|取得上探高档 H 加载权| Gate[Flow · AdProbeRound]
    Gate -->|登记真实发单与机会结果| Features
    Features -.登记成功或拒绝.-> Gate
    Gate -.是否允许发单.-> Inventory
    Tracking -->|提交、确认、关闭、失败及确认后的收益| Features[Decision/Features · 分格式统计]
    Features -->|三笔确认展示、十笔已结算价格、归属和上探额度| Store[Storage · 统计 JSON v1]
    Store -.启动时按格式读取.-> Check{首版统计存档有效？}
    Check -->|是，恢复历史| Features
    Check -->|否，从空历史开始| Features
    Features -->|历史快照| Next[下一轮 Decision]
    Next -->|复用实际 19 项输入和三次展示| Tracking
    Flow -->|预测前与采用时的库存| Tracking
    Tracking -->|可选调试明细| Local[Storage · JSONL v1]
    Factory[Lifecycle · AdTrackingFactory] -->|启动时记录实际 Tracking.LocalFiles| Receipt
    Tracking --> Remote{配置 Tracking.Sink？}
    Remote -->|否| Mapping[FirebaseEventSink]
    Remote -->|是| Custom[自定义接收器]
    Mapping -->|同键快照数据| Encode[FirebaseSnapshotEncoder]
    Encode -.快照参数.-> Mapping
    Mapping -->|七个点位| Reporter[UnityFirebaseReporter]
    Game[游戏] -->|业务事件| Public[FirebaseReporter]
    Public -->|转交当前接收器| Reporter
    Reporter -->|就绪且允许时提交| Native[Platform/Firebase · FirebasePlatform]
    Native -->|校验后的标量字段| Firebase[Firebase Analytics]
    Native -.调用正常返回.-> Reporter
    Reporter -->|默认广告出口且开启 LocalFiles 时记录点位名及关联键| Receipt[AdsLog · 客户端日志]
    Receipt -->|明细开关和点位调用记录| Monitor[AdsMonitor · 选档与埋点核对]
    Local -->|本地事件| Monitor
    Firebase -->|配置导出后| BQ[BigQuery]
    BQ -->|按运行返回七个点位| Join[Training · 按决策 ID 关联]
    Join -->|每个正式决策一行| Dataset[decisions.parquet]
    BQ -->|历史展示实收| Impressions[Dataset · Impressions]
    Impressions -->|同格式历史和标签| Prepare[Ecpm · Prepare]
    Prepare -->|开发集| Train[Train 与 Evaluate]
    Prepare -->|锁定模型后测试| Train
    Train -->|已测试模型| Export[Export · 二进制模型 model.bytes]
```

**每种格式每轮最多预测一次。** 宿主提供 8 项，Flow 提供广告格式，Decision 从 `IAdStatisticsReader` 读取同格式历史并计算 10 项特征。内置模型按文件顺序使用其中 9 项，输出下一次同格式展示的美元 eCPM。最新展示待结算或模型不可用时用同格式最近已结算价，无有效价格时用 Base。上探仍由最近三次普通展示决定。正常关闭后读取新的内存快照。`Lifecycle` 只编排 Firebase、Adjust、MAX 初始化与状态快照，`Flow`、`Decision`、`Inventory` 不感知厂商初始化；`Storage` 保存统计摘要、调试明细与首次版本键值；`Utils` 为各模块提供日志、帧调度与超时调度。

## 按职责读代码

| 模块 | 输入 | 输出 |
| --- | --- | --- |
| [AdsManager](../../SDK/README.md#初始化与展示) | 游戏配置、对局、版位、生命周期 | 初始化受理与幂等、状态快照、库存预览、预加载与展示请求，提供 Unity 单帧等待并向游戏转交结果 |
| [Lifecycle](../Layers/Lifecycle.md) | 配置、平台适配器、调度器、本地存储 | 组装接收器，按帧推进初始化，发布 `AdSdkState`，MAX 就绪后创建 Banner 并启动全屏预加载 |
| [Contracts](../../SDK/Runtime/Contracts/) | 展示上下文、发单原因、加载计划及结果 | 对局快照与库存关联的共享数据，随原 `.meta` 移动 |
| [Flow](../Layers/Flow.md) | 版位、选档结果、库存估值与平台回调 | 备货、选库存、展示会话和激励结果。`Flow/Banner` 另管单视图显隐、刷新及有显示意图时的网络重试 |
| [Decision](../Layers/Decision.md) | 19 项特征、价格分界、单元表 | 参考价、原始目标、唯一后备档和当前单元 ID |
| [Inventory](../Layers/Inventory.md) | 备货需求、就绪查询、加载结果 | 按格式串行发单与计次、跨轮复用库存、失败通知、维护任务 |
| [Tracking](../Layers/Tracking.md) | 决策、加载、展示和收益 | 带关联 ID 的事件，分发给已配置的接收器 |
| [Platform](../Layers/Platform.md) | 启用格式、已登记单元、加载与展示请求、平台初始化配置 | MAX 加载、展示、点击、奖励、结束与收益回调；Firebase 与 Adjust 的初始化、Remote Config、归因和状态映射 |
| [Storage](../Layers/Storage.md) | 统计摘要、可选事件明细、首次版本等本地键 | 本地 JSON、JSONL 与 PlayerPrefs 键值 |
| [Training](../../Training/README.md) | Firebase 的 BigQuery 导出表、历史展示样本 | 按决策关联的 Parquet、快照匹配率、离线 eCPM 模型包与评估报告 |
| [Utils](../Layers/Utils.md) | 帧、延迟与日志调用 | 主线程帧调度、延迟投递、取消与统一日志 |

### 依赖怎么划分

`SDK/Runtime` 下的九个目录编入同一 [AdsManager.asmdef](../../SDK/Runtime/AdsManager.asmdef)。分层主要约束 C# 类型引用和资源归属。以下五处可以从调用方一路查到实现。

| 谁需要数据或能力 | 经由什么接口 | 实现或数据来源 |
| --- | --- | --- |
| Flow、Inventory 申请加载和展示 | [IAdLoader](../../SDK/Runtime/Platform/Contracts/IAdLoader.cs)、[IAdPresenter](../../SDK/Runtime/Platform/Contracts/IAdPresenter.cs) | MAX 适配器接收请求，加载结果经 [IAdPlatformCallbacks](../../SDK/Runtime/Platform/Contracts/IAdPlatformCallbacks.cs) 返回，单次展示回调交给 [IAdPresentation](../../SDK/Runtime/Platform/Contracts/IAdPresentation.cs) |
| Flow、Inventory 和 Tracking 传递快照 | [AdShowContext](../../SDK/Runtime/Contracts/AdShowContext.cs)、[AdLoadContext](../../SDK/Runtime/Contracts/AdLoadContext.cs)、[AdLoadResult](../../SDK/Runtime/Contracts/AdLoadResult.cs)、[AdLoadReason](../../SDK/Runtime/Contracts/AdLoadReason.cs) | 游戏给出对局，流程给出目标，库存保留真实发单来源 |
| Decision 读取历史与登记上探 | [IAdModelHistory](../../SDK/Runtime/Decision/Data/AdTierModelInput.cs)、[IAdProbeLedger](../../SDK/Runtime/Decision/Features/IAdProbeLedger.cs) | `Decision/Features` 维护历史，由 `Storage/Statistics` 实现其 [IAdStatisticsStore](../../SDK/Runtime/Decision/Features/IAdStatisticsStore.cs) |
| 选档发布结果、多个模块接收事件 | [IAdDecisionEvents](../../SDK/Runtime/Tracking/Events/IAdDecisionEvents.cs)、[IAdEventSink](../../SDK/Runtime/Tracking/Events/IAdEventSink.cs) | Tracking 生成并分发事件，历史、本地文件和远端各自消费 |
| 采集器发送数据 | [AdTrackingFactory](../../SDK/Runtime/Lifecycle/AdTrackingFactory.cs)、[IFirebaseAnalytics](../../SDK/Runtime/Platform/Contracts/IFirebaseAnalytics.cs) | Lifecycle 选择出口，Tracking 映射字段，Platform 完成厂商调用。Banner 与全屏共用本轮选定的收入出口 |

游戏的单元、梯度、AB、购买和奖励策略见 [Ant 方案](Ant接入新广告SDK第二阶段方案.md)。公开 API 和调用方命名空间见 [SDK 接入](../../SDK/README.md#公开类型迁移)。

Ant 的 `AntAdsService` 负责插屏间隔和页面回调，`IAPService` 同步旧标记与钱包去广告权益。`LifeView` 提交补给广告时清空对局上下文，收到 `Rewarded` 后由 `LifeService` 先结算自然恢复，再返回实际补充条数。验收脚本在独立 Unity 工程中保留 `AdsManagerBackend`、Flow、库存和事件映射，用本地平台注入加载、展示、收益和商店交付。[版位回放](Ant接入新广告SDK第二阶段方案.md#95-生命补给与礼包回放)

## 常规轮的兜底展示

`AdsConfig` 和 `AdFlowConfig` 默认开启 `LowerOnLoadFailure`。常规首档明确失败后只退相邻一档，P5 失败直接用 Base。关闭时最多同档重试一次。每轮梯度请求总数最多两笔，Base 独立退避。

```mermaid
sequenceDiagram
    participant F as Flow
    participant D as Decision
    participant I as Inventory
    participant P as 广告平台
    Note over F,D: 托管入口在 MAX 就绪后第 5 帧开始首次备货
    F->>D: 首轮选档，按需读取国家和同格式历史
    D-->>F: 预测价与 P95，冻结后备 P85
    F->>I: 先保基准，再备目标
    I->>P: 加载 Base L1 和 P95 L2
    P-->>I: L1 成功
    Note over I,P: L2 在途时只可用 L1 垫播
    P-->>I: L2 明确加载失败
    I-->>F: 首档失败，剩余一笔
    F->>D: 取唯一后备档
    D-->>F: P85，沿用原决策与预测价
    F->>I: 请求 P85
    I->>P: 加载 P85 L3
    P-->>I: L3 明确加载失败
    I-->>F: 本轮梯度次数用尽
    F->>D: 切换至 Base
    D-->>F: 复用已有基准需求
    F->>I: 展示机会 S1，申请基准
    I-->>F: 复核后占用 L1，返回基准状态和加载来源
    F->>P: 提交绑定 L1 的展示会话
    P-->>F: 确认展示、关闭
    F->>D: 开始下一轮
    P-->>F: 可归属的迟到收益仍记入 S1 / L1
```

本例 `TargetTier` 保留 P95 的档号 11，`ActualTier` 为 Base 的档号 1，`IsFallback` 为真，`FallbackReason=LoadFailed`。展示与收益的 `ad_unique_id` 取 `L1`。跨轮复用时，[AdDecisionOrigin](../../SDK/Runtime/Decision/Data/AdDecisionOrigin.cs) 分别固定展示决策和发单来源的地区及版本。[展示机会字段表](广告埋点对接.md)

## 上探轮的兜底展示

[AdDecision](../../SDK/Runtime/Decision/AdDecision.cs) 先按 P 冻结 N，再由 [AdProbePolicy](../../SDK/Runtime/Decision/Probing/AdProbePolicy.cs) 评估实际连续展示、`S = C × 1.25` 和频控。仅当 `H = min(Tier(S), N + 1)` 高于 N 时，[AdPreloadFlow](../../SDK/Runtime/Flow/Preload/AdPreloadFlow.cs) 才复核库存并绑定 [AdProbeRound](../../SDK/Runtime/Flow/Preload/AdProbeRound.cs)。H 取得加载权后登记一次上探。首次机会前 H 明确加载失败且上探仍有效时，同轮请求原常规档 N。N 再失败用 Base。常规退档开关只作用于普通请求。[完整时序](广告埋点对接.md#跨轮兜底示例)

梯度在途时用 Base。换轮后库存模块保留原请求，成功复用原库存，失败后再执行最新需求。两份库存均就绪时，Flow 按有效的单次美元估值从高到低复核，估值缺失或相等时优先梯度。每次机会只提交一份库存。[展示流程图](../Layers/Flow.md#展示顺序)

## 平台与采集接口

`AdsManager.Init(config)` 由 `AdSdkRuntime` 统一调度 Firebase、Adjust 与 MAX 初始化，平台调用分别封装在 `Platform/Firebase`、`Platform/Attribution` + `Platform/Adjust`、`Platform/Max` 中；游戏业务代码不再直接初始化第三方 SDK 或引用 Adjust 类型。Firebase 依赖成功后默认自动采集与 `FirebaseReporter` 生效，Adjust 初始化成功后归因与事件生效，不新增分析同意弹层或停采开关。详见 [Lifecycle](../Layers/Lifecycle.md) 和 [初始化与平台接入](../../SDK/README.md#sdk-托管初始化)。

插屏和激励共用一个 `AdShowFlow`。`IsInterstitialReady()` 和 `IsRewardedReady()` 只预览现有库存，`TryShow` 记录机会并复核全屏状态和库存。MAX 适配器只订阅已启用的格式，在解析响应前核对已登记的单元。[展示提示与全屏互斥](../../SDK/README.md#展示提示与全屏互斥)

`IAdLoader.Load` 统一接收格式、单元和 `LoadId`，库存根据平台的 `ReturnsLoadId` 校验成功与失败回调。[平台时序](../Layers/Platform.md#平台接口)

MAX 激励先隐藏时，适配器通过 `AdsManager` 提供的 `Awaitable.NextFrameAsync()` 等待一帧。`AdShowSession` 在隐藏时记录 `ShowClosed`，在结算时根据首次有效奖励及关闭原因返回 `Rewarded`、`Dismissed` 或 `Failed`。游戏只处理一次 `onResult`。[激励结果](../../SDK/README.md#激励结果)

MAX 适配器按会话匹配收入，`AdShowSession` 只接收首笔有效回调，`AdShowOpportunity` 等展示确认与金额都到达后分发一次 `RevenuePaid`。未确认即关闭或失败时，平台释放待匹配记录，统计清理该 `ShowId`。已确认的迟到收入沿用原对局和库存。[展示时序](../Layers/Flow.md#展示顺序)

`AdTracker` 分发内部事件。本地 JSONL 按事件名保存，默认 `FirebaseEventSink` 将决策、快照、请求、加载、展示机会、失败及实收映射到七个点位。`UnityFirebaseReporter` 按 `FirebaseReady` 和 `Tracking.CanSend` 判断能否提交。游戏的 `FirebaseReporter.LogEvent` 也复用这个接收器。自定义 `Tracking.Sink` 接管默认广告出口，需接收 Banner 时同时实现 `IBannerRevenueSink`。[上报流程](../Layers/Tracking.md#七个自动上报点位)
