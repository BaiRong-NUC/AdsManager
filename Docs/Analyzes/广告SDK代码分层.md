# 广告 SDK 代码分层

## 旧版实际结构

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

## 新版结构定义

展示请求从游戏业务进入**宿主接入层 → C# 核心 → 广告平台适配层 → 广告 SDK**。环境适配层提供设备信息和存储，`Utils/Scheduling/` 提供公共计时与调度。层名与目录按职责命名，当前宿主是 Unity，当前广告平台是 AppLovin MAX。`Ads.Core` 可以在普通 .NET 进程运行，业务版位 `Revive`、`GameWin` 等由游戏提供。[需求背景](AppLovin-MAX-广告变现策略总结.md)

### 项目分层速览

从上往下读，游戏提出一次广告需求，流程层决定能否展示，策略层决定提前加载哪个单元，库存层记录哪些单元真正可用。**预加载经过策略层；玩家点击后，流程层直接向库存层取已就绪的广告。**

```mermaid
flowchart TB
    Game["游戏业务层<br/>关卡预加载 · 复活入口 · 奖励交付"]
    Host["宿主接入层 · Host/<br/>AdsManager 接收请求，转交游戏回调"]
    subgraph Core["纯 C# 核心 · Ads.Core"]
        Flow["流程层 · Core/Flow/<br/>展示资格、全屏互斥、奖励与关闭"]
        Route["策略层 · Core/Routing/<br/>将档位映射为 Ad Unit<br/>分别检查目标档与基准档"]
        Stock["库存层 · Core/Inventory/<br/>复用缓存与在途请求，按单元补货"]
        Data["决策层 · Core/Decision/<br/>根目录：输出档位 ID，预推成败分支<br/>Data/ · 档位与历史数据格式<br/>Revenue/ · 记录反馈与展示收益<br/>Configuration/ · 远程配置（预留）"]
        Port["平台接口层 · Core/Contracts/<br/>广告操作与事件、设备信息与历史存取"]
        Flow -->|初始化、展示后补货| Route
        Data -->|本轮目标档位| Route
        Route -->|目标档与基准档各补所缺| Stock
        Flow -->|优先占用目标档，其次基准档| Stock
        Stock -->|加载、查询| Port
        Flow -->|提交已绑定的展示会话| Port
        Data <-->|读取设备与历史<br/>接收加载结果与展示收益| Port
    end
    AdAdapter["广告平台适配层 · Adapters/Ads/<br/>执行加载与展示，转交加载结果、展示与收益回调"]
    Env["环境适配层 · Adapters/Runtime/<br/>设备信息与本地历史存取"]
    Host -->|创建与释放| Scheduler["公共工具 · Utils/Scheduling/<br/>计时、延迟投递与取消"]
    Max["AppLovin MAX Unity SDK"]
    Engine["Unity 引擎与设备存储"]
    Game --> Host --> Flow
    Port -.->|环境接口的运行时实现| Env
    Port -.->|广告接口的运行时实现| AdAdapter
    AdAdapter --> Max
    Env --> Engine
    classDef outer fill:#eaf2fa,stroke:#6987a1,color:#183349
    classDef inner fill:#f2fbf8,stroke:#50867a,color:#163c35
    classDef bridge fill:#fff4e6,stroke:#af8040,color:#48341a
    class Game,Host,Engine,Max outer
    class Flow,Route,Stock,Data,Port inner
    class AdAdapter,Env,Scheduler bridge
    style Core fill:#f8fbfa,stroke:#74a298
```

**编译边界在 `Core/Contracts/`。** 接口由核心定义，`Host/` 在启动时将广告平台适配器和环境适配器注入核心。图下方的虚线表示运行时选用的实现。`Core/` 可以单独编译，`MonoBehaviour`、协程和 `MaxSdkBase.AdInfo` 等类型只出现在外层。

### 模块与职责

下表描述设计分工。当前新版全屏入口仅接入插屏和激励。库存管理的后续计划见文末。

| 建议目录 | 职责与迁移方式 |
| --- | --- |
| `Core/Flow/` | 根目录保留 `AdFlow` 入口及配置。`Show/` 管理全屏互斥、展示会话、奖励和关闭。 |
| `Core/Routing/` | `AdUnitRoute` 提供档位映射。`AdPreloadRouter` 选择基准和目标，提交加载计划，复核延迟请求是否仍有需求，转交实际结果。 |
| `Core/Inventory/` | `AdInventory` 按格式和单元查找库存，`AdUnitInventory` 维护状态和来源。 |
| `Core/Inventory/Loading/` | `AdPreloader` 合并在途请求、调用平台、校验回调并统一结算成功、失败和异常。 |
| `Core/Inventory/Maintenance/` | `AdInventoryMaintenance` 协调复核和异步补货，`AdLoadRetry` 维护单元退避，`AdExpiration` 检查有效性。通过 `IAdInventoryPolicy` 向路由复核需求。 |
| `Core/Inventory/Reservation/` | `AdShowReservation` 先尝试目标，再尝试基准。仅占用平台确认可用的库存。 |
| `Core/Decision/` | 根目录按设备与同格式历史输出档位 ID，预推目标加载成功和失败后的下一档。`Data/` 定义档位枚举和历史快照。`Revenue/` 记录加载、展示与收益，计算 eCPM，并通过运行环境读写历史。`Configuration/` 预留给远程配置。 |
| `Core/Contracts/` | 根目录保留通用格式和平台、运行环境、事件输出接口。`Loading/` 放加载计划、来源、结果及支持请求 ID 的扩展接口。 |
| `Core/Tracking/` | `AdLifecycleEvents` 将业务结果转换成事件，`AdTracker` 排序与分发。`Events/` 定义事件快照、类型和原因枚举。 |
| `Utils/Scheduling/` | `IScheduler.Elapsed` 提供本次运行内的单调时间。`Schedule` 返回单项取消句柄，零延迟也经宿主队列执行。Unity 宿主创建并释放 `Scheduler`，业务模块后续按需接入。 |
| `Host/` | 宿主接入层。组装核心及其依赖，转交业务请求、应用生命周期事件和业务回调。当前 Unity 游戏可沿用静态 `AdsManager` 入口。 |
| `Adapters/Ads/` | 广告平台适配层。实现加载、就绪查询、展示与事件转换。当前实现调用 MAX、订阅与解绑 `MaxSdkCallbacks`、转换 `MaxSdkBase.AdInfo`，并处理横幅创建和销毁。 |
| `Adapters/Runtime/` | 环境适配层。提供设备信息和各格式决策历史的本地读写。 |

