# 广告 SDK 代码分层

## 整体架构

**按模块查阅**　[游戏与宿主](#游戏与宿主) · [广告执行](#广告执行) · [采集与统计](#数据链路) · [平台与工具](#平台与工具) · [模型与样本](#模型与样本) · [旧版与迁移](#附录)

```mermaid
%%{init: {"flowchart": {"rankSpacing": 24, "nodeSpacing": 30, "padding": 10}}}%%
flowchart TD
    Game["游戏业务<br/>触发请求，处理奖励和关闭"] --> Host["Host · UnityAdsManager<br/>组装 SDK，转交请求与回调"]
    subgraph Core["纯 C# 核心 · Ads.Core"]
        Flow["Flow · 流程<br/>检查展示资格，管理全屏会话"]
        History["AdDecisionStateHistory<br/>上次目标与可用性<br/>上次实际展示档位"]
        Decision["Decision · 决策<br/>组装输入，预推选档"]
        Routing["Routing · 策略<br/>为目标档与基准档制定计划"]
        Inventory["Inventory · 库存<br/>加载、复核、占用与补货"]
        Tracking["Tracking · 采集<br/>关联决策、加载、展示与收益"]
        Statistics["Statistics · 统计<br/>收益与档位表现<br/>玩家行为与展示机会"]
        History -->|① 决策状态| Decision
        Statistics -->|② 只读统计快照| Decision
        Contracts["Contracts · 接口<br/>广告操作、事件输出与环境访问"]
        Flow -->|预加载| Routing
        Decision -->|目标档位| Routing
        Routing -->|加载计划| Inventory
        Flow -->|直接申请占用| Inventory
        Flow -->|展示与收益事件| Tracking
        Inventory -->|加载与过期事件| Tracking
        Tracking -->|按配置订阅| Statistics
        Inventory -->|加载与查询| Contracts
        Tracking -->|事件输出| Contracts
    end
    Host --> Flow
    Host --> Utils["Utils · 通用工具<br/>计时、调度、取消与日志"]
    Contracts --> Ads["Adapters/Ads · 广告平台<br/>调用 MAX，转换平台回调"]
    Contracts --> Runtime["Adapters/Runtime · 运行环境<br/>设备、文件与 Firebase 转发"]
    classDef outer fill:#eaf2fa,stroke:#6987a1,color:#183349
    classDef inner fill:#f2fbf8,stroke:#50867a,color:#163c35
    classDef bridge fill:#fff4e6,stroke:#af8040,color:#48341a
    class Game,Host,History outer
    class Flow,Routing,Decision,Inventory,Tracking,Contracts inner
    class Ads,Runtime,Utils bridge
    class Statistics inner
    style Core fill:#f8fbfa,stroke:#74a298
```

**决策有两路历史输入**，分别是决策层内部维护的状态和统计层提供的只读快照。两路数据在预推前汇入 [AdTierModelInput](#决策输入)。插屏和激励各自维护历史，关闭统计后仍可按规则选档。

- **预加载时**，`Decision` 选档，`Routing` 决定补哪些单元，`Inventory` 只为缺货单元发单。
- **展示时**，`Flow` 直接向 `Inventory` 申请库存，优先目标档，其次基准档。两者都不可用时立即结束，不等待新加载。
- **收到加载结果后**，`Routing` 将结果反馈给 `Decision`。`Tracking` 独立记录事件，关闭采集也不影响当前选档。

## 游戏与宿主

| 模块 | 输入 | 职责与输出 |
| --- | --- | --- |
| 游戏业务 | 玩家操作、关卡进度、业务规则 | 决定请求时机与版位。收到有效奖励后执行游戏逻辑，关闭通知不代替奖励 |
| [Host/Unity](../../Host/Unity/UnityAdsManager.cs) | `AdsConfig`、业务版位、回调、前后台事件 | `Configure` 后在 Unity 主线程 `Init`，组装平台、调度器、采集器和 `AdFlow`，退出时统一释放 |
| [Host/Unity/Tracking](../../Host/Unity/Tracking/AdTrackingOptions.cs) | 用户授权、文件开关、游戏统计和有效底价 | 在首轮决策前绑定样本来源和共享 `AdTracker`，插屏与激励共用事件序号、独立选档 |

游戏调用 `TryPreloadRewarded` 或 `TryPreloadInterstitial` 准备库存，调用 `TryShowRewarded` 或 `TryShowInterstitial` 请求展示。返回 `true` 仅表示接受展示请求，实际展示以平台确认为准。

## 广告执行

### Flow · 预加载与展示会话

| 组件 | 输入 | 职责与输出 |
| --- | --- | --- |
| [AdFlow](../../Core/Flow/AdFlow.cs) | 格式配置、就绪通知、业务请求 | 转发预加载，接收平台加载结果，恢复前台时触发库存复核 |
| [AdShowFlow](../../Core/Flow/Show/AdShowFlow.cs) | 版位、格式、奖励与关闭回调 | 检查全屏互斥，申请占用实际单元。成功后通过 `IAdPresenter` 发起展示，否则结束请求 |
| [AdShowSession](../../Core/Flow/Show/AdShowSession.cs) | 已绑定的库存和平台回调 | 管理一次展示，奖励只发一次，关闭或失败时释放占用。收益独立归属原会话 |
| [AdSampleCapture](../../Core/Flow/Sampling/AdSampleCapture.cs) | 当时的环境、玩家信息、候选与库存 | 冻结采样时刻的可见输入，不为采样创建库存或触发加载 |

<details>
<summary>示例 · 复活请求如何使用基准档兜底</summary>

本例中 SDK 同时准备本轮目标和基准。玩家点击时，目标档仍在加载，无底价单元已经就绪。广告平台适配层将 MAX 回调转换为核心事件，游戏通过宿主接入层的 `UnityAdsManager` 收到业务结果。

```mermaid
sequenceDiagram
    participant G as 游戏 / UnityAdsManager
    participant F as 流程层
    participant R as 策略层
    participant I as 库存层
    participant M as 广告平台适配层
    G->>F: 进入关卡，预加载激励
    F->>R: 请求激励加载计划
    R->>I: 检查本轮目标与基准，各补所缺
    I->>M: 分别请求两个 Ad Unit
    M-->>I: 兜底单元加载成功
    G->>F: 点击 Revive
    F->>I: 检查全屏占用后申请就绪单元
    I-->>F: 占用兜底单元，返回其 ID
    F->>M: 绑定 Revive 会话，通过 IAdPresenter 展示兜底单元
    M-->>I: 目标档迟到成功，更新库存并确认成功分支
    M-->>F: 兜底单元收到奖励事件
    F-->>G: 交付一次复活奖励
    M-->>F: 兜底单元关闭
    F->>I: 释放已消耗的单元
    F->>R: 正常关闭后安排补货
    F-->>G: 结束本次展示
```

一旦占用基准档，目标档随后就绪也不会替换本次展示。奖励和迟到收益仍归属原会话。

</details>

#### 展示失败恢复

展示失败后结束本次请求，不在同一次点击中再次展示。补货由调度器异步执行，游戏无需等待补货结果。

- **会话结束**由 `AdShowSession` 处理。正常关闭推进下一轮决策。平台报告展示失败或 `Show` 抛出异常时，释放实际占用的库存和全屏展示权，保留其他就绪库存。每个会话只处理首次结束事件，已发奖励保留，结束后不再发奖。
- **恢复库存**与过期检测共用 `AdInventoryMaintenance.ScheduleRefill`。仅当失败单元是当前目标时清除其旧可用结果，不直接降档。零延迟任务执行前重新检查需求和库存，补货加载失败才进入指数退避。未注入调度器时仍由调用方手动预加载。
- **回调归属**由 MAX 适配器按格式、单元 ID 和平台提供的版位匹配。连续两次展示的标识完全相同时，仅凭这些字段无法区分跨会话的迟到回调。

<details>
<summary>查看展示失败、释放与补货流程</summary>

```mermaid
flowchart TD
    A[游戏请求展示广告] --> B{全屏广告是否忙碌}
    B -->|是| C[结束本次请求]
    B -->|否| D{是否取得可用库存}
    D -->|否| C
    D -->|是| E[占用库存 Reserved]
    E --> F[调用平台 Show]
    F --> G{展示结果}

    G -->|正常关闭| H[正常结束展示会话]
    G -->|展示失败| I[记录展示失败信息]
    G -->|调用抛出异常| I
    I --> J{会话是否已结束}
    J -->|是| K[忽略重复回调]
    J -->|否| L[结束失败会话]
    L --> M[释放库存 Reserved → Idle]
    M --> N[释放全屏展示权]
    N --> O[安排异步补货]
    O --> P[通知游戏展示结束]

    H --> Q[推进下一轮决策]
    Q --> R[正常补货]

    O --> S{当前仍需要该单元?}
    S -->|否| T[停止补货]
    S -->|是| U{库存是否为 Idle}
    U -->|否| V[复用已有库存或在途请求]
    U -->|是| W[发起广告加载]
    W --> X{加载结果}
    X -->|成功| Y[恢复 Ready 库存]
    X -->|失败| Z[进入指数退避重试]
    Y --> AA[启动1分钟过期检查]

    classDef normal fill:#e8f5e9,stroke:#43a047,color:#17324d
    classDef recover fill:#fff3e0,stroke:#fb8c00,color:#604020
    classDef stop fill:#ffebee,stroke:#e57373,color:#702020

    class A,E,F,H,Q,R,W,Y,AA normal
    class I,L,M,N,O,P,S,U,Z recover
    class C,K,T stop
```

</details>

### Decision · 选择目标档位

**输入**为同格式决策状态、可选的统计快照、设备信息和可用档数。**输出**为目标档位，交给路由映射到广告单元 ID。

1. [AdDecision](../../Core/Decision/AdDecision.cs) 通过 [AdDecisionStateHistory](../../Core/Decision/History/AdDecisionStateHistory.cs) 恢复目标、加载与展示状态，通过 [IAdStatisticsReader](../../Core/Contracts/Statistics/IAdStatisticsReader.cs) 读取历史收益等统计，提前计算目标可用和不可用两条分支。
2. [AdTierModel](../../Core/Decision/AdTierModel.cs) 冷启动选中档，只有一档时选基准。目标可用时保持，失败时降一档，结果限制在配置范围内。
3. 路由交回真实加载结果后确认分支，正常关闭推进下一轮。一次展示失败只恢复库存，不直接降档。

#### 决策输入

```mermaid
flowchart TD
    subgraph Statistics["统计层 · Core/Statistics"]
        Revenue[历史收益] & Tier[档位表现] & Behavior[玩家行为] & Opportunity[展示机会] --> Snapshot["AdStatisticsSnapshot<br/>同格式只读统计快照"]
    end
    subgraph Decision["决策层 · Core/Decision"]
        History["AdDecisionStateHistory<br/>上次目标、可用性与实际展示档位"] -->|决策状态| Input["AdTierModelInput<br/>本次推理输入"]
        Input --> Model["AdTierModel<br/>执行选档规则"]
        Model -->|候选档位| Manager["AdDecision<br/>管理预推分支，采用结果"]
    end
    Snapshot -->|IAdStatisticsReader| Input
    Manager -->|目标档位| Routing[Routing · 策略层]
    classDef state fill:#e8f5e9,stroke:#43a047,color:#17324d
    classDef stats fill:#e3f2fd,stroke:#4285f4,color:#17324d
    class History,Input,Model,Manager state
    class Snapshot,Revenue,Tier,Behavior,Opportunity stats
```

每次预推前，`AdDecision` 将两个来源冻结到同一份 [AdTierModelInput](../../Core/Decision/Data/AdTierModelInput.cs)。当前规则只用 `PreviousTarget`、`TargetAvailable` 和 `TierCount`。`PreviousActualTier` 来自实际展示，成功与失败假设只修改决策副本。统计缺失时仍可选档。

| 历史输入 | 数据来源 | 进入模型的字段 |
| --- | --- | --- |
| 决策状态 | `Decision/History/AdDecisionStateHistory` 从 `AdsDecision` 恢复，并随真实反馈更新 | `PreviousTarget`、`TargetAvailable`、`PreviousActualTier` |
| 广告统计 | `Statistics` 从 `AdsStatistics` 恢复，按事件增量更新，通过 `IAdStatisticsReader.Read(format)` 返回 | `Statistics` 含收益、档位表现、玩家行为和展示机会。`Baseline` 只取当前基准单元的收益窗口 |

| V0 / V1 可用的历史输入 | C# 读取位置 | 口径 |
| --- | --- | --- |
| `last_ecpm` | `input.LastEcpm` | 同格式、当前基准单元最近一次有效收益 × 1000 |
| `mean_last_3_ecpm` | `input.Baseline?.MeanLast3Ecpm` | 最近至多三次有效 eCPM 的均值 |
| `prior_count` | `input.Baseline?.Count` | 基准单元累计有效收益次数，真实零收益也计数 |
| `seconds_since_last` | `input.SecondsSinceLast` | 读取快照与最近基准收益的时间差，时钟回退时为空 |

`input.Statistics` 提供完整的同格式只读快照。未接入统计时为空，已接入但没有基准样本时 `Baseline` 为空。`RevenuePaid` 先更新统计，再通知决策刷新未采用的预测。`prediction` 保留当时的 `LastEcpm`，后续收益不会回填旧输入。当前尚未执行训练好的模型。

### Routing · 将档位变成加载计划

[AdUnitRoute](../../Core/Routing/AdUnitRoute.cs) 保存每种格式的档位与单元映射。[AdPreloadRouter](../../Core/Routing/AdPreloadRouter.cs) 接收目标档位、加载原因和库存状态，输出 `AdLoadPlan`。首轮目标未确定时可以先准备基准，目标与基准相同时只发一份计划。

1. **发单前**，路由给出 `AdLoadPlan`。库存取得加载权后，才创建 [AdLoadContext](../../Core/Contracts/Loading/AdLoadContext.cs)，固定目标档、实际档、加载原因及重试来源。
2. **收到结果**，加载器统一生成 [AdLoadResult](../../Core/Contracts/Loading/AdLoadResult.cs)，保存来源、耗时、是否成功、失败详情、错误码、能否重试和调用异常标志。库存先结算并发送终态事件，再登记维护任务，最后由路由将结果转交决策层。这样即使决策同步换档，也能取消刚登记的旧任务。
3. **任务到期**，库存通过 [IAdInventoryPolicy](../../Core/Inventory/Maintenance/IAdInventoryPolicy.cs) 重新申请加载。路由复核当前目标，库存再次检查空闲状态和退避限制。复用缓存只反馈可用性，不增加加载次数。

目标档返回 No Fill 时，库存层释放该单元，决策层确认失败分支。玩家点击时，已就绪的基准可以立即展示。目标和基准都不可用时，本次展示立即返回 `false`。

### Inventory · 单元库存与补货

按 `AdFormat + adUnitId` 管理库存。加载计划、平台结果和展示占用请求进入库存层，输出实际加载结果、占用凭据或无可用库存。**库存只负责可用性，不决定目标档位。**

| 目录 | 职责 |
| --- | --- |
| `Core/Inventory/` | `AdInventory` 按格式和单元查找库存，`AdUnitInventory` 维护状态和来源。 |
| `Core/Inventory/Loading/` | `AdPreloader` 合并在途请求、调用平台、校验回调并统一结算成功、失败和异常。 |
| `Core/Inventory/Maintenance/` | `AdInventoryMaintenance` 协调复核和异步补货，`AdLoadRetry` 维护单元退避，`AdExpiration` 检查有效性。通过 `IAdInventoryPolicy` 向路由复核需求。 |
| `Core/Inventory/Reservation/` | `AdShowReservation` 先尝试目标，再尝试基准。仅占用平台确认可用的库存。 |

<details>
<summary>查看库存状态与补货流程</summary>

```mermaid
flowchart TD
    A[需要广告库存] --> B{库存状态}
    B -->|Idle| C[发起加载]
    B -->|Loading| D[复用在途请求]
    B -->|Ready| E[保留可用库存]
    B -->|Reserved| F[等待展示结束]

    C --> G{加载结果}
    G -->|成功| E
    G -->|失败| H[退避等待]
    H --> I{当前仍需要该单元？}
    I -->|是| A
    I -->|否| J[停止重试]

    E --> K{库存事件}
    K -->|平台确认失效| L[释放库存]
    K -->|申请展示| M[占用库存]
    M --> N{展示结果}
    N -->|正常关闭| L
    N -->|展示失败| L
    L --> I

    classDef normal fill:#e8f5e9,stroke:#66a879,color:#183349
    classDef retry fill:#fff3e0,stroke:#db9b44,color:#48341a
    classDef stop fill:#fce8e6,stroke:#cf7777,color:#48341a
    class A,C,D,E,F,M normal
    class H,I,L retry
    class J stop
```

</details>

#### 加载失败与指数退避

Unity 宿主将 `IScheduler` 注入 `AdFlow`。单元的 `AdLoadRetry` 管理退避，`AdPreloadRouter` 在到期后复核需求。直接创建 `AdFlow` 时若省略调度器，仍由调用方手动预加载。业务等待超时后，仍在途的请求保持 `Loading`，只有确认加载失败或请求未能发出才进入失败分支。

<details>
<summary>查看加载失败重试流程</summary>

```mermaid
flowchart TD
    A[需要加载广告] --> B{库存状态是否为 Idle}
    B -->|否| C[复用已有库存或在途请求]
    B -->|是| D{退避中、额度用尽或单元已禁用？}
    D -->|是| E[不重复发单，保留已有等待]
    D -->|否| F[发起广告加载]
    F --> G{加载结果}
    G -->|成功| H[库存标记 Ready]
    H --> I[清除重试任务及失败次数]
    G -->|失败| J[库存恢复 Idle]
    J --> K{允许重试且仍有额度？}
    K -->|否| P[取消重试]
    K -->|是| L[增加连续失败次数]
    L --> M[计算下一次重试间隔]
    M --> N[Scheduler 延迟等待]
    N --> O{管理器仍在运行？}
    O -->|否| P
    O -->|是| Q{当前仍需要该单元？}
    Q -->|否| P
    Q -->|是| A

    classDef normal fill:#e8f5e9,stroke:#66a879,color:#183349
    classDef retry fill:#fff3e0,stroke:#db9b44,color:#48341a
    classDef stop fill:#fce8e6,stroke:#cf7777,color:#48341a
    class A,C,F,H,I normal
    class D,E,J,K,L,M,N,O,Q retry
    class P stop
```

</details>

按 `AdFormat + adUnitId` 分别记录连续失败次数。首次失败记为 `n = 1`，每次失败后从收到失败结果的时刻开始计时。等待时间为 `min(2^n, 64)` 秒，计算时先把指数限制在 6 以内，避免长期失败导致溢出。库存先登记退避再反馈决策层，防止同步切换档位时重复请求。

| 连续失败次数 | 距下次自动重试 | 累计等待时间 | 适用单元 |
| ---: | ---: | ---: | --- |
| 1 | 2 秒 | 2 秒 | 基准档、目标档 |
| 2 | 4 秒 | 6 秒 | 基准档、目标档 |
| 3 | 8 秒 | 14 秒 | 基准档 |
| 4 | 16 秒 | 30 秒 | 基准档 |
| 5 | 32 秒 | 62 秒 | 基准档 |
| 6 | 64 秒 | 126 秒 | 基准档 |
| 7 及以后 | 每次 64 秒 | 每次增加 64 秒 | 基准档 |

累计等待时间不含 SDK 加载耗时。建议从 2 秒起步，让短暂网络波动后能较快恢复；连续失败时逐次翻倍，达到 64 秒后保持该间隔，控制长期无填充时的请求频率。上线前需结合实际填充率、等待时间和请求成本验证。

- **基准档**只要仍需库存且失败可恢复，就按表持续重试。目标档与基准档相同时只保留一份任务，沿用基准档规则。
- **非基准目标档**每轮最多自动重试 2 次，首次请求不计入重试。若初次请求和两次重试均失败，本轮停止自动重试，等待下一轮决策，避免反复请求难以填充的高价档。
- **退避期间**重复预加载不跳过等待，也不重新计时。到期后由 `Routing` 确认该单元仍有需求且库存为 `Idle`，再走原加载入口。
- **加载成功**后清除该单元的重试任务，连续失败次数归零。下一次失败重新从 2 秒开始，其他单元的计数保持不变。
- **换轮**时，若仍选择同一目标，保留原等待截止时间，下一轮重新计算重试额度。换档或退出会取消不再需要的任务，基准档不因目标变化重置退避。
- **配置错误**由 MAX 适配器按 `InvalidAdUnitId`（`-5603`）识别，本次运行禁用该单元。其他加载失败按可恢复处理。新建单元尚未生效也可能返回这一错误，重新初始化后可再尝试。

#### 过期检测与主动补货

每个广告单元通过 `AdUnitInventory.LoadContext` 保留库存来源和加载成功时间 `LoadedAt`。`AdExpiration` **每 1 分钟（60 秒）复核一次**，缓存能否继续使用由平台的 `IsReady` 决定。即使缓存超过 30 分钟，只要平台仍确认可用就继续保留。

- **定时复核**从加载成功开始，每隔 1 分钟查询一次。恢复前台时额外复核，保留原定时任务。全屏展示期间忽略焦点恢复通知。
- **展示前复核**先查目标，再查基准。平台查询异常时保留库存，本次跳过该单元。明确失效时将 `Ready` 退回 `Idle`，排队补货，当前展示不等加载结果。
- **补货**由 `AdPreloadRouter` 再次确认单元仍是基准或当前目标，并且仍为空闲。过期不计加载失败。补货失败才进入指数退避，成功后重新计时。
- **取消任务**发生在占用、换出目标或退出时。重新启用旧目标时先复核缓存。查询期间若库存已替换，丢弃旧查询结果。

<details>
<summary>调度、重试、过期与展示恢复的测试覆盖</summary>

以下四步已通过 .NET 测试，Unity 与 MAX 的实际回调顺序仍需真机验证。

- [x] **第一步 · 计时与调度**。`Utils/Scheduling` 提供接口及实现，宿主统一管理生命周期。.NET 测试已验证到期只执行一次，取消或释放后未开始的任务不再执行。
- [x] **第二步 · 加载失败重试**。`Inventory` 在平台确认加载失败后安排退避，`Routing` 到期复核需求。模拟时钟测试覆盖独立退避、次数上限、换档取消和在途请求保护。
- [x] **第三步 · 过期检测与主动补货**。模拟时钟测试覆盖 1 分钟边界、前台复核、展示兜底、补货退避、库存替换和退出取消。
- [x] **第四步 · 展示失败恢复**。模拟测试覆盖目标与基准展示失败、调用异常、重复回调、手动补货去重、退避与退出取消。

</details>

## 数据链路

### 本地记录与云端上报

**上报决策输入、选档结果和实际发生的事件，不重复上传整份统计摘要。** `Decision` 独立保存最近的决策状态。`Tracking` 把同一批事件分发给本地明细、统计层和 Firebase，三个接收器可分别启用。`Statistics` 在手机上更新统计，BigQuery 用收到的事件计算训练特征。

```mermaid
flowchart TD
    State["AdsDecision<br/>最近决策状态"] -->|启动恢复| Decision["Decision · 决策<br/>选择目标档位"]
    Decision -->|更新状态| State
    Decision -->|输入与选档结果| Tracking["Tracking · 采集<br/>关联并分发原始事件"]
    Inventory["Inventory · 库存<br/>加载、失败与过期"] --> Tracking
    Flow["Flow · 展示<br/>请求、展示、奖励与收益"] --> Tracking
    Tracking --> Local["AdsTracking<br/>本地 JSONL 明细"]
    Tracking --> Stats["Statistics · 统计<br/>增量更新本地指标"]
    Stats -->|只读统计快照| Decision
    Stats <-->|保存与恢复| File["AdsStatistics<br/>本地统计摘要"]
    Tracking -->|宿主转发| Firebase["Firebase Analytics<br/>已映射的事件字段"]
    Firebase -->|配置导出| BQ["BigQuery<br/>云端原始事件"]
    BQ --> SQL["SQL · 关联事件<br/>计算历史特征与实际结果"]
    SQL --> Training[机器学习训练]
    classDef core fill:#e8f5e9,stroke:#43a047,color:#17324d
    classDef local fill:#e3f2fd,stroke:#4285f4,color:#17324d
    classDef cloud fill:#fff3e0,stroke:#fb8c00,color:#604020
    class Decision,Inventory,Flow,Tracking,Stats core
    class State,Local,File local
    class Firebase,BQ,SQL cloud
    style Training fill:#f3e5f5,stroke:#9575cd,color:#493669
```

表中 **Firebase** 表示 SDK 已适配的字段，**BigQuery** 表示成功导出后能读取或计算的数据。实际入库情况见 [BigQuery 已有数据对照](#bigquery-已有数据对照)。

| 数据 | 本地记录或统计 | Firebase 上报内容 | BigQuery 获取方式 |
| --- | --- | --- | --- |
| 上次目标、是否可用、实际展示档位 | 决策状态及预推输入 | `previous_tier`、`previous_available`、`previous_actual_tier`、`assumed_available` | 读取 `prediction`，区分预推假设与真实反馈 |
| 本轮选档与目标可用性 | 采用的目标及后续确认结果 | `DecisionSelected`、`DecisionResolved` | 按 `decision_id` 关联，未采用的候选预测不上传 |
| 每次加载结果与耗时 | 请求、成功、失败、耗时 | `LoadRequested`、`LoadSucceeded`、`LoadFailed`、`load_duration_ms` | 按 `load_id` 关联，重试独立计数 |
| 每次库存过期 | 失效事件与来源 | `InventoryExpired` | 按 `load_id` 回连成功库存 |
| 每次展示机会与展示结果 | 包括忙碌、无库存和提交失败 | `ShowRequested`、`ShowRejected`、`ShowSubmitted`、`ShowSucceeded`、`ShowFailed` | 按 `show_id` 关联，保留未展示的机会 |
| 实际展示档位与兜底 | 原目标、实际档、是否兜底 | `target_tier`、`actual_tier`、`is_fallback` | 读取确认展示事件，未知目标单列 |
| 每次奖励与收益 | 有效奖励、金额、渠道和归属 | `RewardReceived`、`RevenuePaid`，未匹配收益单列 | 关联原展示，按 `revenue_id` 去重 |
| 最近一次基准 eCPM | 推理时读取的 `LastEcpm` | 有值时发送 `last_ecpm` | 直接读取 `prediction` 快照 |
| 近三次平均 eCPM、历史收益次数、距上次收益秒数 | 基准单元收益窗口与累计次数 | 不重复上报，使用收益事件 | 按安装、格式和基准单元计算截止预推时的历史 |
| 各档加载成功率、平均加载耗时、过期率 | 实际档位计数与耗时总和 | 不重复上报，使用加载和过期事件 | 按实际请求档位聚合 |
| 各档展示成功率、实际 eCPM | 提交数、确认数与已归属收益 | 不重复上报，使用展示和收益事件 | 按实际展示档位聚合，另报收益覆盖率 |
| 玩家广告行为 | 本次运行、UTC 今日、历史累计 | 不重复上报，使用请求、展示、奖励和收益事件 | 按运行、日期或安装聚合 |
| 每次展示机会平均收益 | 按请求时目标和版位统计，含兜底收入 | 不重复上报，使用机会与收益事件 | 按原机会归属，未结算收益不能当零 |

**可重算不等于能精确还原。** 例如手机收到 10 次加载终态、其中 8 次成功，本地成功率为 80%。如果云端漏收 1 次失败，SQL 只能算出 8/9。训练时以 `prediction` 的时间和事件序号为界，缺失历史要标记为不完整。只有模型实际使用、且需要逐次核对的特征，才值得额外记录推理时的值。

### Tracking · 事件采集与关联

`AdLifecycleEvents` 接收决策与库存结果，[AdShowOpportunity](../../Core/Tracking/AdShowOpportunity.cs) 关联业务请求、实际展示和收益。[AdTracker](../../Core/Tracking/AdTracker.cs) 统一编号、排序，通过 `IAdEventSink` 分发。无接收器时跳过采集，单个接收器异常不阻断其他输出。

<details>
<summary>查看类级关系图 · 从决策到展示收益</summary>

```mermaid
flowchart TD
    Host["宿主接入层 Host<br/>创建共享 AdTracker"]
    subgraph Core["纯 C# 核心 Ads.Core"]
        Flow["流程层 Flow<br/>初始化、预加载、展示入口"]
        Decision["决策层 Decision<br/>选择目标档位、确认决策结果"]
        History["AdDecisionStateHistory<br/>维护决策状态"]
        Statistics["Statistics · AdStatisticsSink<br/>汇总事件，提供只读快照"]
        Routing["策略层 Routing<br/>决定加载哪个单元及加载原因"]

        subgraph Inventory["库存层 Inventory"]
            Preloader["AdPreloader<br/>真实加载与结果处理"]
            Context["AdLoadContext<br/>一次加载的关联信息"]
            Unit["AdUnitInventory<br/>维护库存状态与来源"]
            Maintenance["AdInventoryMaintenance<br/>复核与补货调度"]
            Retry["AdLoadRetry<br/>重试调度"]
            Expiration["AdExpiration<br/>过期复核"]
        end

        subgraph Tracking["事件采集层 Tracking"]
            Events["AdLifecycleEvents<br/>决策与库存事件"]
            Show["AdShowOpportunity<br/>业务展示机会与收益"] --> Tracker
            Tracker["AdTracker<br/>生成 ID、事件排序、分发"]
            Events --> Tracker
        end

        Contracts["Contracts<br/>IAdLoader / IAdEventSink"]
        Flow --> Routing
        Flow -.展示与收益.-> Show
        Decision -->|目标档位| Routing
        History -->|决策状态| Decision
        Tracker -->|IAdEventSink| Statistics
        Statistics -->|IAdStatisticsReader| Decision
        Routing -->|加载计划| Preloader
        Preloader --> Context
        Preloader --> Unit
        Preloader --> Maintenance
        Maintenance --> Retry
        Maintenance --> Expiration
        Preloader -->|AdLoadResult| Routing
        Routing -->|实际结果反馈| Decision
        Decision -.决策事件.-> Events
        Preloader -.加载事件.-> Events
        Retry -.重试事件.-> Events
        Maintenance -.过期事件.-> Events
        Tracker --> Contracts
        Preloader --> Contracts
    end
    Host --> Flow
    Contracts --> MAX["广告平台适配层<br/>AppLovin MAX"]
    Contracts --> Local["本地事件记录<br/>JSONL"]
    Contracts --> Firebase["Firebase Analytics<br/>BigQuery"]

    classDef normal fill:#e8f5e9,stroke:#43a047,color:#17324d
    classDef context fill:#e3f2fd,stroke:#4285f4,color:#17324d
    classDef tracking fill:#fff3e0,stroke:#fb8c00,color:#604020
    classDef external fill:#f3e5f5,stroke:#9575cd,color:#493669
    class Flow,Decision,Routing,Preloader,Unit,Maintenance,Retry,Expiration,Contracts normal
    class Context,History,Host,Statistics context
    class Events,Show,Tracker tracking
    class MAX,Local,Firebase external
```

实线表示业务调用与数据传递，虚线表示采集来源。Unity 宿主装配共享采集器，文件和远程输出可独立启用。Firebase 分支需要游戏提供转发方法。

</details>

#### 采集时机与去重

| 阶段 | 内部事件 | 触发条件 |
| --- | --- | --- |
| 决策 | `DecisionSelected`、`DecisionResolved` | 目标正式生效、目标可用结果确定。重试后重新确定结果时保留对应加载 ID |
| 加载 | `LoadRequested`、`LoadSucceeded`、`LoadFailed` | 调用平台前记录请求，每次加载仅接受一次有效结果，调用异常计入失败 |
| 重试 | `LoadRetryScheduled`、`LoadRetryCancelled` | 成功安排退避或实际取消待执行任务时记录，关联原失败请求 |
| 库存 | `InventoryReserved`、`InventoryExpired` | 占用成功或平台确认失效。正常的一分钟复核和查询异常都不计过期 |
| 展示入口 | `ShowRequested`、`ShowRejected`、`ShowSubmitted` | 业务发起、被拦截、提交平台前。未提交的请求保留拒绝原因 |
| 展示结果 | `ShowSucceeded`、`ShowFailed`、`ShowClosed` | 平台确认展示、报告失败或调用异常、正常关闭。`Show` 正常返回不代表展示成功，重复终态只处理首次 |
| 奖励与收益 | `RewardReceived`、`RevenuePaid`、`RevenueUnmatched` | 首次有效奖励、已归属收益、归属不明的收益。收益允许早于展示确认或晚于关闭到达，无法唯一匹配时单列诊断 |

<details>
<summary>查看请求关联、事件字段与重试示例</summary>

**一次决策可以触发多次加载，一次展示也可能用到先前决策留下的库存。** 事件只填写已有信息，缺失值留空。加载时不预填未来的业务版位，未获得库存的展示请求也保留 `ShowId`。

| 字段 | 类型 | 生成与使用规则 |
| --- | --- | --- |
| `SessionId`、`EventId`、`Sequence` | 字符串、字符串、整数 | 管理器初始化生成随机运行 ID。事件按运行周期递增编号，运行 ID 与序号组成唯一事件 ID，所有输出共享同一 ID |
| `EventType`、`TimestampUtc` | 枚举、整数 | 事件类型和发生时的 UTC 毫秒时间戳。耗时用单调时钟计算，同一运行周期按序号还原顺序 |
| `DecisionId`、`LoadDecisionId` | 字符串 | 前者表示事件所属决策，展示时固定为请求当时的决策。后者随库存保存加载时的决策。首轮目标尚未发布时允许为空 |
| `LoadId`、`ParentLoadId` | 字符串 | 每次真实调用 `Load` 前分配新 ID，自动重试指向上次失败的加载。复用缓存、合并在途请求都不生成新 ID |
| `ShowId`、`RevenueId` | 字符串 | 业务请求进入时生成展示 ID，即使被拦截也保留。有效收益沿用唯一收益 ID，迟到收益绑定原会话 |
| `Format`、`AdUnitId`、`Placement` | 枚举、字符串、字符串 | 广告格式、实际单元和业务版位。按单元查找库存时同时核对格式 |
| `TargetTier`、`ActualTier`、`IsFallback` | 枚举、枚举、布尔 | 目标、实际加载或占用的档位、是否兜底。基准本身就是目标时不算兜底，目标未知时不推断 |
| `LoadReason`、`RetryCount`、`RetryDelayMs` | 枚举、整数、整数 | 区分初始化、主动预加载、正常关闭、过期、展示失败与重试。首次加载重试次数为 0 |
| `LoadDurationMs`、`CacheDurationMs`、`ShowDurationMs` | 整数 | 发单至加载结果、就绪至占用或过期、平台确认展示至结束，单位均为毫秒 |
| `RejectReason`、`ErrorCode`、`ErrorMessage` | 枚举、整数、字符串 | 区分无库存、全屏忙碌、格式停用与平台错误。错误说明本地脱敏并截断，云端仅传受控原因和错误码 |
| `RevenueUsd`、`Ecpm`、`Network`、`Precision` | 浮点、浮点、字符串、字符串 | 单次美元收益、单次收益 × 1000、广告渠道、收益精度。保留真实零收益，缺失回调单独统计 |

例如决策 `D001` 加载基准 `L002`，到 `D003` 玩家点击 `S003` 时目标高档不可用，最终展示了该基准。展示和收益事件都带 `DecisionId=D003`、`LoadDecisionId=D001`、`LoadId=L002`、`ShowId=S003`、`IsFallback=true`。即使关闭后换了档，迟到收益仍归 `S003`。

例如 `D001` 同时发出基准 `L001` 和目标 `L002`。目标失败后，重试 `L003` 指向 `L002`，成功仍归 `D001`。换到 `D002` 后，若原基准过期，事件保留 `LoadDecisionId=D001`、`LoadId=L001` 和 `DecisionId=D002`。过期补货开启新加载链，重试次数从 0 开始。首轮预测期间先发出的基准请求允许没有决策 ID，后续不回填。

- `NewDecisionId()`、`NewLoadId()`、`NewShowId()`、`NewRevenueId()` 生成关联标识，已有收益 ID 时沿用原值。分配这些标识不消耗事件序号。
- `Track(eventType, format, data)` 按值复制 `AdEventData`。接收器通过 `AdEvent.Data` 读取业务字段，各接收器共享同一份只读事件。事件按入队顺序从 1 编号，重入事件等当前事件投递完毕后再分发。
- 接收器在当前分发线程上执行，耗时操作由接收器自行排队。文件接收器在后台写入，远程接收器由宿主提供。

</details>

### 数据保存位置与用途

<details>
<summary>展开完整数据流向 · 从本地存储、云端分析到模型和策略回流</summary>

下图按存储位置归类，`AdsDecision` 由决策模块独立写入。模型更新、远程策略回流和动态升档仍在规划中。

```mermaid
flowchart TD
    Tracker[广告事件采集 AdTracker] --> Memory[运行内存]
    Tracker --> Local[本地持久化]
    Tracker --> Remote[远程数据上报]
    Memory --> Links[当前请求关联]
    Memory --> Live[实时统计数据]
    Local --> Decision["AdsDecision<br/>决策历史"]
    Local --> Tracking["AdsTracking<br/>广告事件记录"]
    Local --> Stats["AdsStatistics<br/>玩家广告统计"]
    Decision --> Tiers[本地动态升降档]
    Stats --> Tiers
    Remote --> Firebase[Firebase Analytics]
    Firebase --> BQ[BigQuery 原始事件数据]
    BQ --> Decisions[广告决策明细]
    BQ --> Lifecycle[广告生命周期明细]
    BQ --> Players[玩家广告统计]
    BQ --> Performance[各档位效果统计]
    Decisions --> Analysis[广告策略分析]
    Lifecycle --> Analysis
    Players --> Analysis
    Performance --> Analysis
    Analysis --> Training[机器学习模型训练]
    Analysis --> Config[远程策略配置]
    Training -.模型更新.-> Tiers
    Config -.策略更新.-> Tiers

    classDef memory fill:#e8f5e9,stroke:#43a047,color:#17324d
    classDef local fill:#e3f2fd,stroke:#4285f4,color:#17324d
    classDef remote fill:#fff3e0,stroke:#fb8c00,color:#604020
    classDef model fill:#f3e5f5,stroke:#9575cd,color:#493669
    class Tracker,Memory,Links,Live,Tiers memory
    class Local,Decision,Tracking,Stats local
    class Remote,Firebase,BQ,Decisions,Lifecycle,Players,Performance remote
    class Analysis,Training,Config model
```

</details>

| 位置 | 内容与读取方式 | 进度 |
| --- | --- | --- |
| 运行内存 | 保存当前请求、库存与会话的关联 | 已接入 |
| `AdsDecision/{格式}.json` | 保存最近目标、可用结果、加载反馈和实际展示档位，启动时恢复 | 已接入 |
| `Application.persistentDataPath/AdsTracking/ads-yyyy-MM-dd-<ticks>.jsonl` | 每行一条完整事件，按 UTC 日期分卷，支持离线还原请求过程 | 已接入，正式包默认关闭 |
| `AdsStatistics/{格式}.json` | 保存统计计数、收益窗口及近期关联，启动时恢复到内存 | 已接入，默认关闭 |
| Firebase Analytics → BigQuery | 跨运行周期分析各版本、广告格式、版位和档位表现，生成模型训练样本 | 已有事件映射，待游戏接入与样本验收 |

#### 本地持久化规则

- 开发环境默认开启详细文件记录。正式环境提供独立开关，默认关闭详细文件，可按需开启。控制台打印、文件记录和远程上报分别配置，关闭其中一个不影响其他输出。
- [AdJsonLinesSink](../../Adapters/Runtime/Tracking/Local/AdJsonLinesSink.cs) 使用 512 条队列，单个后台线程按序追加 UTF-8 JSONL。每 **20 条或 10 秒**刷新，失焦或正常退出时尝试刷新，强制结束进程可能丢失尚未落盘的记录。
- 保留最近 **3 个 UTC 日**，总量上限 **5 MB**，每卷约 1 MB。按时间从旧到新清理自有分卷。离线读取时应检查末行是否完整。`SchemaVersion=1` 的顶层 `EventType` 和 `Format` 为名称，`Data` 内枚举按数值解读。
- 队列满、磁盘不足或写入失败时记录丢弃数量和限频告警，不能阻塞展示或奖励回调。文件只用于诊断和分析，不自动回放到 Firebase，避免重复上报。禁止记录玩家身份、广告标识符和未脱敏的错误原文。

### Statistics · 本地统计与持久化

**在 `UnityAdsManager.Init()` 前设置 `config.Tracking.LocalStatistics = true`。** [AdStatisticsSink](../../Core/Statistics/AdStatisticsSink.cs) 与 JSONL、Firebase 接收器独立启用。通过 `UnityAdsManager.Statistics?.Read(AdFormat.REWARDED)` 读取快照。独立使用 `AdFlow` 时，将同一个接收器传入 `new AdTracker(sink)` 并赋给 `AdFlowConfig.Statistics`，退出时由创建方释放。

```mermaid
flowchart TD
    Tracker[AdTracker] -->|IAdEventSink| Sink[AdStatisticsSink]
    Sink --> Manager[AdStatistics · 分发与去重]
    Manager --> Revenue[收益窗口] & Tier[档位表现] & Behavior[观看行为] & Opportunity[展示机会]
    Revenue & Tier & Behavior & Opportunity --> Snapshot[AdStatisticsSnapshot · 只读快照]
    Snapshot -->|IAdStatisticsReader| Decision[决策与模型特征]
    Manager --> Save[AdStatisticsPersistence · 合并保存与恢复]
    Save -->|IAdStatisticsStore| File[AdStatisticsFileStore · 按格式保存 JSON]
```

| 统计组件 | 输入 | 输出与统计范围 |
| --- | --- | --- |
| `AdRevenueStatistics` | 已归属的收益、实际单元与时间 | 按格式和单元维护近期收益与累计次数。V1 只读基准单元，不混入高档收益 |
| `AdTierStatistics` | 加载、过期、提交、确认和失败事件 | 各档加载率、展示率、耗时、库存利用率和连续失败次数 |
| `AdBehaviorStatistics` | 业务请求、确认展示、奖励、收益 | 本次运行、今日和历史累计行为。本次运行计数不跨重启 |
| `AdOpportunityStatistics` | `ShowId`、请求目标、版位、实际档与收益 | 按原目标统计满足率、兜底率和每次机会收益，包含被拦截的请求 |

- **恢复**。首次选档前，[文件存储](../../Adapters/Runtime/Statistics/AdStatisticsFileStore.cs) 分别读取 `Application.persistentDataPath/AdsStatistics/INTER.json` 和 `REWARDED.json`。可通过 `Tracking.StatisticsStore` 替换存储。文件异常时该格式从空摘要启动。
- **更新**。`Session` 每次启动清零，`Today` 按 UTC 日切换，`Lifetime` 跨运行累计。每个实际单元与档位保留最近 10 笔 eCPM，按回调顺序更新。每个格式分别保留最多 128 条加载关联和 128 条展示关联，优先淘汰已结算记录。超出窗口的旧回调可能无法关联或去重，完整分析使用事件明细。
- **结算**。`ShowId` 固定请求目标与版位。收益早到时先更新单元窗口，平台确认展示后才结算档位与机会收益。`PendingRevenue` 标出缺少收益的展示，机会未结束或有待结算金额时 `RevenuePerOpportunity` 为空。无分母的比率为空。
- **保存**。[持久化模块](../../Core/Statistics/Persistence/AdStatisticsPersistence.cs) 从首次变更起合并 1 秒内的更新，后台写临时文件后替换。失焦、`FlushTracking()` 和正常退出会等待保存。失败保留内存数据，下次变更或刷新时重试。强制结束进程可能丢失尚未保存的更新。

#### 可计算指标与动态升降档

接入本地持久化或分析平台后，可在覆盖完整的观察窗口内按下表计算。加载按 `LoadId` 去重，展示按 `ShowId` 去重，收益按 `RevenueId` 去重。分母为零时显示暂无样本。表中 **★** 为动态升降档优先观察的六项指标。

| 指标 | 计算方法 | 统计范围与用途 |
| --- | --- | --- |
| ★ 各档位加载成功率 | 加载成功数 ÷ 有最终结果的加载请求数 | 按实际请求档位统计。每次重试独立计数，首发和重试可分开看 |
| ★ 各档位实际展示成功率 | 平台确认展示数 ÷ 提交平台展示数 | 按实际提交档位统计，展示前被拦截的请求不进入分母 |
| ★ 各档位平均加载耗时 | 有效加载耗时总和 ÷ 有有效耗时的完成请求数 | 按实际请求档位统计，成功、失败分列，退避等待单独计算 |
| ★ 各档位过期率 | 确认过期的库存数 ÷ 加载成功库存数 | 按加载成功批次跟踪同一 `LoadId`，另报尚未使用或结束的库存数 |
| ★ 各档位实际 eCPM | 已归属的美元收益总和 ÷ 实际展示成功数 × 1000 | 按实际展示档位统计，同时报告收益回调覆盖率，不能只对收到收益的展示取平均 |
| ★ 每次业务展示机会产生的平均收益 | 归属于该批请求的美元收益总和 ÷ 业务展示请求数 | 按请求时目标档位和版位统计。包含无库存、忙碌及失败请求，兜底收入计入原机会 |
| 广告库存利用率 | 最终成功展示的库存数 ÷ 加载成功库存数 | 对同一批加载成功的库存按 `LoadId` 统计，不能用占用次数代替成功展示次数 |
| 展示请求满足率 | 实际展示成功数 ÷ 业务展示请求数 | 包含未提交平台的请求，反映玩家请求后能看到广告的比例 |
| 兜底使用率 | 兜底展示成功数 ÷ 实际展示成功数 | 目标未知的展示单列，不能默认算作兜底 |
| 奖励达成率 | 收到有效奖励的成功激励展示数 ÷ 激励广告展示成功数 | 仅统计 `REWARDED`，重复奖励不重复计数 |

**决策时用每次展示机会收益比较策略，用其他五项解释差异。** 例如在相同版位、可比人群中，两种策略各有 100 次展示请求。高档策略展示 40 次，实际 eCPM 为 30 美元，每次机会收益为 0.012 美元。中档策略展示 80 次，实际 eCPM 为 20 美元，每次机会收益为 0.016 美元。这个示例说明更高的单次展示价格可能被较低的填充率抵消。后续应结合耗时、过期和展示失败数据，在价格与填充率之间选择收益更好的档位。

分析时按应用版本、广告格式、业务版位和策略版本分组，保留原始量、排除测试流量后的样本量及各指标分母。单列未完成加载、未结束库存、迟到或未匹配收益。观察期未结束或历史缺失时标记样本不完整。升降档阈值通过对照实验确定。

## 平台与工具

### Contracts · 核心与外部的边界

| 核心接口 | 输入 → 输出 | 实现位置 |
| --- | --- | --- |
| `IAdLoader`、`IAdPresenter` | 加载计划、就绪查询、展示会话 → 平台回调 | [MAX 适配器](../../Adapters/Ads/Unity/Max/MaxFullScreenPlatform.cs) 或 [模拟平台](../../Adapters/Ads/Simulated/SimulatedAdPlatform.cs) |
| `IAdDecisionRuntime` | 格式、决策快照 → 设备信息和存取结果 | [AdDecisionRuntime](../../Adapters/Runtime/Decision/AdDecisionRuntime.cs) |
| `IAdEventSink` | 标准化事件 → 统计、文件或宿主转发 | `Core/Statistics/` 和 `Adapters/Runtime/Tracking/` |
| `IAdStatisticsReader`、`IAdStatisticsStore` | 格式、统计状态 → 只读快照或持久化结果 | 统计层提供读取接口，运行环境实现文件存取 |

### Adapters 与 Utils · 平台回调和公共能力

- `Adapters/Ads/` 订阅与解绑 MAX 回调，把加载结果交回库存，把展示、奖励、收益和关闭交回绑定的会话。
- `Adapters/Runtime/` 负责设备信息和存储。Unity 与 Firebase 类型不进入 `Core/`。
- [Utils/Scheduling](../../Utils/Scheduling/IScheduler.cs) 用单调时间计算耗时，提供延迟执行和取消句柄。零延迟也排队执行，避免在平台回调内同步补货。[Utils/Logging](../../Utils/Logging/AdsLog.cs) 统一输出日志。

**回调匹配**。能原样传回请求 ID 的适配器实现 [IAdRequestLoader](../../Core/Contracts/Loading/IAdRequestLoader.cs)。成功和失败均须回传本次 `loadId`，缺失或不一致的结果直接忽略。现有 MAX 适配器继续使用 `IAdLoader`，按格式、单元和 `Loading` 状态核对。MAX 当前回调没有提供原请求 ID，同单元重试开始后无法可靠区分上一请求的迟到结果。不能用最近一次发单的 ID 给旧回调补标。

### Firebase Analytics 与 BigQuery 适配

1. **宿主控制上报**。Firebase 初始化完成且用户同意状态允许后才启用 `FirebaseEventSink`。测试默认使用内存接收器，不发真实广告请求或分析事件。内部 ID 只用于关联，不能消除 MAX 同一单元、同一版位连续展示时的回调歧义。
2. **统一事件映射**。[FirebaseEventSink](../../Adapters/Runtime/Tracking/Firebase/FirebaseEventSink.cs) 用 `ls_ad_event` 记录 `event_type`、`occurred_at_ms` 和各阶段关联键与结果。`ls_ad_sample`、`ls_ad_environment`、`ls_ad_player`、`ls_ad_candidate` 分别记录输入、环境、玩家和每档候选。每条都有独立 `event_id` 和公共的 `schema_version`、`tracking_session_id`、`event_seq`、`ad_format`。用 `source_event_id` 回连主事件，再按 `sample_kind` 区分 `prediction` 与 `current`。每条最多 25 个参数，布尔用 0/1，金额用双精度，超过 100 字符的字符串会告警并省略。
3. **保留既有口径**。游戏原有 `ls_ad_show` 和 `ls_ad_impression` 保持原样，适配器不重复上报这两个事件。`RevenuePaid` 的 `revenue_id` 由 SDK 单独生成，尚未与游戏原埋点共享。训练时只取一套收益明细，不能把两套金额相加或按时间猜测关联。
4. **导出与关联**。通过 Firebase 项目关联 BigQuery，客户端仅写 Analytics。按应用、数据流、版本和日期读取 `events_YYYYMMDD`，从 `event_params` 按类型提取参数。用 `(stream_id, event_id)` 去重明细，按运行 ID 加 `LoadId` 或 `ShowId` 分别聚合，再关联按 `(stream_id, revenue_id)` 去重的收益。先聚合再连接，避免一条收益被多个事件重复累加。跨日回调按请求归属日回填，日内表仅用于预览。
5. **适配历史数据**。按应用分别配置数据集、事件名、格式映射和单元范围。Pixel Ants Colony 使用 `ad_impression` 的 `INTER`、`REWARDED`，不能直接套用其他应用的 `ls_ad_impression`。缺少关联 ID 的历史数据单列，不按时间就近匹配。

参考 [Firebase Unity 事件记录](https://firebase.google.com/docs/analytics/unity/events)、[GA4 采集限制](https://support.google.com/analytics/answer/9267744)、[Firebase 关联 BigQuery](https://firebase.google.com/docs/projects/bigquery-export) 和 [BigQuery 导出字段](https://support.google.com/analytics/answer/7029846)。

#### V1 发布前的接入与验收

<details>
<summary>查看 Unity 接入示例</summary>

在 `Init` 前配置 [AdsConfig.Tracking](../../Host/Unity/Tracking/AdTrackingOptions.cs)。下面的变量与回调由游戏提供。`ForwardIfAllowed` 每次检查用户同意状态和 Firebase 初始化结果，将字典中的字符串、长整数和双精度值转为对应的 Firebase 参数，再调用 `FirebaseAnalytics.LogEvent`。

```csharp
config.Tracking.LocalFiles = enableLocalDiagnostics;
config.Tracking.LocalStatistics = enableLocalStatistics;
config.Tracking.Samples.Player = () => allowPlayerStats ? ReadPlayerSnapshot() : (AdPlayerSnapshot?)null;
config.Tracking.Samples.Environment = () => new AdEnvironment
{
    Country = country,
    DeviceBrand = brand,
    DevicePerformance = performanceTier,
    InstallDays = installDays,
    PlayerSegment = segment,
    StrategyVersion = strategyVersion,
    ConfigVersion = configVersion,
    ExperimentGroup = experimentGroup,
    IsTest = isTestTraffic
};
config.Tracking.Samples.FloorUsd = (format, unit) => ReadEffectiveFloorUsd(format, unit);
config.Tracking.Sink = new FirebaseEventSink(ForwardIfAllowed);
```

</details>

正式包默认关闭本地文件。没有接收器时初始化会告警，无权上报或转发方法跳过时也不会产生云端样本。发布前检查已关联 BigQuery 的数据流，按目标数据集、应用 ID 和属性时区的起止日期筛选。分版本、格式和数据流核查原始量、去重量和断链数，仅把明确标记的 `production` 用于正式分析。测试、未知、缺键和缺少安装标识的样本需单查。

检查 `bad_candidates`、`missing_floor`、`missing_config`、`bad_show_chain` 与 `revenue_coverage`。`snapshots_with_player / snapshots` 衡量玩家分片覆盖率，不能证明每个字段都有值。`ls_ad_player` 与其他子事件共享 `source_event_id` 和 `sample_kind`。未授权或旧版本可能没有该分片。完全未上报的机会需与游戏入口计数对账。

## 模型与样本

**V0 用规则选档，V1 估价格，V2 评估各档，V3 比较每次业务机会收益。** 这是能力演进，不是四次串行调用。V0 无需训练，作为长期对照和兜底；后续版本可复用原始特征，不强制训练或部署三个模型。

**当前实现**：[AdTierModel](../../Core/Decision/AdTierModel.cs) 仅支持中档起步、可用时保持、不可用时降一档。下文的完整 V0 和 V1～V3 均为设计，旧训练脚本已移除。参数依据见 [Pixel Ants Colony 30 天广告收益分析](PixelAntsColony-广告收益数据分析.md)。

```mermaid
flowchart TD
    Root[广告训练样本] --> Game[游戏业务数据] & Runtime[设备环境数据] & Core[广告行为数据] & Config[策略配置数据]
    Game --> G["游戏提供<br/>关卡、活跃天数<br/>付费情况、游戏时长"]
    Runtime --> R["Runtime 自动获取<br/>型号、系统、网络<br/>品牌与性能由宿主补充"]
    Core --> C["Core 自动采集<br/>加载、库存、展示<br/>奖励、收益、兜底"]
    Config --> P["Configuration 提供<br/>底价、配置版本<br/>策略版本、实验组"]
    G & R & C & P --> Tracker[AdTracker]
    Tracker --> File[本地 JSONL]
    Tracker --> Firebase[Firebase Analytics] --> BQ[BigQuery]
    BQ -->|历史回放与评估| V0["V0 本地规则<br/>目标档位与原因"]
    V0 -.价格基线.-> V1["V1 价值预测<br/>基准展示 eCPM"]
    V1 -.增加候选底价与加载结果.-> V2["V2 档位预测<br/>加载概率、展示价格、耗时"]
    V2 -.增加玩家、库存与兜底结果.-> V3["V3 综合决策<br/>每次机会预期收益、推荐档位"]
    classDef game fill:#e3f2fd,stroke:#4285f4,color:#17324d
    classDef core fill:#e8f5e9,stroke:#43a047,color:#17324d
    classDef config fill:#fff3e0,stroke:#fb8c00,color:#604020
    classDef model fill:#f3e5f5,stroke:#9575cd,color:#493669
    class Game,G game
    class Runtime,R,Core,C,Tracker core
    class Config,P,V0 config
    class V1,V2,V3 model
```

### 四个阶段的输入与输出

虚线表示能力扩展。BigQuery 用于离线回放、训练和评估，不参与手机实时选档。决策时只读当时已知的状态、统计与生效配置，预测后才到达的收益不回填。各策略最终由决策层向 Routing 提交一个目标档位，向 Tracking 记录依据。

| 阶段 | 预测时输入 | 输出 | 验证依据 |
| --- | --- | --- | --- |
| V0 规则 | 目标与实际档、近期收益、会话频次、展示间隔、加载表现、冷却状态、地区与格式底价表 | 目标档、参考价和升降档原因 | 先回放价格误差，再对照单基准档验证机会收益、展示满足率与等待时间 |
| V1 价值预测 | 同安装、同格式、同基准单元的历史价格、次数与间隔；评估地区、设备、关卡和会话特征 | 下一次有效基准展示的预期 eCPM，可选 P25/P50/P75；不直接选档 | 美元收益 × 1,000。按新日期、格式和历史长度对比最近一次、近三次均值与 V0 加权价；分位预测另验覆盖率 |
| V2 档位预测 | V1 可用特征、每个候选的生效底价及其与参考价的比值、上轮结果、分档加载与展示历史 | 每档加载成功概率、成功展示时的预期 eCPM、预计加载耗时 | 按 `LoadId` 核实成败与耗时，按实际展示归属收益。未请求档没有标签，重试单列 |
| V3 综合决策 | 候选效果估计、玩家分层、已知场景、库存、缓存年龄、历史等待与兜底表现 | 各目标档预期美元收益/业务机会；在满足展示率与等待限制的候选中推荐档位 | 按 `ShowId` 纳入全部机会和兜底收益。确认未展示计零，收益未到不能当零。用对照实验比较策略 |

V3 比较 **目标档展示概率 × 目标档单次收益 + 基准兜底展示概率 × 基准单次收益**。两种结果互斥，单次收益为 eCPM ÷ 1000。目标就是基准档时只算一次。加载成功率不能直接当成展示概率。

### V0 规则参数（候选，未上线）

| 环节 | 建议规则 | 边界与验证 |
| --- | --- | --- |
| 冷启动 | 无可靠历史先选 Base；有 1～2 条时保留最近值作参考，暂不据此升档 | 三条才启用完整加权公式。回放主体已有十次历史，短历史策略尚未验证 |
| 参考价 | `0.7 × LastEcpm + 0.3 × MeanLast3Ecpm`，均值包含最近一次 | 同格式、同单元计算，真实零值保留。高档成交价不能混入基准窗口；基准过旧时不据此自动上探 |
| 时间与频次 | 短间隔、高频会话限制连续上探；间隔较长重新比较近期均值与上个展示日均价 | 不固定乘 `1.2`，不对第 5 次再打八折，不在零点清空历史。切换阈值与有效期需回放验证 |
| 候选底价 | 按平台、格式、地区和配置版本读取有效单元表，以 P50/P75/P90 作为实验参考，档数不写死 | 分位数不是填充率。地区或底价无法与 MAX 对齐时使用已核实的默认配置，否则回到 Base；不按档号猜价格 |
| 调档保护 | 价格支持且目标稳定展示才上探；本轮最终明确无填充时可降档并冷却。网络异常、在途、过期或单纯兜底不等于无填充 | 按真实轮次结算，重试和预推不重复计数。连续成功次数、近期加载窗口、成功率阈值、步长和冷却轮数均待多档实验，非生产常量 |

预推仅使用 `prediction` 快照截止 `CapturedUtcMs` 时已知的数据，同次运行只取 `Sequence <= ThroughSequence`。采用时的 `current` 和事后收益不能倒填。未尝试的档位没有真实标签，确认未展示的机会收益为零，展示成功但收益未到时保留待结算状态。

下面四张表按**首次计划使用阶段**列出参数，后续可复用。「已采集」包括原始数据齐全、可直接推导的指标，不代表已接入决策或已在目标游戏上报。单独注明云端与端侧差异。正式包默认关闭本地文件，游戏侧远程上报仍需验收。

### 1. 游戏业务数据

**V1 起评估，V3 扩展玩家分层。** 在 `Init` 前绑定 `Samples.Player` 返回 [AdPlayerSnapshot](../../Core/Tracking/Samples/AdPlayerSnapshot.cs)，安装天数和分层沿用 `Samples.Environment`。未授权时留空，保留真实的 `0` 和 `false`。

| 数据 | SDK 字段 | Firebase 参数 | 首用阶段 | 当前采集 |
| --- | --- | --- | --- | --- |
| 当前关卡 | `CurrentLevel` | `current_level` | V1 候选 | 游戏展示事件抽样已有 `level_id`，端侧缺选档时关卡；不能倒填未来展示的关卡 |
| 累计游戏秒数 | `TotalPlayTime` | `total_play_time_sec` | V3 | 缺累计有效游戏时长 |
| 今日游戏秒数 | `TodayPlayTime` | `today_play_time_sec` | V3 | 缺当日有效游戏时长 |
| 累计活跃天数 | `ActiveDays` | `active_days` | V3 | 缺游戏活跃天数 |
| 累计启动次数 | `SessionCount` | `session_count` | V1 候选 | 游戏已有 `ga_session_number`，不等于启动次数；缺游戏启动计数 |
| 是否曾付费 | `IsPayer` | `is_payer` | V3 | 缺付费标记或完整付费次数 |
| 累计付费美元 | `TotalPurchaseUsd` | `total_purchase_usd` | V3 | 缺内购金额 |
| 付费次数 | `PurchaseCount` | `purchase_count` | V3 | 缺成功付费次数 |
| 距上次付费天数，未付费留空 | `DaysSinceLastPurchase` | `days_since_last_purchase` | V3 | 缺上次付费日期或间隔天数 |
| 获客渠道分类 | `AcquisitionChannel` | `acquisition_channel` | V3 | 云端已采集首次来源，游戏自定义分类需映射 |
| 安装天数 | `InstallDays` | `install_days` | V1 候选 | 云端可算首次触达天数，精确安装天数缺安装日期 |
| 玩家分层 | `PlayerSegment` | `player_segment` | V3 | 缺游戏分层结果 |

### 2. 设备环境数据

**云端训练和手机选档分开看。** GA4 导出字段可用于分析。[Unity 宿主](../../Host/Unity/Tracking/AdTrackingOptions.cs) 只能使用选档当时能取得、含义一致的信息。

| 数据 | SDK 字段 | 首用阶段 | 当前采集 |
| --- | --- | --- | --- |
| 平台、系统、型号 | `Platform`、`OsVersion`、`DeviceModel` | 平台 V0，系统与型号 V1 候选 | 已采集，系统版本可提取主版本 |
| 品牌 | `DeviceBrand` | V1 候选 | 云端已有 `device.mobile_brand_name` 字段，端侧尚未自动读取 |
| 国家或地区 | `Country` | V0 底价匹配，V1 候选 | 游戏云端已采集 `geo.country`，端侧缺与 MAX 底价地区一致的来源 |
| 性能等级 | `DevicePerformance` | V3 | 缺设备性能分级 |
| 网络可达类型 | `NetworkType` | V2 | 已采集 |
| 当地小时、星期、时区偏移分钟 | `LocalHour`、`DayOfWeek`、`OffsetMinutes` | V3 | 已采集 |
| 管理器运行毫秒数 | `SessionDurationMs` | V3 | 已采集 |
| 应用版本 | `AppVersion` | 全阶段分组 | 已采集 |

`geo.country` 是 GA4 根据事件发生时的 IP 推断的国家或地区，不是安装国家，也不等同于手机系统地区。按国家分析可直接使用该字段。若用于端侧预测，需先核对取值来源、编码及缺失处理。

### 3. 广告行为数据

**Core 自动记录事件与库存快照，统计特征按历史计算。**

| 数据 | 字段或指标 | 首用阶段 | 当前采集 |
| --- | --- | --- | --- |
| 广告格式 | `Format` → `ad_format` | V0 | 已采集 |
| 展示收益、渠道、精度 | `RevenueUsd`、`Network`、`Precision` | V0 历史，V1 标签 | 已采集平台返回值，回调缺失时金额未知 |
| 最近 eCPM、近三次均值、次数、距上次收益秒数 | `last_ecpm`、`mean_last_3_ecpm`、`prior_count`、`seconds_since_last` | V0 | 已采集，按格式、基准单元、收益与时间排序。与距上次展示秒数区分 |
| 上个展示日均价 | 同安装、格式、单元的日收益与有效次数 | V0 候选 | 游戏云端已采集展示金额和日期；本地缺按展示日保留的单元汇总，需统一日界线 |
| 历史均值与波动 | `MeanLast5Ecpm`、`MeanLast10Ecpm`、`EcpmStdDev`、`EcpmTrend` | V1 扩展 | 已采集，使用按时间排列的收益序列 |
| 近期极值、上次渠道、累计收益 | `MaxLast10Ecpm`、`MinLast10Ecpm`、`LastNetwork`、`HistoricalRevenue` | V1 扩展 | 已采集，使用收益金额、时间及渠道 |
| 上次目标、实际档、可用结果、预推假设 | `PreviousTier`、`PreviousActualTier`、`PreviousAvailable`、`AssumedAvailable` | V0 | 已采集 |
| 加载、重试、耗时与失败原因 | `LoadId`、`RetryCount`、`LoadDurationMs`、`ActualTier`、`ErrorCode` | V0 反馈，V2 标签 | 已采集，平台未返回错误码时保留失败分类 |
| 加载量、成功率、耗时、过期率 | `LoadCount`、`LoadSuccessRate`、`AverageLoadTime`、`ExpirationRate` | 成功率 V0，其余 V2 | 已采集真实加载终态与时间；本地已有累计值，缺近期滑动窗口 |
| 连续命中、失败轮数与冷却 | `ConsecutiveSuccesses`、`ConsecutiveFailures`、`CooldownRemaining`（拟） | V0 | 缺按决策轮次结算的持久化状态，不能用连续请求失败次数替代 |
| 展示量、展示成功率 | `ShowCount`、`DisplaySuccessRate` | V2 | 已采集，按 `ShowId` 关联平台提交和展示确认 |
| 档位和机会收益 | `AverageEcpm`、`RevenuePerOpportunity` | V0 评估，V2 档位，V3 机会 | 已采集，按 `ShowId` 关联业务请求、实际展示和收益，含兜底 |
| 连续失败与最近结果 | `ConsecutiveLoadFailures`、`ConsecutiveDisplayFailures`、`SecondsSinceTierSuccess`、`LastLoadError`、`LastDisplayError` | V2 | 已采集，按实际档、时间、结果与错误分类还原 |
| 各档库存、退避与缓存年龄 | `State`、`IsRetrying`、`CacheAgeMs` | V3 | 已采集 |
| 库存汇总 | `BaseReady`、`TargetReady`、`ReadyUnitCount`、`LoadingUnitCount`、`BaseCacheAge` | V3 | 已采集，使用候选档、状态和缓存年龄。目标未确定时 `TargetReady` 缺目标档 |
| 展示机会、拒绝、等待、兜底、奖励 | `ShowId`、`RejectReason`、`ShowWaitMs`、`IsFallback`、`RewardReceived` | V3 标签与历史 | 已采集，含被拦截请求 |
| 业务版位 | `Placement` | V3 | 展示时已采集，提前选档时缺未来版位 |
| 本次展示量与奖励达成率 | `SessionShowCount`、`RewardCompletionRate` | 频次 V0，奖励 V3 | 已采集，使用运行 ID、展示确认和首次有效奖励；GA4 会话与 SDK 运行边界需对齐 |
| 今日和历史展示量、距上次展示秒数 | `TodayShowCount`、`HistoricalShowCount`、`SecondsSinceLastShow` | 间隔 V0，展示量 V1 候选 | 已采集展示确认与时间，跨运行条件见下方 |

**跨运行历史**。PDF Viewer 云端可用 `stream_id` 和 `user_pseudo_id` 串联同一安装，七天窗口不能代表全部历史。SDK 本地文件缺稳定安装标识，轮转后还可能缺早期事件。`SessionId` 只能标识一次运行。

### 4. 策略配置数据

**V0 就需要生效底价。** 候选单元来自路由，宿主提供地区底价和版本。决策与采集应共用同一份生效配置。区分广告 ID、价格档数和实际请求数：仅按计划补目标与基准，重合时只补一次。地区共享 ID 或独立 ID 尚未定案，不能用 ID 单独推断价格。版本、实验组与测试标记用于分组和追溯。

| 数据 | 字段 | 首用阶段 | 当前采集 |
| --- | --- | --- | --- |
| 档位总数、候选档、单元 | `TierCount`、`Tier`、`AdUnitId` | V0 | 已采集，档数取候选数量 |
| 有效美元 eCPM 底价 | `FloorUsd` | V0 | 已有采集入口，缺各地区单元生效底价。未知与明确无底价分开记录 |
| 底价相对参考价 | `FloorUsd / ReferenceEcpm` | V2 | 缺生效底价与选档时参考价；分母为零或未知时留空 |
| 调档依据 | `ReferenceEcpm`、`TargetEcpm`、`PriceTier`、`DecisionReason`（拟） | V0 | 缺选档时价格、建议档和具体升降档原因；规则阈值需能按版本还原 |
| 探索与选择概率 | `IsExploration`、`SelectionProbability`（拟） | V0 记录，V2/V3 评估 | 缺实际选择机制与概率。确定性策略未选档无结果，不能据此估计换档收益 |
| 策略版本 | `StrategyVersion` | 全阶段追溯 | 已采集，默认 `rule-v1`，切换策略时需更新 |
| 配置版本 | `ConfigVersion` | 全阶段追溯 | 缺生效配置版本号 |
| 模型版本 | `ModelVersion` | 模型启用后追溯 | 当前规则阶段不适用，启用后需传模型版本 |
| 实验组 | `ExperimentGroup` | 全阶段对照实验 | 缺实验分组结果 |
| 测试流量 | `IsTest` | 全阶段过滤 | 开发包已采集，正式包缺测试流量标记 |
| 选档原因 | `SelectionReason` | 全阶段追溯 | 已采集，区分规则、模型或回退 |

### BigQuery 已有数据对照

**目标游戏：Pixel Ants Colony。** [30 天分析报告](PixelAntsColony-广告收益数据分析.md)使用 `pixel-ants-colony.analytics_547473200` 的 Android 原始日内表。可做 V0 价格回放及 V1 离线实验，尚未确认基准单元映射，不能替代 V2 多档加载或 V3 全机会样本。以下 PDF Viewer 仅为其他应用接入参考，不与游戏合并训练。

**2026-12-14 实查 PDF Viewer，不是目标游戏。** 数据集 `pdf-app-b39bb.analytics_553074468`，应用 `com.octopus.pdf.viewer`。最新日表为 12 月 12 日，取 2026-12-06 至 12-12 七张日表，不含日内表，近期数据可能回补。原始 11,181 条，按流和安装排除窗口内出现 `SM-S9010` 或 `debug_event=1` 的测试流量及缺安装键记录（本次均为 0），保留 11,181 条、1,110 个安装。

| Android 版本 | 全部事件 | `ls_ad_impression` 收益记录 | 符合 V1 基准单元的插屏 |
| --- | ---: | ---: | ---: |
| 1.5.7 | 9,208 | 334 | 62 |
| 1.5.5 | 1,191 | 11 | 2 |
| 1.5.4 | 147 | 2 | 0 |
| 1.4.3 | 167 | 8 | 3 |
| 其余 10 个版本 | 468 | 0 | 0 |
| **合计** | **11,181** | **355** | **67** |

**PDF Viewer 旧口径下有 67 条基准插屏收益，涉及 28 个安装，没有激励收益样本。** 其余为开屏 172 条、横幅 93 条、原生 23 条。355 条都有唯一收益 ID、有效美元金额、单元和来源。

| 数据来源 | BigQuery 实测可复用 | 缺口与限制 |
| --- | --- | --- |
| 游戏业务 | `user_first_touch_timestamp`、`traffic_source.source` 各 11,181/11,181。`ga_session_id` 4,925 条，`engagement_time_msec` 1,246 条 | 首次触达不等于安装，会话不等于启动，参与时长不等于有效游戏时长。未见关卡、付费、玩家分层字段 |
| 设备环境 | 国家 `geo.country`、平台、系统、版本各 11,181/11,181。品牌 10,948、型号 10,946 条。基准插屏国家 67/67，品牌与型号各 66/67 | 分析可复用，端侧需同口径输入。未见网络类型、性能等级参数 |
| 广告行为 | 按 `opportunity_id` 匹配，开屏 240/240、插屏 209/224 有对应结果。另 15 次插屏未配对，不计为失败 | **0/355 条收益有 `opportunity_id` 或 `show_id`**。无法把收入归给某次机会或兜底，不按时间猜测 |
| 策略配置 | `ad_unit_name` 可定位已展示单元 | 未见完整候选集、底价、配置版本与实验组。新版 `ls_ad_event`、`ls_ad_sample`、`ls_ad_environment`、`ls_ad_candidate`、`ls_ad_player` 均为 0 条 |

## 附录

### 接入迁移

`AdDecisionHistory` 已移除 `LastPaidTarget`、`LastPaidTier`、`LastPaidUnit`、`LastPaidPlacement`、`LastRevenueUsd`、`LastEcpm`、`Network`、`Precision`。旧 JSON 中的额外字段会被忽略，目标和展示状态继续恢复。旧收益缺少完整窗口与回调时间，不导入统计。外部调用方请改用 `Read(format).Baseline(baseId)` 获取基准收益，按笔归属与精度查询 `RevenuePaid` 明细。使用 `AdPreloadRouter` 的预编译调用方需重新编译。

项目内引用已同步调整。外部项目直接使用下列公开类型时，需要更新 `using` 并重新编译。只调用 `AdFlow` 的代码可以继续使用 `LSFramework.Ads.Flow`。

| 公开类型 | 新命名空间 |
| --- | --- |
| `AdShowFlow`、`AdShowSession` | `LSFramework.Ads.Flow.Show` |
| `AdPreloader` | `LSFramework.Ads.Inventory.Loading` |
| `AdShowReservation` | `LSFramework.Ads.Inventory.Reservation` |
| `AdEvent`、`AdEventData`、`AdEventType`、`AdLoadReason`、`AdRejectReason` | `LSFramework.Ads.Tracking.Events` |

### 更换宿主时如何复用核心

以同一款 Android 游戏从 Unity 迁到其他宿主、继续使用 AppLovin MAX 为例。新版设计将选档、兜底、库存和展示会话都放在 `Core/`。核心只接收业务请求和普通 C# 事件，例如“激励单元加载成功”。谁把这条事件交给核心，由启动时注入的实现决定。

| 模块 | 迁移到新宿主时的处理 |
| --- | --- |
| `Core/` | 新宿主支持核心所需的 .NET 目标框架时，可以复用同一套 C# 源码。核心能否复用同一个已编译程序集，取决于新宿主的运行时和打包方式。 |
| `Host/` | 将新宿主的启动、前后台和业务入口接到核心，把奖励和关闭结果送回对应调用方。原 Unity 场景组件由新宿主的生命周期入口接替。 |
| `Utils/Scheduling/` | 新宿主传入能将 `Post` 排队到主线程的 `SynchronizationContext`。其他线程模型可自行实现 `IScheduler`。 |
| `Adapters/Runtime/` | 用新宿主的设备信息和本地存储实现相同的接口。若需保留用户的历史 eCPM，还要能读到原存储或迁移对应数据。 |
| `Adapters/Ads/` | 当前设计通过 MAX Unity 插件调用广告。离开 Unity 后，即使仍用 MAX，也要对接目标宿主可用的 SDK 或绑定。例如对接 MAX Android SDK，再将加载、奖励、收益和关闭回调转换为同一组核心事件。 |

**新宿主的运行时决定复用方式。** 支持兼容 .NET 的宿主可以直接接入 `Ads.Core`。若改为纯 Kotlin 的 Android 应用，直接使用这套 C# 实现需要随应用集成兼容的 .NET 运行时，并提供 Kotlin 与 C# 的互调入口；若应用要求完全原生，则需用 Kotlin 实现核心规则，可沿用相同的状态定义和测试场景验证行为。

<details>
<summary>旧版结构与兼容行为</summary>

旧版的组织单位是广告格式。同一格式只配置一个 Ad Unit，所以 `AdRewarded` 的就绪状态、待发奖励和当前版位都可以挂在一个组件上。图中的实线标出调用和持有关系，虚线标出继承、回调和反向依赖。

```mermaid
flowchart TD
    Game["游戏侧 · 启动、关卡、购买、埋点"]
    Manager["AdsManager · 静态 API + Unity 场景组件<br/>AdsConfig、初始化、去广告、全屏互斥、冷却、格式选择"]
    Full["AdInterstitial / AdRewarded / AdOpenAd<br/>每种格式一个 ID，处理加载、展示及各自回调"]
    Banner["AdmobBanner<br/>创建、展示、销毁横幅"]
    Base["AdBase : MonoBehaviour<br/>订阅生命周期、在途和展示状态、看门狗、重试计时"]
    MAX["AppLovin MAX Unity SDK<br/>MaxSdk / MaxSdkCallbacks"]
    Game -->|Configure、Init、请求展示| Manager
    Manager -->|Inspector 引用、预加载和展示| Full
    Manager -->|Inspector 引用、购买去广告时隐藏| Banner
    Manager -->|InitializeSdk| MAX
    Full -.->|继承| Base
    Banner -.->|继承| Base
    Full -->|Load、IsReady、Show| MAX
    Banner -->|CreateBanner、ShowBanner、DestroyBanner| MAX
    MAX -.->|格式事件| Full
    MAX -.->|横幅事件| Banner
    Base -.->|通知会话开始、点击和关闭| Manager
    Full -.->|读取配置、转发收益| Manager
    Banner -.->|读取配置、转发收益| Manager
    Manager -.->|展示尝试、收益、业务结果| Game
```

| 从游戏入口看 | 旧版实际行为 |
| --- | --- |
| 初始化 | `Init` 区分游戏启动放行和 MAX 就绪。超时可以先放行，MAX 晚到后仍启动预加载。已启用时，激励独立预加载，插屏和开屏还要检查去广告状态。 |
| 插屏 | `ShowInterstitial` 先检查去广告、冷却和全屏占用。开屏首次就绪时优先展示，之后优先插屏，插屏无货时仍可用开屏。旧版在 iOS 禁用开屏。任一全屏广告关闭都会重置插屏冷却。 |
| 激励 | `TryShowRewarded` 区分“发起展示”“收到奖励”“关闭”。奖励由 `OnAdReceivedRewardEvent` 触发，一次展示最多交付一次。购买去广告后，玩家仍可主动看激励。 |
| 横幅 | 类名为 `AdmobBanner`，实际调用 `MaxSdk`。备份中的管理器只在去广告时调用 `Hide`，没有调用横幅的 `Load`；该组件的 `Load` 会直接进入展示流程。 |
| 数据 | `AdPlacement` 表示业务触发位置，`AdFormat` 保留已上线的全屏格式名。`OnAdShow` 在发起尝试时触发；并非每个被拦截的入口都会触发。各组件把展示收益经 `ReportAdRevenue` 转给游戏侧。 |

源码入口见 [AdsManager.cs](../../Backups/Ads/AdsManager.cs)、[AdBase.cs](../../Backups/Ads/AdBase.cs) 和 [AdRewarded.cs](../../Backups/Ads/AdRewarded.cs)。`Backups/` 由 Git 忽略，源码链接用于本地对照。

</details>

相关文档　[变现策略背景](AppLovin-MAX-广告变现策略总结.md) · [命名规范](../../AGENTS.md#命名规范)
