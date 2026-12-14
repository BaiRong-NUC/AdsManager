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
| `Core/Flow/` | 从 `AdsManager` 和 `AdBase` 提取请求与展示流程。绑定本次版位和实际展示单元，管理全屏互斥、冷却、奖励与关闭。游戏提供去广告权益和格式规则。 |
| `Core/Routing/` | 按广告格式将决策档位映射为 Ad Unit，独立检查目标与基准的库存，只补缺少的单元。 |
| `Core/Inventory/` | 按单元维护库存，合并重复加载。展示时按目标、基准的顺序复核平台就绪状态并占用。 |
| `Core/Decision/` | 根目录按设备与同格式历史输出档位 ID，预推目标加载成功和失败后的下一档。`Data/` 定义档位枚举和历史快照。`Revenue/` 记录加载、展示与收益，计算 eCPM，并通过运行环境读写历史。`Configuration/` 预留给远程配置。 |
| `Core/Contracts/` | 定义加载、就绪查询、展示及其回调，以及设备信息和状态存取接口。参数使用普通 C# 类型，收益包含单元、金额、币种、渠道和精度。 |
| `Utils/Scheduling/` | `IScheduler.Elapsed` 提供本次运行内的单调时间。`Schedule` 返回单项取消句柄，零延迟也经宿主队列执行。Unity 宿主创建并释放 `Scheduler`，业务模块后续按需接入。 |
| `Host/` | 宿主接入层。组装核心及其依赖，转交业务请求、应用生命周期事件和业务回调。当前 Unity 游戏可沿用静态 `AdsManager` 入口。 |
| `Adapters/Ads/` | 广告平台适配层。实现加载、就绪查询、展示与事件转换。当前实现调用 MAX、订阅与解绑 `MaxSdkCallbacks`、转换 `MaxSdkBase.AdInfo`，并处理横幅创建和销毁。 |
| `Adapters/Runtime/` | 环境适配层。提供设备信息和各格式决策历史的本地读写。 |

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

`AdExpiration` 按广告格式和单元独立记录加载成功时间。**检查间隔为 1 分钟（60 秒）**，缓存能否继续使用由平台的 `IsReady` 决定。即使缓存超过 30 分钟，只要平台仍确认可用就继续保留。

- **定时复核**从加载成功开始，每隔 1 分钟查询一次。恢复前台时额外复核，保留原定时任务。全屏展示期间忽略焦点恢复通知。
- **展示前复核**先查目标，再查基准。平台查询异常时保留库存，本次跳过该单元。明确失效时将 `Ready` 退回 `Idle`，排队补货，当前展示不等加载结果。
- **补货**由 `AdPreloadRouter` 再次确认单元仍是基准或当前目标，并且仍为空闲。过期不计加载失败。补货失败才进入指数退避，成功后重新计时。
- **取消任务**发生在占用、换出目标或退出时。重新启用旧目标时先复核缓存。查询期间若库存已替换，丢弃旧查询结果。

### 第四步 · 展示失败恢复

展示失败后结束本次请求，不在同一次点击中再次展示。补货由调度器异步执行，游戏无需等待补货结果。

- **会话结束**由 `AdShowSession` 处理。正常关闭推进下一轮决策。平台报告展示失败或 `Show` 抛出异常时，释放实际占用的库存和全屏展示权，保留其他就绪库存。每个会话只处理首次结束事件，已发奖励保留，结束后不再发奖。
- **恢复库存**与过期检测共用 `AdPreloadRouter.ScheduleRefill`。仅当失败单元是当前目标时清除其旧可用结果，不直接降档。零延迟任务执行前重新检查需求和库存，补货加载失败才进入指数退避。未注入调度器时仍由调用方手动预加载。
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