**接入迁移**。项目内引用已同步调整。外部项目直接使用下列公开类型时，需要更新 `using` 并重新编译。只调用 `AdFlow` 的代码可以继续使用 `LSFramework.Ads.Flow`。

| 公开类型 | 新命名空间 |
| --- | --- |
| `AdShowFlow`、`AdShowSession` | `LSFramework.Ads.Flow.Show` |
| `AdPreloader` | `LSFramework.Ads.Inventory.Loading` |
| `AdShowReservation` | `LSFramework.Ads.Inventory.Reservation` |
| `AdEvent`、`AdEventData`、`AdEventType`、`AdLoadReason`、`AdRejectReason` | `LSFramework.Ads.Tracking.Events` |

### 更换宿主时如何复用核心

以同一款 Android 游戏从 Unity 迁到其他宿主、继续使用 AppLovin MAX 为例。新版设计将选档、兜底、库存、冷却和展示会话都放在 `Core/`。核心只接收业务请求和普通 C# 事件，例如“激励单元加载成功”。谁把这条事件交给核心，由启动时注入的实现决定。

| 模块 | 迁移到新宿主时的处理 |
| --- | --- |
| `Core/` | 新宿主支持核心所需的 .NET 目标框架时，可以复用同一套 C# 源码。核心能否复用同一个已编译程序集，取决于新宿主的运行时和打包方式。 |
| `Host/` | 将新宿主的启动、前后台和业务入口接到核心，把奖励和关闭结果送回对应调用方。原 Unity 场景组件由新宿主的生命周期入口接替。 |
| `Utils/Scheduling/` | 新宿主传入能将 `Post` 排队到主线程的 `SynchronizationContext`。其他线程模型可自行实现 `IScheduler`。 |
| `Adapters/Runtime/` | 用新宿主的设备信息和本地存储实现相同的接口。若需保留用户的历史 eCPM，还要能读到原存储或迁移对应数据。 |
| `Adapters/Ads/` | 当前设计通过 MAX Unity 插件调用广告。离开 Unity 后，即使仍用 MAX，也要对接目标宿主可用的 SDK 或绑定。例如对接 MAX Android SDK，再将加载、奖励、收益和关闭回调转换为同一组核心事件。 |

**新宿主的运行时决定复用方式。** 支持兼容 .NET 的宿主可以直接接入 `Ads.Core`。若改为纯 Kotlin 的 Android 应用，直接使用这套 C# 实现需要随应用集成兼容的 .NET 运行时，并提供 Kotlin 与 C# 的互调入口；若应用要求完全原生，则需用 Kotlin 实现核心规则，可沿用相同的状态定义和测试场景验证行为。

### 流程层、策略层与库存层如何分工

| 层 | 接收什么 | 自己管理什么 | 交给下一层或游戏什么 |
| --- | --- | --- | --- |
| **流程层** | 预加载时机、展示请求、业务版位，以及展示、奖励、关闭事件 | 一次业务机会与当前全屏展示会话。展示前检查去广告规则、冷却和占用；发起展示前绑定版位、实际单元和回调 | 预加载时向策略层请求计划；展示时向库存层申请占用。向游戏分别交付未就绪、奖励或关闭结果 |
| **决策与收益模块** | 设备、同格式上次目标和加载结果、最近一次有效展示 eCPM | 首轮推理、成败分支预推及真实结果反馈 | 本轮目标档位枚举 |
| **策略层** | 本轮目标档位、该格式按档排列的单元 ID、库存状态 | 分别检查目标与基准，目标等于基准时合并请求 | 需要补货的具体单元 |
| **库存层** | 加载计划、展示占用请求，以及按格式和 `adUnitId` 分发的加载结果 | 每个单元各自的空闲、加载中、就绪、已占用状态。合并重复请求，占用时复核就绪，防止连续点击取走同一条广告 | 向适配器发出具体单元的加载或展示指令；向流程层返回实际占用的单元，或本次无可用库存 |

目标档返回 No Fill 时，库存层释放该单元，决策层确认失败分支。玩家点击时，已就绪的基准可以立即展示。目标和基准都不可用时，本次展示立即返回 `false`。

**SDK 回调按状态归属分发。** `OnAdLoadedEvent` 更新对应单元的库存；`OnAdDisplayedEvent`、`OnAdReceivedRewardEvent` 和 `OnAdHiddenEvent` 推进对应展示会话；`OnAdRevenuePaidEvent` 由收益模块关联到实际展示的单元和业务版位。收益和关闭独立处理。横幅由适配器执行创建、显示和销毁，沿用其视图生命周期；图中的库存占用流程适用于全屏广告。

### 新版代码命名

