# 广告 SDK 代码分层

**Unity 包位于 [SDK](../../SDK/README.md)，运行时代码编入一个 `AdsManager` 程序集。** 游戏通过 `AdsManager.Init(config)` 接入。决策、流程、库存、采集各自维护业务逻辑，平台和存储处理外部依赖。模拟平台只参与离线测试。

## 整体架构

箭头从发送方指向接收方。实线传递请求或数据，虚线返回结果或回调。第一张图看广告怎么运行，第二张图看历史如何进入下一轮决策。图中的 AdsManager 负责组装依赖，游戏传入的回调由 Flow 在会话结束或发奖时调用。

```mermaid
flowchart TD
    Game[游戏] -->|配置、对局、版位| Host[AdsManager]
    Host -->|预加载、展示请求| Flow[Flow · 备货与展示]
    Flow -.奖励与结束回调.-> Game
    Host -->|模型、宿主数据、价格分界和单元表| Decision[Decision · 选档]
    Features[Decision/Features] -->|同格式历史| Decision
    Flow -->|格式、选档或退档请求| Decision
    Decision -.预测价、目标档与当前单元.-> Flow
    Flow -->|备货计划与决策来源、占用请求| Inventory[Inventory · 库存]
    Inventory -.占用结果、实际复核状态或加载失败.-> Flow
    Inventory -->|加载与查询| Platform[Platform · MAX Bidding]
    Platform -.加载结果与就绪状态.-> Inventory
    Flow -->|提交展示会话| Platform
    Platform -.展示、奖励、关闭与收益.-> Flow
```

```mermaid
flowchart TD
    Decision[Decision] -->|决策事件| Tracking[Tracking · 关联与分发]
    Inventory[Inventory] -->|加载、重试与过期| Tracking
    Flow[Flow] -->|展示机会、奖励与收益| Tracking
    Tracking -->|展示提交、成功、失败及收益| Features[Decision/Features · 分格式统计]
    Features -->|三笔确认展示、十笔已结算价格与关联| Store[Storage · 统计 JSON v1]
    Store -.启动时按格式读取.-> Check{首版统计存档有效？}
    Check -->|是，恢复历史| Features
    Check -->|否，从空历史开始| Features
    Features -->|历史快照| Next[下一轮 Decision]
    Next -->|明细订阅时附带实际 19 项输入和三笔展示| Tracking
    Tracking -->|可选明细| Local[Storage · JSONL v1]
    Tracking -->|TrainingSink 授权入队| Queue[训练明细队列]
    Queue -->|后台复核授权| Training[宿主训练接收器]
    Training -->|导出 v1 明细| Join[Training · 按决策 ID 关联]
    Local -->|本地核对 v1 分卷| Join
    Tracking -->|默认广告出口| Mapping[FirebaseEventSink]
    Mapping -->|加载请求、加载结果、展示失败与收益| Reporter[FirebaseReporter.LogEvent]
    Mapping -->|自动映射决策与机会| Strategy[FirebaseStrategyEventSink]
    Strategy -->|ls_ad_decision 与 ls_ad_opportunity| Reporter
    Game[游戏] -->|主动业务事件| Reporter
    Reporter -->|授权通过| Firebase[Firebase Analytics]
    Firebase -->|配置导出后| BQ[BigQuery]
    BQ -->|展开广告点位| Join
```

**每种格式每轮最多预测一次。** 宿主提供 8 项，Flow 提供广告格式，Decision 从 `IAdStatisticsReader` 读取同格式历史并计算 10 项特征。模型输出下一次同格式展示的预期 eCPM。未注入模型时只准备基准。正常关闭后读取新的内存快照，无需查询 BigQuery 或扫描 JSONL。Utils 为各模块提供日志与调度。

## 按职责读代码

| 模块 | 输入 | 输出 |
| --- | --- | --- |
| [AdsManager](../Layers/Host.md) | 游戏配置、对局、版位、生命周期 | 初始化、预加载与展示请求，向游戏转交奖励和结束通知 |
| [Flow](../Layers/Flow.md) | 版位、选档结果、平台回调 | 备货请求、展示会话、奖励与结束通知 |
| [Decision](../Layers/Decision.md) | 19 项特征、价格分界、单元表 | 预测价、原始目标、当前档位和单元 ID |
| [Inventory](../Layers/Inventory.md) | 备货需求、就绪查询、加载结果 | 可占用库存、失败通知、维护任务 |
| [Tracking](../Layers/Tracking.md) | 决策、加载、展示和收益 | 带关联 ID 的事件，分发给已配置的接收器 |
| [Platform](../Layers/Ads.md) | 加载与展示请求 | MAX 结果、奖励与收益回调 |
| [Storage](../Layers/Runtime.md) | 统计摘要、可选事件明细 | 本地 JSON 与 JSONL |
| [Utils](../Layers/Utils.md) | 调度与日志调用 | 主线程投递、取消与统一日志 |

