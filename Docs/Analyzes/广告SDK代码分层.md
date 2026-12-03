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

展示请求从游戏业务进入**宿主接入层 → C# 核心 → 广告平台适配层 → 广告 SDK**。环境适配层为核心提供调度、计时和存储。层名与目录按职责命名，当前宿主是 Unity，当前广告平台是 AppLovin MAX。`Ads.Core` 可以在普通 .NET 进程运行，业务版位 `Revive`、`GameWin` 等由游戏提供。[需求背景](AppLovin-MAX-广告变现策略总结.md)

### 项目分层总图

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
        Port["平台接口层 · Core/Contracts/<br/>广告操作与事件、设备信息<br/>时钟、调度与历史存取"]
        Flow -->|初始化、展示后补货| Route
        Data -->|本轮目标档位| Route
        Route -->|目标档与基准档各补所缺| Stock
        Flow -->|优先占用目标档，其次基准档| Stock
        Stock -->|加载、查询、展示| Port
        Data <-->|读取设备与历史<br/>接收加载结果与展示收益| Port
    end
    AdAdapter["广告平台适配层 · Adapters/Ads/<br/>执行加载与展示，转交加载结果、展示与收益回调"]
    Env["环境适配层 · Adapters/Runtime/<br/>设备信息、调度、计时与本地历史存取"]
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
    class AdAdapter,Env bridge
    style Core fill:#f8fbfa,stroke:#74a298
```

**编译边界在 `Core/Contracts/`。** 接口由核心定义，`Host/` 在启动时将广告平台适配器和环境适配器注入核心。图下方的虚线表示运行时选用的实现。`Core/` 可以单独编译，`MonoBehaviour`、协程和 `MaxSdkBase.AdInfo` 等类型只出现在外层。

### 模块与职责

| 建议目录 | 职责与迁移方式 |
| --- | --- |
| `Core/Flow/` | 从 `AdsManager` 和 `AdBase` 提取请求与展示流程。绑定本次版位和实际展示单元，管理全屏互斥、冷却、奖励与关闭。游戏提供去广告权益和格式规则。 |
| `Core/Routing/` | 按广告格式将决策档位映射为 Ad Unit，独立检查目标与基准的库存，只补缺少的单元。 |
| `Core/Inventory/` | 按单元维护库存，合并重复加载。展示时按目标、基准的顺序复核平台就绪状态并占用。 |
| `Core/Decision/` | 根目录按设备与同格式历史输出档位 ID，预推目标加载成功和失败后的下一档。`Data/` 定义档位枚举和历史快照。`Revenue/` 记录加载、展示与收益，计算 eCPM，并通过运行环境读写历史。`Configuration/` 预留给远程配置。 |
| `Core/Contracts/` | 定义加载、就绪查询、展示及其回调，定义时钟、调度和状态存取接口。参数使用普通 C# 类型，收益包含单元、金额、币种、渠道和精度。 |
| `Host/` | 宿主接入层。组装核心及其依赖，转交业务请求、应用生命周期事件和业务回调。当前 Unity 游戏可沿用静态 `AdsManager` 入口。 |
| `Adapters/Ads/` | 广告平台适配层。实现加载、就绪查询、展示与事件转换。当前实现调用 MAX、订阅与解绑 `MaxSdkCallbacks`、转换 `MaxSdkBase.AdInfo`，并处理横幅创建和销毁。 |
| `Adapters/Runtime/` | 环境适配层。实现主线程调度、计时和状态存取接口。当前实现使用 Unity 主线程和本地存储。 |

### 更换宿主时如何复用核心

以同一款 Android 游戏从 Unity 迁到其他宿主、继续使用 AppLovin MAX 为例。新版设计将选档、兜底、库存、冷却和展示会话都放在 `Core/`。核心只接收业务请求和普通 C# 事件，例如“激励单元加载成功”。谁把这条事件交给核心，由启动时注入的实现决定。

| 模块 | 迁移到新宿主时的处理 |
| --- | --- |
| `Core/` | 新宿主支持核心所需的 .NET 目标框架时，可以复用同一套 C# 源码。核心能否复用同一个已编译程序集，取决于新宿主的运行时和打包方式。 |
| `Host/` | 将新宿主的启动、前后台和业务入口接到核心，把奖励和关闭结果送回对应调用方。原 Unity 场景组件由新宿主的生命周期入口接替。 |
| `Adapters/Runtime/` | 用新宿主的主线程调度器、计时器和本地存储实现相同的接口。若需保留用户的历史 eCPM，还要能读到原存储或迁移对应数据。 |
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
    F->>I: 绑定 Revive 会话，展示已占用单元
    I->>M: 展示兜底单元
    M-->>I: 目标档迟到成功，更新库存并确认成功分支
    M-->>F: 兜底单元收到奖励事件
    F-->>G: 交付一次复活奖励
    M-->>F: 兜底单元关闭
    F-->>G: 结束本次展示
    F->>I: 释放已消耗的单元，安排补货
```

1. **初始化**时，`AdsConfig` 传入各格式按档排列的 ID。Unity 环境适配器从 `Application.persistentDataPath/AdsDecision/<格式>.json` 读取最近一次真实反馈。首版本地规则在无历史时选择中档（单档时选择基准），成功沿用该档，失败降低一档。SDK 就绪即可备基准，推理完成后补齐目标。进入关卡时重复预加载会复用库存。
2. **点击 `Revive`** 时，流程层取得全屏展示权，库存层复核目标，其次复核基准。两者都不可用时立即结束请求。玩家用掉中档且基准仍在时，只需按下一轮决策检查目标库存。
3. **兜底已被选中后，高档加载成功**，记录高档就绪，并为命中的成功分支继续预推。展示会话仍绑定兜底单元，收益和奖励都关联原来的 `Revive`。同一单元的旧加载仍在途时，库存层需等它结束再重发，避免仅凭相同的 `adUnitId` 错认请求。
4. **奖励、收益和关闭各自处理**。奖励事件触发一次业务奖励；收益事件将本次美元收入乘以 1000，更新激励格式的 eCPM；关闭事件释放全屏占用并安排补货。迟到的收益仍需按原展示归属，不能读取下一次展示的版位。

旧版在每个格式组件里保存一份 `_placement`，同格式多个单元又共享 MAX 的静态事件。引入多档时，首先要把**按单元维护的库存**与**按一次展示保存的业务上下文**拆开。底价、倍率和等待时长均作为配置项，具体取值由项目数据与实验决定。

在普通 .NET 测试中，可以注入模拟广告接口和可推进的时钟，依次模拟“兜底就绪、目标档超时、玩家点击、目标档迟到成功”。预期只对兜底单元发出一次展示指令，高档随后进入就绪状态。Unity 主线程和真实 MAX 回调另在 Unity 环境验证。