以 `Core/Inventory/` 中表示单个广告单元库存的类为例，建议按以下方式命名。[项目命名规范](../../AGENTS.md#命名规范)

| 对象 | 命名方式 | 示例 |
| --- | --- | --- |
| 类 | 大驼峰 | `AdUnitInventory` |
| 方法（含私有方法） | 大驼峰 | `LoadAd()`、`RetryLoad()` |
| 属性 | 大驼峰 | `IsReady` |
| 私有字段 | 下划线加小驼峰 | `_retryCount` |
| 局部变量与参数 | 小驼峰 | `retryCount`、`adUnitId` |
| 新版源码模块目录 | 大驼峰 | `Core/Inventory/` |

Unity 生命周期方法沿用引擎规定的名称，例如 `Awake()`。实现接口成员或重写基类成员时沿用原声明的名称。旧版结构图和 MAX 回调使用源码中的实际标识符，便于检索。

### 用一次复活检验分层

本例中 SDK 同时准备本轮目标和基准。玩家点击时，目标档仍在加载，无底价单元已经就绪。广告平台适配层将 MAX 回调转换为核心事件，游戏通过宿主接入层的 `AdsManager` 收到业务结果。

```mermaid
sequenceDiagram
    participant G as 游戏 / AdsManager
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

1. **初始化**时，`AdsConfig` 传入各格式按档排列的 ID。Unity 环境适配器从 `Application.persistentDataPath/AdsDecision/<格式>.json` 读取最近一次真实反馈。首版本地规则在无历史时选择中档（单档时选择基准），成功沿用该档，失败降低一档。SDK 就绪即可备基准，推理完成后补齐目标。进入关卡时重复预加载会复用库存。
2. **点击 `Revive`** 时，流程层取得全屏展示权，库存层复核目标，其次复核基准。两者都不可用时立即结束请求。玩家用掉中档且基准仍在时，只需按下一轮决策检查目标库存。
3. **兜底已被选中后，高档加载成功**，记录高档就绪，并为命中的成功分支继续预推。展示会话仍绑定兜底单元，收益和奖励都关联原来的 `Revive`。同一单元的旧加载仍在途时，库存层需等它结束再重发，避免仅凭相同的 `adUnitId` 错认请求。
4. **奖励、收益和关闭各自处理**。奖励事件触发一次业务奖励；收益事件将本次美元收入乘以 1000，更新激励格式的 eCPM；关闭事件释放全屏占用并安排补货。迟到的收益仍需按原展示归属，不能读取下一次展示的版位。

旧版在每个格式组件里保存一份 `_placement`，同格式多个单元又共享 MAX 的静态事件。引入多档时，首先要把**按单元维护的库存**与**按一次展示保存的业务上下文**拆开。底价、倍率和等待时长均作为配置项，具体取值由项目数据与实验决定。

在普通 .NET 测试中，可以用模拟广告接口依次交付“兜底就绪、玩家点击、目标档迟到成功”。预期只对兜底单元发出一次展示指令，目标档随后进入就绪状态。调度测试通过 `ManualScheduler.AdvanceBy` 推进模拟时间。Unity 主线程和真实 MAX 回调另在 Unity 环境验证。

## 广告库存生命周期（目标流程）

每个广告单元独立维护库存。已有请求和已占用的库存都要等原操作结束。退避到期或库存释放后，由策略层重新检查当前需求，避免给已换掉的目标档继续发单。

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

### 第二步 · 广告加载失败自动重试

Unity 宿主将 `IScheduler` 注入 `AdFlow`。单元的 `AdLoadRetry` 管理退避，`AdPreloadRouter` 在到期后复核需求。直接创建 `AdFlow` 时若省略调度器，仍由调用方手动预加载。业务等待超时后，仍在途的请求保持 `Loading`，只有确认加载失败或请求未能发出才进入失败分支。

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

#### 重试策略与指数退避

按 `AdFormat + adUnitId` 分别记录连续失败次数。首次失败记为 `n = 1`，每次失败后从收到失败结果的时刻开始计时。等待时间为 `min(2^n, 64)` 秒，计算时先把指数限制在 6 以内，避免长期失败导致溢出。路由先登记退避再反馈决策层，防止同步切换档位时重复请求。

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

### 过期检测与主动补货

每个广告单元通过 `AdUnitInventory.LoadContext` 保留库存来源和加载成功时间 `LoadedAt`。`AdExpiration` **每 1 分钟（60 秒）复核一次**，缓存能否继续使用由平台的 `IsReady` 决定。即使缓存超过 30 分钟，只要平台仍确认可用就继续保留。

- **定时复核**从加载成功开始，每隔 1 分钟查询一次。恢复前台时额外复核，保留原定时任务。全屏展示期间忽略焦点恢复通知。
- **展示前复核**先查目标，再查基准。平台查询异常时保留库存，本次跳过该单元。明确失效时将 `Ready` 退回 `Idle`，排队补货，当前展示不等加载结果。
- **补货**由 `AdPreloadRouter` 再次确认单元仍是基准或当前目标，并且仍为空闲。过期不计加载失败。补货失败才进入指数退避，成功后重新计时。
- **取消任务**发生在占用、换出目标或退出时。重新启用旧目标时先复核缓存。查询期间若库存已替换，丢弃旧查询结果。

### 第四步 · 展示失败恢复

展示失败后结束本次请求，不在同一次点击中再次展示。补货由调度器异步执行，游戏无需等待补货结果。

- **会话结束**由 `AdShowSession` 处理。正常关闭推进下一轮决策。平台报告展示失败或 `Show` 抛出异常时，释放实际占用的库存和全屏展示权，保留其他就绪库存。每个会话只处理首次结束事件，已发奖励保留，结束后不再发奖。
- **恢复库存**与过期检测共用 `AdInventoryMaintenance.ScheduleRefill`。仅当失败单元是当前目标时清除其旧可用结果，不直接降档。零延迟任务执行前重新检查需求和库存，补货加载失败才进入指数退避。未注入调度器时仍由调用方手动预加载。
- **回调归属**由 MAX 适配器按格式、单元 ID 和平台提供的版位匹配。连续两次展示的标识完全相同时，仅凭这些字段无法区分跨会话的迟到回调。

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

### 分步完善清单

以下四步已通过 .NET 测试，Unity 与 MAX 的实际回调顺序仍需真机验证。

- [x] **第一步 · 计时与调度**。`Utils/Scheduling` 提供接口及实现，宿主统一管理生命周期。.NET 测试已验证到期只执行一次，取消或释放后未开始的任务不再执行。
- [x] **第二步 · 加载失败重试**。`Inventory` 在平台确认加载失败后安排退避，`Routing` 到期复核需求。模拟时钟测试覆盖独立退避、次数上限、换档取消和在途请求保护。
- [x] **第三步 · 过期检测与主动补货**。模拟时钟测试覆盖 1 分钟边界、前台复核、展示兜底、补货退避、库存替换和退出取消。
- [x] **第四步 · 展示失败恢复**。模拟测试覆盖目标与基准展示失败、调用异常、重复回调、手动补货去重、退避与退出取消。

## 广告请求关联与事件采集（设计方案）

**模型先验证 V1，原始数据从 V1 起覆盖三个阶段。** SDK 已关联决策、加载、库存、展示和收益，支持本地 JSONL 与 Firebase 事件映射。正式游戏还需提供真实配置、接通 Analytics 并验证 BigQuery 导出。未启用输出时不会积累训练历史。

### 当前推荐版本 · 从决策到展示收益

推荐由宿主每次运行创建一个 `AdTracker`，通过 `AdFlow` 的可选 `tracker` 参数注入，激励和插屏共享事件序号，各自独立选档。**业务层决定发生了什么，`AdLifecycleEvents` 统一填写事件字段，`AdTracker` 负责编号和分发。** 关闭采集时不产生分析事件。支持回传 ID 的平台仍会得到独立的请求标识，用于隔离迟到回调。

```mermaid
flowchart TD
    Host["宿主接入层 Host<br/>创建共享 AdTracker"]
    subgraph Core["纯 C# 核心 Ads.Core"]
        Flow["流程层 Flow<br/>初始化、预加载、展示入口"]
        Decision["决策层 Decision<br/>选择目标档位、确认决策结果"]
        History["AdRevenueHistory<br/>维护决策历史快照"]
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
        Decision --> History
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
    class Context,History,Host context
    class Events,Show,Tracker tracking
    class MAX,Local,Firebase external
```

实线表示业务调用与数据传递，虚线表示采集来源。Unity 宿主装配共享采集器，文件和远程输出可独立启用。Firebase 分支需要游戏提供转发方法。

1. **发单前**，路由给出 `AdLoadPlan`。库存取得加载权后，才创建 [AdLoadContext](../../Core/Contracts/Loading/AdLoadContext.cs)，固定目标档、实际档、加载原因及重试来源。
2. **收到结果**，加载器统一生成 [AdLoadResult](../../Core/Contracts/Loading/AdLoadResult.cs)，保存来源、耗时、是否成功、失败详情、错误码、能否重试和调用异常标志。库存先结算并发送终态事件，再登记维护任务，最后由路由将结果转交决策层。这样即使决策同步换档，也能取消刚登记的旧任务。
3. **任务到期**，库存通过 [IAdInventoryPolicy](../../Core/Inventory/Maintenance/IAdInventoryPolicy.cs) 重新申请加载。路由复核当前目标，库存再次检查空闲状态和退避限制。复用缓存只反馈可用性，不增加加载次数。

| 业务触发点 | 这一步已接入的事件 | 关联与去重规则 |
| --- | --- | --- |
| `AdDecision` 采用目标、确认结果 | `DecisionSelected`、`DecisionResolved` | 候选预推不编号。实际采用才创建 `DecisionId`，同轮失败后重试成功可再次确认结果，分别关联实际 `LoadId` |
| `AdPreloader` 取得加载权、收到结果 | `LoadRequested`、`LoadSucceeded`、`LoadFailed` | 计划被库存或退避拦截时不编号。先绑定 `LoadId` 再调用平台。首次有效回调结束请求，同步回调后抛错不重复结算 |
| `AdLoadRetry` 登记或撤销等待 | `LoadRetryScheduled`、`LoadRetryCancelled` | 等待事件引用失败的 `LoadId`，自然到期不算取消。真正重试时创建新 ID，`ParentLoadId` 指向上次失败。等待上限为 64 秒，`RetryCount` 继续递增 |
| `AdExpiration` 确认原库存失效 | `InventoryExpired` | 使用原库存的 `LoadId` 和 `LoadDecisionId`，同时记录失效时的 `DecisionId`。从加载成功起计算缓存时长，每分钟正常复核不产生事件 |

例如 `D001` 同时发出基准 `L001` 和目标 `L002`。目标失败后，重试 `L003` 指向 `L002`，成功仍归 `D001`。换到 `D002` 后，若原基准过期，事件保留 `LoadDecisionId=D001`、`LoadId=L001` 和 `DecisionId=D002`。过期补货开启新加载链，重试次数从 0 开始。首轮预测期间先发出的基准请求允许没有决策 ID，后续不回填。

**回调匹配**。能原样传回请求 ID 的适配器实现 [IAdRequestLoader](../../Core/Contracts/Loading/IAdRequestLoader.cs)。成功和失败均须回传本次 `loadId`，缺失或不一致的结果直接忽略。现有 MAX 适配器继续使用 `IAdLoader`，按格式、单元和 `Loading` 状态核对。MAX 当前回调没有提供原请求 ID，同单元重试开始后无法可靠区分上一请求的迟到结果。不能用最近一次发单的 ID 给旧回调补标。

**两类历史**。同一次失败分别产生以下两种数据，任一输出异常都不应阻断另一条路径。

| 数据 | 写入路径 | 保存内容与用途 |
| --- | --- | --- |
| 决策快照 | `AdDecision → AdRevenueHistory → IAdDecisionRuntime` | 按格式保存选档所需的最近结果及业务失败说明。读取、推理、保存均使用副本，关闭采集仍更新。 |
| 事件明细 | `AdLifecycleEvents` 和 `AdShowOpportunity` → `AdTracker` → `IAdEventSink` | 按次记录关联 ID、耗时、数值错误码和固定分类，不发送原始失败文本。长期存储由接收器负责。 |

[AdShowOpportunity](../../Core/Tracking/AdShowOpportunity.cs) 在业务请求进入时分配 `ShowId`。拿到库存后，`InventoryReserved` 将它与实际 `LoadId` 绑定。被拦截的机会仍计入请求分母。

### 事件输出与平台适配

```mermaid
flowchart TD
    Tracker[AdTracker] --> Sink[IAdEventSink]
    Sink --> Logs["AdJsonLinesSink<br/>本地事件明细"]
    Sink --> Firebase["FirebaseEventSink<br/>Firebase 埋点"]
    Sink --> Game["GameEventSink<br/>游戏已有埋点系统"]
    Sink --> Server["ServerEventSink<br/>自研服务端"]
    Firebase --> BQ[BigQuery]
    BQ --> Analysis[广告效果分析]
    BQ --> Training[机器学习训练]

    classDef core fill:#e8f5e9,stroke:#43a047,color:#17324d
    classDef external fill:#f3e5f5,stroke:#9575cd,color:#493669,stroke-dasharray:5 5
    class Tracker,Sink,Logs core
    class Firebase,Game,Server,BQ,Analysis,Training external
```

紫色虚线表示依赖外部接入。长期分析走 Firebase 和 BigQuery，游戏自有埋点和自研服务端为可选扩展。

| 模块 | 输入 | 职责与输出 |
| --- | --- | --- |
| `Core/Decision` | 正式采用的目标、可用结果 | 记录决策轮次。预计算但未采用的成败分支不计入正式决策 |
| `Core/Routing`、`Core/Inventory` | 加载原因、平台回调、库存状态变化 | 记录真实请求、重试关系、加载耗时、库存占用和过期 |
| `Core/Flow` | 业务请求、选中的库存、展示会话回调 | 记录拦截原因、实际展示、奖励、关闭及原会话收益 |
| `Core/Tracking` | 上述状态变化 | `AdTracker` 生成关联 ID、时间和序号，构建不可变的 `AdEvent`，由 `AdEventType` 标明类型 |
| `Core/Contracts` | `AdEvent` | 定义 `IAdEventSink.Track(AdEvent)`，核心不引用 Unity、Firebase 或文件系统 |
| `Adapters/Runtime/Tracking`、`Host/Unity` | 接收器配置、用户同意状态、宿主生命周期 | 宿主按需注入文件和外部接收器。单个接收器异常时记录警告并继续分发 |

#### 采集框架调用约定

- 每个管理器运行周期共用一个 [AdTracker](../../Core/Tracking/AdTracker.cs)。没有接收器时 `Enabled` 为 `false`，`Track` 直接返回。调用方可在分配关联 ID 和构造业务字段前检查此开关。
- `NewDecisionId()`、`NewLoadId()`、`NewShowId()`、`NewRevenueId()` 生成关联标识，已有收益 ID 时沿用原值。分配这些标识不消耗事件序号。
- `Track(eventType, format, data)` 按值复制 `AdEventData`。接收器通过 `AdEvent.Data` 读取业务字段，各接收器共享同一份只读事件。事件按入队顺序从 1 编号，重入事件等当前事件投递完毕后再分发。
- 接收器在当前分发线程上执行，耗时操作由接收器自行排队。文件接收器在后台写入，远程接收器由宿主提供。

### 数据保存位置与用途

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

图中展示数据用途。`AdsDecision` 仍由现有决策模块写入，`AdTracker` 不重复写快照。Unity 下各目录均相对于 `Application.persistentDataPath`。

| 位置 | 内容与读取方式 | 进度 |
| --- | --- | --- |
| 运行内存 | 保存当前请求、库存与会话的关联 | 已接入 |
| `AdsDecision/{格式}.json` | 激励与插屏分别保存最近决策、加载、展示和收益快照，启动时恢复 | 已有 |
| `Application.persistentDataPath/AdsTracking/ads-yyyy-MM-dd-<ticks>.jsonl` | 每行一条完整事件，按 UTC 日期分卷，支持离线还原请求过程 | 已接入，正式包默认关闭 |
| `AdsStatistics/{格式}.json` | 按档位和统计窗口保存样本量、成功次数、耗时总和和收益总和，供决策直接读取 | 后续动态升降档阶段 |
| Firebase Analytics → BigQuery | 跨运行周期分析各版本、广告格式、版位和档位表现，生成模型训练样本 | 已有事件映射与检查查询，待游戏接入和实测 |

#### 本地持久化规则

- 开发环境默认开启详细文件记录。正式环境提供独立开关，默认关闭详细文件，可按需开启。控制台打印、文件记录和远程上报分别配置，关闭其中一个不影响其他输出。
- [AdJsonLinesSink](../../Adapters/Runtime/Tracking/Local/AdJsonLinesSink.cs) 使用 512 条队列，单个后台线程按序追加 UTF-8 JSONL。每 **20 条或 10 秒**刷新，失焦或正常退出时尝试刷新，强制结束进程可能丢失尚未落盘的记录。
- 保留最近 **3 个 UTC 日**，总量上限 **5 MB**，每卷约 1 MB。按时间从旧到新清理自有分卷。离线读取时应检查末行是否完整。`SchemaVersion=1` 的顶层 `EventType` 和 `Format` 为名称，`Data` 内枚举按数值解读。
- 队列满、磁盘不足或写入失败时记录丢弃数量和限频告警，不能阻塞展示或奖励回调。文件只用于诊断和分析，不自动回放到 Firebase，避免重复上报。禁止记录玩家身份、广告标识符和未脱敏的错误原文。

### 请求关联与事件字段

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

### 采集时机与去重

| 阶段 | 内部事件 | 触发条件 |
| --- | --- | --- |
| 决策 | `DecisionSelected`、`DecisionResolved` | 目标正式生效、目标可用结果确定。重试后重新确定结果时保留对应加载 ID |
| 加载 | `LoadRequested`、`LoadSucceeded`、`LoadFailed` | 调用平台前记录请求，每次加载仅接受一次有效结果，调用异常计入失败 |
| 重试 | `LoadRetryScheduled`、`LoadRetryCancelled` | 成功安排退避或实际取消待执行任务时记录，关联原失败请求 |
| 库存 | `InventoryReserved`、`InventoryExpired` | 占用成功或平台确认失效。正常的一分钟复核和查询异常都不计过期 |
| 展示入口 | `ShowRequested`、`ShowRejected`、`ShowSubmitted` | 业务发起、被拦截、提交平台前。未提交的请求保留拒绝原因 |
| 展示结果 | `ShowSucceeded`、`ShowFailed`、`ShowClosed` | 平台确认展示、报告失败或调用异常、正常关闭。`Show` 正常返回不代表展示成功，重复终态只处理首次 |
| 奖励与收益 | `RewardReceived`、`RevenuePaid`、`RevenueUnmatched` | 首次有效奖励、已归属收益、归属不明的收益。收益允许早于展示确认或晚于关闭到达，无法唯一匹配时单列诊断 |

### Firebase Analytics 与 BigQuery 适配

1. **宿主控制上报**。Firebase 初始化完成且用户同意状态允许后才启用 `FirebaseEventSink`。测试默认使用内存接收器，不发真实广告请求或分析事件。内部 ID 只用于关联，不能消除 MAX 同一单元、同一版位连续展示时的回调歧义。
2. **统一事件映射**。[FirebaseEventSink](../../Adapters/Runtime/Tracking/Firebase/FirebaseEventSink.cs) 用 `ls_ad_event` 记录 `event_type`、`occurred_at_ms` 和各阶段关联键与结果。`ls_ad_sample`、`ls_ad_environment`、`ls_ad_candidate` 分别记录输入、环境和每档候选。每条都有独立 `event_id` 和公共的 `schema_version`、`tracking_session_id`、`event_seq`、`ad_format`。用 `source_event_id` 回连主事件，再按 `sample_kind` 区分 `prediction` 与 `current`。每条最多 25 个参数，布尔用 0/1，金额用双精度，超过 100 字符的字符串会告警并省略。
3. **保留既有口径**。游戏原有 `ls_ad_show` 和 `ls_ad_impression` 保持原样，适配器不重复上报这两个事件。`RevenuePaid` 的 `revenue_id` 由 SDK 单独生成，尚未与游戏原埋点共享。训练时只取一套收益明细，不能把两套金额相加或按时间猜测关联。
4. **导出与关联**。通过 Firebase 项目关联 BigQuery，客户端仅写 Analytics。按应用、数据流、版本和日期读取 `events_YYYYMMDD`，从 `event_params` 按类型提取参数。用 `(stream_id, event_id)` 去重明细，按运行 ID 加 `LoadId` 或 `ShowId` 分别聚合，再关联按 `(stream_id, revenue_id)` 去重的收益。先聚合再连接，避免一条收益被多个事件重复累加。跨日回调按请求归属日回填，日内表仅用于预览。
5. **适配现有训练数据**。[现有样本 SQL](../../Core/Decision/Model/Training/ExtractSamples.sql) 使用特定应用、数据集和广告单元，读取 `interstitial`、`rewarded`。接入新游戏时单独配置项目、应用、格式映射和单元范围，保留旧训练口径。缺少关联 ID 的历史数据单列，不按时间就近匹配。

参考 [Firebase Unity 事件记录](https://firebase.google.com/docs/analytics/unity/events)、[GA4 采集限制](https://support.google.com/analytics/answer/9267744)、[Firebase 关联 BigQuery](https://firebase.google.com/docs/projects/bigquery-export) 和 [BigQuery 导出字段](https://support.google.com/analytics/answer/7029846)。

#### V1 发布前的接入与验收

在 `Init` 前配置 [AdsConfig.Tracking](../../Host/Unity/Tracking/AdTrackingOptions.cs)。下面的变量与回调由游戏提供。`ForwardIfAllowed` 每次检查用户同意状态和 Firebase 初始化结果，将字典中的字符串、长整数和双精度值转为对应的 Firebase 参数，再调用 `FirebaseAnalytics.LogEvent`。

```csharp
config.Tracking.LocalFiles = enableLocalDiagnostics;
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

正式包默认关闭本地文件。没有接收器时初始化会告警，无权上报或转发方法跳过时也不会产生云端样本。发布前检查已关联 BigQuery 的数据流。使用[样本检查查询](../../Core/Decision/Model/Training/AuditAdSamples.sql)替换数据集、传入 `@app_id` 和属性时区的 `@start_suffix`、`@end_suffix`（`YYYYMMDD`）。分版本、格式和数据流核查原始量、去重量和断链数，仅把明确标记的 `production` 用于正式分析。测试、未知、缺键和缺少安装标识的样本需单查。

重点检查 `bad_candidates`、`missing_floor`、`missing_config`、`bad_show_chain` 与 `revenue_coverage`。跨日重查仍缺失时，先排查配置、转发和迟到回调。查询仅检查覆盖情况，不生成训练标签。即使完全没有上报，查询也无法从空表识别丢失的请求，需与游戏入口计数对账。

### 可计算指标与动态升降档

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

分析时按应用版本、广告格式、业务版位和策略版本分组，记录原始样本量、排除测试设备和调试流量后的样本量及各指标分母。单列未完成加载、尚未结束的库存、迟到或未匹配收益。观察窗口未结束或本地文件已轮转丢失前序事件时，标记样本不完整。升降档阈值通过足量样本和对照实验确定，不直接使用示例数值。

### 分步实施与验收

- [x] **第一步 · 采集框架**。已实现 `AdTracker`、`AdEvent`、`AdEventType`、`IAdEventSink`，测试覆盖跨运行周期 ID 唯一性、事件快照、并发及重入顺序、接收器异常隔离和关闭采集。
- [x] **第二步 · 决策与库存关联**。已接入 8 类事件，模拟测试覆盖双档并行、异步选档、真实重试序号、换档取消、重复回调、跨轮库存过期、补货来源和接收器异常隔离。
- [x] **第三步 · 展示与收益关联**。已接入拦截、兜底、展示、奖励和迟到收益。模拟会话通过，MAX 真机连续展示归属仍需核验。
- [x] **第四步 · 本地持久化**。已实现后台 JSONL 分卷，测试覆盖反读、旧文件清理和不可写路径。真机跨日、强杀与磁盘压力仍需实测。
- [ ] **第五步 · Firebase 与 BigQuery**。已完成字段映射、模拟接收和检查查询。待游戏转发、真实导出、旧埋点兼容验证及十项指标对账。

## 机器学习选档与收益预测（规划）

**目标是在保障展示请求满足率和等待体验的前提下，提高每次业务展示机会的平均收益。** 上一节的十项指标用于评估策略，其中六项重点指标的历史值也可以作为候选输入。训练时要区分三个时间点。

| 时间 | 数据用途 | 示例 |
| --- | --- | --- |
| 选档前 | 输入特征，固定为当时可见的快照 | 历史 eCPM、各档加载样本量、基准库存、候选底价 |
| 选档后 | 预测目标的真实结果，用于训练和验证 | 本次是否填充、加载耗时、实际展示档位、最终收益 |
| 观察窗口结束后 | 评估策略，比较同条件下的不同版本 | 每次机会平均收益、展示请求满足率、各档过期率 |

### 当前实现与接入位置

- [AdTierModelInput](../../Core/Decision/Data/AdTierModelInput.cs) 已定义 `Format`、`TierCount`、`Device`、`PreviousTarget`、`TargetAvailable`、`LastEcpm`。[默认选档规则](../../Core/Decision/AdTierModel.cs) 使用档位总数、上次目标和可用结果，冷启动优先中档，目标不可用时降一档，最终限制在已配置范围内。
- [现有训练脚本](../../Core/Decision/Model/Training/TrainModel.py) 使用同一安装、同一广告格式、对应基准单元的历史收益回调，提取 `last_ecpm`、`mean_last_3_ecpm`、`prior_count`、`seconds_since_last`，结合广告格式及 `platform`、`os_major`、`brand`、`model` 编码，预测基准广告下一次有收益回调的展示 eCPM。当前默认 C# 选档流程尚未接入 ONNX 推理。
- 规划由 `Core/Decision` 中的 `FeatureBuilder` 构造特征，宿主通过接口提供可用环境与行为信息。模型输出预测值，`Decision` 结合库存与配置选档，`Routing` 执行加载。`Tracking` 记录决策及后续结果，不改变选档。模型缺失、版本不兼容或推理异常时沿用现有规则。

### 机器学习整体流程图

```mermaid
flowchart TD
    A[设备与环境特征] --> G
    B[玩家行为特征] --> G
    C[广告历史收益特征] --> G
    D[各档位历史表现] --> G
    E[当前广告库存] --> G
    F[当前广告配置] --> G

    G["特征构建模块<br/>FeatureBuilder<br/>缺失处理、统计窗口、特征编码"]
    G --> H["机器学习预测<br/>ONNX Model"]
    H --> I[预测广告 eCPM]
    H --> J[预测各档位加载成功概率]
    H --> K[预测加载耗时]
    H --> L[预测实际展示概率]

    I --> M
    J --> M
    K --> M
    L --> M
    M["决策层 Decision<br/>计算各档位的预期收益"]
    M --> N{目标档位}
    N --> O[基准档]
    N --> P[中档]
    N --> Q[高档]
    O --> R[策略层 Routing]
    P --> R
    Q --> R

    R --> S[加载、库存、展示]
    S --> T[真实结果与收益反馈]
    T --> U[Tracking 事件采集]
    U --> V[Firebase 与 BigQuery]
    V --> W[离线模型训练]
    W -.模型更新.-> H

    classDef feature fill:#e3f2fd,stroke:#4285f4,color:#17324d
    classDef model fill:#f3e5f5,stroke:#9575cd,color:#493669
    classDef decision fill:#e8f5e9,stroke:#43a047,color:#17324d
    classDef tracking fill:#fff3e0,stroke:#fb8c00,color:#604020
    class A,B,C,D,E,F,G feature
    class H,I,J,K,L,W model
    class M,N,O,P,Q,R,S decision
    class T,U,V tracking
```

图中三档仅作示例，实际候选由当前广告格式的配置决定。四种预测可分阶段由独立模型提供。离线训练完成后，模型需通过验证和版本检查才能供客户端使用。

### 六类候选输入参数

优先级表示建议的实验顺序，尚未通过训练验证。表中列出的是候选字段，最终输入列、顺序和编码随模型版本固定。各统计窗口只使用本轮决策前已经收到的数据。

#### 1. 设备与环境

| 参数 | 含义 | 优先级 |
| --- | --- | --- |
| `Country`、`Platform` | 决策时可获得的国家或地区、Android 或 iOS | 高 |
| `DeviceBrand`、`DeviceModel`、`OSVersion` | 设备品牌、型号、操作系统版本，现有训练脚本使用系统主版本 | 中 |
| `DevicePerformance`、`NetworkType` | 设备性能等级和当前网络类型 | 中 |
| `LocalHour`、`DayOfWeek` | 当地小时、星期几 | 中、低 |

仅使用宿主有权提供且推理时可取得的字段。仅在 BigQuery 导出后才可见的地区等信息先用于分组评估，不能直接作为端侧必填输入。

#### 2. 玩家行为

| 参数 | 含义 | 优先级 |
| --- | --- | --- |
| `InstallDays` | 自安装起经过的天数 | 高 |
| `TodayShowCount`、`SessionShowCount` | 当日及本次运行内实际展示成功次数 | 高 |
| `SecondsSinceLastShow` | 距上次确认展示的秒数 | 高 |
| `SessionDuration`、`HistoricalShowCount` | 本次已运行时长、历史累计展示次数 | 中 |
| `RewardCompletionRate`、`PlayerSegment` | 激励广告历史奖励达成率、当时已确定的玩家分层 | 中 |

#### 3. 历史广告收益

| 参数 | 含义 | 优先级 |
| --- | --- | --- |
| `LastEcpm` | 最近一次有效收益对应的 eCPM | 高 |
| `MeanLast3Ecpm`、`MeanLast5Ecpm`、`MeanLast10Ecpm` | 最近 3、5、10 次有效收益对应的平均 eCPM | 高 |
| `PriorCount`、`SecondsSinceLast` | 历史有效收益回调次数、距最近一次有效收益回调的秒数 | 高 |
| `EcpmTrend` | 近期 eCPM 的变化趋势，需固定窗口及计算方法 | 高 |
| `MaxLast10Ecpm`、`MinLast10Ecpm`、`EcpmStdDev` | 最近 10 次最高值、最低值和指定窗口内的波动程度 | 中 |
| `LastNetwork`、`HistoricalRevenue` | 上次实际广告渠道、历史累计美元收益 | 中 |

`SecondsSinceLastShow` 以确认展示为起点，`SecondsSinceLast` 以收到收益为起点。迟到收益只能参与收到之后的决策。真实零收益与没有历史记录分别编码。

#### 4. 各档位历史表现

| 参数 | 含义 | 优先级 |
| --- | --- | --- |
| `LoadSuccessRate`、`DisplaySuccessRate` | 按实际请求或提交档位计算的历史加载成功率和平台展示成功率 | 高 |
| `AverageLoadTime`、`ExpirationRate` | 平均加载耗时和库存过期率 | 高、中 |
| `AverageEcpm`、`RevenuePerOpportunity` | 按实际展示档位统计的 eCPM、按原目标档位统计的每次机会收益，后者包含兜底收益 | 高 |
| `ConsecutiveLoadFailures`、`ConsecutiveDisplayFailures` | 分开统计连续加载失败和连续展示失败次数 | 高 |
| `LoadCount`、`ShowCount` | 已有最终结果的加载次数、实际展示成功次数 | 高 |
| `SecondsSinceTierSuccess` | 距离该档上一次加载成功的秒数 | 中 |

按广告格式、档位和统计窗口保留原始计数。每个比率附带对应分母，例如展示成功率保留提交次数，每次机会收益保留业务请求次数。1 次请求成功 1 次与 100 次成功 95 次的可信度不同。没有样本时标记缺失，不能把未请求的档位记为加载失败。

#### 5. 当前库存

| 参数 | 含义 | 优先级 |
| --- | --- | --- |
| `BaseReady`、`TargetReady` | 决策时基准档、当前目标档是否就绪 | 高 |
| `ReadyUnitCount`、`LoadingUnitCount` | 当前格式的就绪单元数、在途单元数 | 中 |
| `BaseCacheAge`、`IsRetrying` | 基准库存缓存时长、候选单元是否处于退避等待 | 中 |
| `LastLoadError`、`LastDisplayError` | 最近一次加载和展示失败的分类或错误码 | 高 |

#### 6. 广告配置与候选档位

| 参数 | 含义 | 优先级 |
| --- | --- | --- |
| `AdFormat`、`TierCount` | 广告格式、该格式配置的档位总数 | 高 |
| `CandidateTier`、`FloorPrice` | 正在评估的候选档位、当时实际生效的底价及其币种口径 | 高 |
| `PreviousTier`、`PreviousActualTier` | 上次目标档位、上次实际展示档位 | 高 |
| `Placement` | 业务版位，仅在决策时已知的情况下使用 | 中 |
| `StrategyVersion` | 策略版本，优先用于实验分组和追溯 | 中 |

同一档位编号在不同应用、地区或配置版本下可能对应不同底价。保存广告单元与有效底价的映射及配置版本。若 MAX 后台配置尚未同步，底价留空，不根据档位编号推算。

### 如何比较候选档位

只考虑单档且本次机会需要重新加载时，可以先估算 `加载成功概率 × 加载成功后实际展示概率 × 成功展示时的预测 eCPM ÷ 1000`。预加载已就绪时，应按现有库存和剩余等待时间评估可展示性。

目标档与基准档同时准备时，比较同一次业务机会下互斥的最终结果。计算式中的概率已包含库存可用性、选档和平台展示结果，无需再乘一次加载成功率。

```text
每次展示机会预期收益（美元）
  = 目标档实际展示概率 × 目标档成功展示时的平均美元收益
  + 基准档兜底展示概率 × 基准档兜底成功时的平均美元收益
```

没有展示的机会收益为零。目标本身就是基准档时只计算一次。平台收到 `Show` 后发生展示失败，本次机会按既有流程结束，不假设还能再次展示兜底。成功展示但收益回调尚未到达时，保留待结算状态。

### 分阶段验证与采集要求

**当前推荐先验证 V1 基础模型，线上选档继续沿用已有规则。** 先在相同样本及时间切分下逐组验证特征，避免把样本覆盖差异当作模型提升。V2 需要真实的多档尝试，V3 需要包括未展示和兜底在内的全部机会。未尝试档位没有真实结果，记录候选也无法补出这些标签。

| 阶段 | 候选输入 | 预测目标与验证方式 |
| --- | --- | --- |
| V1 基础模型 | `AdFormat`、`Country`、`DeviceBrand`、`DeviceModel`、`OSVersion`、`LastEcpm`、`MeanLast3Ecpm`、`MeanLast5Ecpm`、`MeanLast10Ecpm`、`PriorCount`、`SecondsSinceLast`、`EcpmStdDev` | 预测下一次基准广告 eCPM。保留现有脚本作为对照，在相同样本与时间切分下逐组验证新增特征对平均绝对误差（MAE）的影响 |
| V2 档位模型 | 在 V1 上加入候选底价、档位配置、加载与展示表现、失败次数 | 分别预测各档位填充概率和成功展示时的条件 eCPM，按档位检查概率校准与收益误差 |
| V3 综合决策 | 在 V2 上加入玩家行为、库存状态、时间环境 | 估算含兜底的每次展示机会收益。通过对照实验同时检查实际收益、展示请求满足率与等待耗时 |

#### 从 V1 开始保留的数据

| 来源 | 可用数据与边界 |
| --- | --- |
| SDK 自动记录 | [快照](../../Core/Flow/Sampling/AdSampleCapture.cs)记录本地时间、运行时长、各候选单元、库存状态、重试、缓存年龄和加载来源。决策另记上一目标与实际档、历史 eCPM、预推假设及选档原因。真实事件保留加载、重试、过期、展示等待、拒绝、兜底、奖励与收益。 |
| Unity 默认补充 | 应用版本、平台、系统、设备型号、网络可达类型。默认策略 `rule-v1`，编辑器和开发包标为测试。 |
| 游戏在采集当时提供 | [AdSampleSource](../../Core/Tracking/Samples/AdTrainingSample.cs) 提供当时生效的单元底价（美元每千次，未知留空，零有效）、国家、品牌、性能、安装天数、玩家分层、策略与配置版本、实验组、正式包测试标记。有模型时填模型版本。历史配置变化无法靠当前值回填。 |
| 离线按历史还原 | 经授权且标识稳定时，按应用、流、`user_pseudo_id`、格式和基准单元重建收益窗口、均值、标准差、次数及间隔。按实际档和机会目标分别重建成功率、连续失败、奖励率及机会收益。标识重置、缺少历史或仅有三天本地文件时标记窗口不完整。 |

`DecisionSelected` 同时带预推输入和正式采用快照。`LoadRequested` 在取得加载权后采样，`ShowRequested` 在占用库存前采样。训练预推只取 `prediction`，按 `captured_at_ms` 截止，同一运行内只计 `event_seq <= through_seq` 的既有事件。采用时的 `current` 和后来到达的结果不能倒填到预推输入。

以下是后续模型接入时的验收要求，目前规则没有产生的预测值和特征版本不伪造。

- **决策快照**。按 `DecisionId` 记录决策时刻、可选档位、实际选择、有效底价与配置版本、历史统计及样本量、连续失败次数、库存状态。提前预测时分别记录特征生成时间和决策采用时间，标明预推分支的假设条件。
- **预测记录**。保存特征版本、模型版本、策略版本、预测值和决策原因。规则选档时缺少的预测值留空。若快照超出 Firebase 单事件参数限制，按决策和候选档拆分，使用相同 `DecisionId` 关联并分别生成 `EventId`。
- **真实结果**。用 `LoadId`、`ShowId`、`RevenueId` 关联真实加载、展示和收益。只将决策前可见的数据作为输入，后续结果用于生成训练标签。离线特征和客户端推理共用窗口、单位、缺失编码和列顺序。
- **实验边界**。基准档收益样本只能直接评估基准收益预测。其他档位未请求时没有真实结果，需要通过受控探索和对照实验收集可比样本。上线前核对同一组输入在 Python 与客户端 ONNX 上的预测是否一致。