接入见[游戏业务](../Layers/Game.md)和[统一入口](../Layers/Host.md)。[接口索引](../Layers/Contracts.md)按使用方列出契约。

## 一次兜底展示

`AdsConfig.LowerOnLoadFailure` 默认开启，每次梯度加载失败降低一档，基准仍按指数退避重试。关闭时梯度使用同档重试。

```mermaid
sequenceDiagram
    participant F as Flow
    participant D as Decision
    participant I as Inventory
    participant P as 广告平台
    F->>D: 首轮选档
    D-->>F: 预测价、第 2 档和单元 ID
    F->>I: 先保基准，再备目标
    I->>P: 基准 L1、目标 L2 分别加载
    P-->>I: L1 成功、L2 失败
    I-->>F: 目标加载失败
    F->>D: 请求下一档
    D-->>F: 退至基准，不重复预测或发单
    F->>I: 展示机会 S1，申请基准
    I-->>F: 复核后占用 L1，返回基准状态和加载来源
    F->>P: 提交绑定 L1 的展示会话
    P-->>F: 确认展示、关闭
    F->>D: 开始下一轮
    P-->>F: 可归属的迟到收益仍记入 S1 / L1
```

目标加载失败和业务展示成功同时成立。`TargetTier` 保留第 2 档，`ActualTier` 为基准，`IsFallback` 为真，`FallbackReason=LoadFailed`。数据组的 `ad_unique_id` 取实际展示的 `L1`。跨轮复用时，[AdDecisionOrigin](../../SDK/Runtime/Decision/Data/AdDecisionOrigin.cs) 分别固定展示决策和发单来源的地区及版本。查询异常、未查和明确未就绪按[展示机会字段表](广告埋点对接.md)区分。

## 旧代码迁移

命名空间以 `LSFramework.Ads` 为根，按 `SDK/Runtime` 下的目录排列。移除原分散程序集引用，游戏程序集引用 `AdsManager`。

| 原引用 | 现在使用 |
| --- | --- |
| `Routing.AdUnitRoute` | `Decision.Configuration.AdUnitConfig` |
| `AdPreloadRouter`、`CreateShowReservation` | 创建 `Flow.Preload.AdPreloadFlow(loader, units, isReady, model, scheduler, config)`，同一实例传给 `AdShowFlow.TryShow` |
| `Decision.AdTierModel` | `Decision.Model.AdTierModel` |
| `UnityAdsManager.Configure` + `Init()` | `AdsManager.Init(config)`，每局更新 `UpdateGameContext` |
| `Contracts` | `AdFormat` 在根命名空间，展示上下文在 `Flow.Show`，加载上下文和结果在 `Inventory.Loading`，平台接口在 `Platform.Contracts` |
| `Statistics` 和存储接口 | 统计读取在 `Decision.Features`，存储在 `Storage.Statistics`，首版格式见[本地统计存档 v1](../Layers/Decision.md) |
| `IAdEventSink` 和 Firebase 适配 | `Tracking` 和 `Tracking.Firebase`，移除单参数构造，默认自动注册 |
| 原玩家、环境与候选样本 | 游戏输入改用 [AdsConfig.ModelContext](../Layers/Decision.md)，本地与训练接收器共用 [JSONL v1](../Layers/Tracking.md)。训练端分别读取 `PredictionInput` 和 `Adopted` |

## 数据与上线

- [广告埋点对接](广告埋点对接.md)列出六个自动上报点位、完整 `LoadId` 关联和 Bidding 响应编码。游戏按需调用 `FirebaseReporter.LogEvent` 发送业务事件。自定义接收器替换默认直报，同一笔收益只选一个入口。
- `ls_ad_decision` 与 `ls_ad_opportunity` 在初始化时自动绑定。国家取自 `ModelContext.Country`，完整候选库存仅供明细接收器订阅。独立训练接收器用 `Tracking.TrainingSink` 绑定，和默认广告出口共用动态授权。[字段清单](广告埋点需求.md) · [训练端读取](../../Training/README.md)
- [固定数据与序列信息](PixelAntsColony-数据维度对齐.md) · [MAX 变现策略](AppLovin-MAX-广告变现策略总结.md) · [Pixel Ants Colony 收益分析](PixelAntsColony-广告收益数据分析.md)
- [原分层文档](../Old/广告SDK代码分层.md)仅供回查历史方案。
