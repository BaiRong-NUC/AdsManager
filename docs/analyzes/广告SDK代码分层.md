# Unity 广告 SDK 代码分层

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

源码入口见 [AdsManager.cs](../backups/ads/AdsManager.cs)、[AdBase.cs](../backups/ads/AdBase.cs) 和 [AdRewarded.cs](../backups/ads/AdRewarded.cs)。`backups/` 由 Git 忽略，源码链接用于本地对照。

## 新版建议结构

游戏继续按“复活”“通关”等业务版位调用 `AdsManager`。SDK 内部先决定**允许展示哪种格式**，再为激励或插屏决定**下次预加载哪个单元**。玩家点击时，从实际就绪的库存中确定本次展示对象。首版建议沿用 MAX，横幅和开屏走各自的生命周期，动态底价先用于激励与插屏。[需求背景](AppLovin-MAX-广告变现策略总结.md)

```mermaid
flowchart TD
    Game["Unity 游戏 · 复活、通关、购买、埋点"]
    API["接入层 · AdsManager<br/>配置、初始化、就绪查询、展示和业务回调"]
    Flow["流程层 · 广告格式与展示会话<br/>去广告、全屏互斥、冷却、开屏优先、奖励与关闭"]
    Policy["策略层 · 决定下次加载哪个 Ad Unit<br/>固定单元或动态选档、冷启动、失败降级"]
    Stock["库存层 · 管理每个 Ad Unit 的加载和就绪状态<br/>目标档与无底价档、去重、退避、展示时占用"]
    Adapter["MAX 适配层 · 初始化与四种格式的 API<br/>调用 MaxSdk，接收和转换 MaxSdkCallbacks"]
    MAX["AppLovin MAX Unity SDK"]
    Data["配置与数据 · 地区和格式档位表、实验组、同格式历史 eCPM"]
    Events["事件与收益 · 机会、请求、展示、奖励、关闭、ILRD"]
    Game --> API --> Flow
    Flow -->|开始下一次预加载| Policy
    Data -->|选档输入| Policy
    Policy -->|目标单元和兜底单元| Stock
    Flow -->|查询、占用就绪单元| Stock
    Stock -->|加载、就绪检查和全屏展示| Adapter
    Flow -->|初始化、横幅创建与销毁| Adapter
    Adapter --> MAX
    Adapter -.->|加载结果| Stock
    Stock -.->|无填充或超时| Policy
    Adapter -.->|标准化回调| Events
    Flow -.->|业务机会和展示上下文| Events
    Events -.->|展示、奖励和关闭| Flow
    Events -.->|有效 ILRD 更新历史值| Data
    Events -.->|经接入层交付埋点| API
```

### 根目录模块与旧代码的对应关系

| 建议目录 | 承接的旧职责 | 新增或拆出的职责 |
| --- | --- | --- |
| `Api/` | `AdsManager` 的游戏接口、配置注入、`AdPlacement` 和 `AdFormat` | 保留入口与业务回调语义。若保留旧收益签名，在兼容入口转交 `MaxSdkBase.AdInfo`。 |
| `Flow/` | 管理器的初始化放行、格式选择、冷却，以及全屏组件的展示状态与回调 | 持有当前展示会话，绑定业务版位、实际格式和实际单元。全屏展示互斥，激励奖励与关闭分别交付。 |
| `Routing/` | 旧版直接读取每种格式的固定 ID | 根据配置选择固定单元或动态档位。支持首展参考值、高档失败后的降级和冷却。 |
| `Inventory/` | 三个全屏组件里的 `Load`、`IsReady`、失败重试和关闭后补货 | 按格式和 Ad Unit 跟踪加载中、就绪及占用。目标档和兜底可独立就绪；同一单元合并重复加载。 |
| `Max/` | 管理器中的 MAX 初始化、四个组件中的平台 API 和静态回调订阅 | 集中订阅与解绑，按格式和回调中的 `adUnitId` 分发。横幅保留创建、展示、销毁语义。 |
| `Configuration/` | `AdsConfig` 的 ID、冷却等配置 | 保存地区与格式的档位表、实验分组和策略参数，支持原有单 ID 配置。 |
| `Revenue/` | `ReportAdRevenue`、`OnAdShow` 等事件出口 | 关联业务机会、单元请求与实际展示，转发收入及精度，按格式保存有效 eCPM，供下次选档读取。 |

### 用一次复活检验分层

1. **进入关卡**时，流程层安排激励预加载。策略层读取最近一次有效激励展示的 eCPM，按地区和配置选出目标 Ad Unit。库存层按配置同时或分先后准备无底价单元。
2. **点击 `Revive`** 时，只记一次业务机会。流程层取得全屏展示权，库存层优先占用已就绪的目标档，再尝试已就绪的兜底档。两者都未就绪时，按配置有限等待或结束本次请求，游戏收到关闭或未就绪反馈。
3. **兜底已被选中后，高档加载成功**，只更新高档自己的库存。展示会话仍绑定兜底单元，收益和奖励都关联原来的 `Revive`。同一单元的旧加载仍在途时，库存层需等它结束再重发，避免仅凭相同的 `adUnitId` 错认请求。
4. **奖励、收益和关闭各自处理**。奖励事件触发一次业务奖励；收益事件将本次美元收入乘以 1000，更新激励格式的 eCPM；关闭事件释放全屏占用并安排补货。迟到的收益仍需按原展示归属，不能读取下一次展示的版位。

旧版在每个格式组件里保存一份 `_placement`，同格式多个单元又共享 MAX 的静态事件。引入多档时，首先要把**按单元维护的库存**与**按一次展示保存的业务上下文**拆开。底价、倍率和等待时长均作为配置项，具体取值由项目数据与实验决定。
