# Ant 接入新广告 SDK 第二阶段方案（13.9.9–13.9.13）

> 文档状态：第四版方案（评审稿）。已按“Android/iOS 双端统一梯度、初始化成功即可采集、Firebase/Adjust 等依赖配置全部收进 SDK、保持现有分层与通用性”反馈重写，待评审。
>
> 核对基线：AdsManager `00d97e1`，Ant `feature/ant-ads-sdk-test` 分支 `20e4f633`。
>
> 相关文档：[SDK 接入说明](../../SDK/README.md) · [广告 SDK 代码分层](广告SDK代码分层.md) · [广告埋点对接](广告埋点对接.md) · [19 项数据维度](PixelAntsColony-数据维度对齐.md) · [任务表](插屏主动上探V1任务表.md)

## 1. 结论与范围

### 1.1 本阶段目标

本阶段对应任务表“第二阶段 13.9.9–13.9.13”，目标是在 Ant 中把新 AdsManager SDK 接到可验证、可按启动开关回退的完整链路上，覆盖：

- 由 SDK 统一初始化 MAX、Firebase、Adjust，并集中持有 Crashlytics、RemoteConfig、用户属性、归因回调、事件与收入映射等依赖配置。
- Android 与 iOS 插屏使用同一套通用梯度选档与模型链路；美国 Android 只是第一批放量验证，不是 SDK 能力或配置上的平台特例。
- 继续使用现有 `ecpm-v1` 模型与缺失值处理，不重做模型；按本机累计的展示与结算数据选档。
- 采集沿用“初始化成功即可采集”，不新增分析同意弹层或持久化开关。
- 对局上下文与 `AdModelContext` 8 项宿主特征、4 处插屏和 9 处激励的统一接入及业务回调。
- 保持 `Decision`/`Flow`/`Inventory`/`Tracking`/`Platform`/`Storage`/`Utils` 现有分层，Ant 侧只保留配置数据、薄适配和业务回调。

本阶段只做现有模型与选档/上探能力的通用接入和必要重构，不改 `Flow`/`Decision`/`Inventory` 的核心算法，也不改 `ecpm-v1` 的模型文件。

### 1.2 核心建议

1. **SDK 是唯一初始化与依赖配置入口。** `AdsManager.Init(config)` 内部编排 MAX、Firebase、Adjust 的初始化与配置；Ant 不再调用 `MaxSdk.InitializeSdk()`、`FirebaseApp.CheckAndFixDependenciesAsync()`、`Adjust.InitSdk()`，也不再在业务代码里直接调用 `FirebaseAnalytics.*`、`FirebaseRemoteConfig.*`、`Crashlytics.*`、`Adjust.*`。Firebase 初始化、Crashlytics、首次版本、用户属性、RemoteConfig、归因回调、事件与收入映射都由 SDK 统一执行，不再作为 Ant 的“后置配置”保留。
2. **配置数据与执行逻辑分离。** SDK 定义并执行强类型配置（`AdsConfig`、`FirebaseConfig`、`RemoteConfigConfig`、`AttributionConfig` 等）；Ant 仅在单一 `AntAdConfigSource` 中提供游戏专有的值、映射、字段读取器和业务回调，不保存第二套初始化流程。
3. **双端插屏统一梯度。** SDK 的阶梯、模型和上探逻辑本来就跨平台通用。移除 `AdsConfig.UseUsInterstitialExperiment()` 这种写死美国 Android 单元的平台特例，Android 和 iOS 各自通过同一结构配置插屏单元表与分界。美国 Android 只是第一批放量验证范围，不是 SDK 能力或平台分支。
4. **初始化成功即可采集。** 沿用旧链路行为：Firebase App 依赖检查成功后，SDK 点位、游戏事件与用户属性发送生效；Adjust 初始化成功后归因事件与收入发送生效。不新增分析同意弹层、持久化开关或 `AdAnalyticsGate`，不调用 `SetAnalyticsCollectionEnabled(false)`；Firebase 默认自动采集保持开启。MAX Consent Flow 只负责广告与 ATT 隐私流程，不充当分析采集门禁。
5. **模型缺失值已处理。** 训练端 `nan_mode: Min`，导出模型为每个数值分裂保存 `missing_right`；推理端把空值转 `NaN` 走缺失分支，真实 `0` 保留。新装用户无历史时按 Base 或最近结算价兜底，之后按本机累计的展示与结算数据逐轮选档；老用户覆盖不足字段按 `null` 保留，不构成推理失败。
6. **高内聚、低耦合。** 每个平台适配器只封装一个外部 SDK；`Tracking` 通过 `AdAnalytics` 统一门面分发事件、属性和收入；`Flow`/`Decision`/`Inventory` 不感知 Firebase/Adjust；Ant 业务页面只依赖 `AdsManager`/`AdAnalytics` 公共接口。
7. **启动期二选一与失败隔离。** 开发期保留 `LegacyMax`/`AdsManager` 启动开关；目标配置和上线配置为 `AdsManager`。SDK 内部 MAX、Firebase 与归因模块默认独立初始化、各自回报就绪，互不阻塞；一个平台失败或超时不影响其他平台和广告备货，不自动热切旧链路。若要求 Firebase/Adjust 必须等 MAX Consent Flow 后再启动，在第 10 章单独确认。

### 1.3 明确留到后续阶段

| 内容 | 归属阶段 | 本阶段处理方式 |
| --- | --- | --- |
| 游戏接收七点位并核对远端 BQ 字段、点击与关闭接入、新旧链路收入去重、Taichi 对账 | 第三阶段 13.9.14–13.9.18 | 本阶段已把 Firebase/Adjust 的初始化、事件、属性与收入映射收口到 SDK，保持现网事件口径并避免双报；第三阶段负责 BQ 对账、去重规则验证与数据侧迁移 |
| 广告单元、梯度、上探参数与放量范围的远程化，美国 Android 首批放量配置、正式模式切换 | 第四阶段 13.9.19–13.9.24 | 本阶段用静态配置启用双端通用插屏梯度、内置模型和按需上探；现有 Firebase RemoteConfig 的 AB 实验配置仍在第二阶段迁入 SDK，第四阶段只新增广告策略远程配置 |
| 隔离真机验收和正式发布切换 | 第四阶段 | 本阶段自动验证只用假后端、模拟平台和本地接收器 |

## 2. 当前基线与主要风险

### 2.1 Ant 当前真实链路

Ant 已通过 `Packages/manifest.json` 引用本地 `com.lsframework.ads`，但运行时仍走旧链路：

1. `LoadingScene` 上的 `CommonSdkManager` 等待 `LoadingHeavyWorkGate`。
2. `FireBaseManager.InitSDK()` 异步检查 Firebase 依赖，当前不等待结果。
3. `LoadingScene` 上的 `AdjustCallback` 等待 `LoadingHeavyWorkGate` 后再等 5 帧，直接调用 `Adjust.InitSdk(...)` 并注册归因回调。
4. 约 10 帧后调用 `ApplovinSDKManager.Init()`，由它调用 `MaxSdk.InitializeSdk()`。
5. `OnSdkInitializedEvent` 记录 `BannerCountryCode`，约 5 帧后初始化 `BannerAdsManager`、`InterstitialAdsManager` 和 `RewardedAdsManager`。
6. 旧插屏和激励管理器直接订阅 MAX 全屏事件、直接加载和展示，并触发旧 Firebase、Adjust 收入链路。

`AntAppBootstrapper.ConfigureServices()` 中 `SdkServiceInstaller.Register(...)` 处于注释状态；`ProjectAnalyticsService`、`AdjustAttributionService`、`MaxAdService` 未启用。这些服务会重复初始化 Firebase/Adjust/MAX、订阅全屏事件并自行加载，**本阶段不能启用，迁移后应删除或明确留作禁用历史**。

新 SDK 当前已经具备的能力与缺口：

- `AdsManager.Init(config)` 会创建 `MaxFullScreenPlatform`；MAX 尚未初始化时直接调用 `MaxSdk.InitializeSdk()`，因此 SDK 已可接管 MAX 初始化。
- `MaxFullScreenPlatform.OnInitialized` 当前忽略 `SdkConfiguration`，没有向宿主暴露 `CountryCode`、Consent Flow 地理区域、iOS ATT 状态和初始化完成信号，也无法在 `MaxSdk.IsInitialized()` 为真时取回已有配置。
- SDK 当前只使用 Firebase Analytics 上报和 `Tracking.CanSend`，尚未调用 `FirebaseApp.CheckAndFixDependenciesAsync()` 初始化 Firebase App，也没有 Crashlytics 配置、RemoteConfig 生命周期、用户属性同步、归因和旧收入事件映射；这些仍分散在 Ant 的 `FireBaseManager`、`MsgLogger`、`GameSettings`、`Localization` 与 `AdjustCallback` 中。
- SDK 当前没有 Adjust 依赖或初始化调用。Ant 内嵌 Adjust 5.6.0（`AdjustSdk.Scripts`），初始化在 `AdjustCallback`，事件和收入在 `AdjustManager`，全屏与 Banner 管理器直接调用。新 SDK 需要把 Adjust 作为可选平台适配器纳入，而不是让 Ant 业务继续直接引用 `AdjustSdk`。
- 阶梯选档、`ecpm-v1` 模型、退档和上探逻辑均已实现，但当前只有 `UseUsInterstitialExperiment()` 内置的美国 Android 插屏预设（11 个 Android 单元、9 个分界、美国上探），该方法在非 Android 返回；iOS 与双端激励仍只有 Base，SDK 核心被游戏特定单元表占用，缺少通用宿主配置方式。
- Ant 中仍存在多处直接调用 `FirebaseAnalytics.*`、`Adjust.*` 的代码，采集时机和就绪判断不一致，是迁移时最主要的耦合点。

### 2.2 主要风险

| 风险 | 当前表现 | 处理方向 |
| --- | --- | --- |
| MAX 双初始化 | 旧 `ApplovinSDKManager` 和 `MaxFullScreenPlatform` 都会调用 `MaxSdk.InitializeSdk()` | 新链路只由 SDK 内的 MAX 生命周期适配器初始化；旧入口不再调用 |
| Firebase 双初始化 | 旧 `FireBaseManager.InitSDK`、未启用的 `ProjectAnalyticsService` 和 SDK 新入口都可能调用 `CheckAndFixDependenciesAsync` | 新链路只由 SDK 初始化一次；Ant 删除/禁用旧入口 |
| Adjust 双初始化与类型外泄 | 旧 `AdjustCallback` 和 SDK 新适配都可能调用 `Adjust.InitSdk()`；Ant 业务直接写 `AdjustSdk` 类型 | 新链路只由 SDK 的可选 Adjust 平台适配器初始化一次；Ant 只给配置和业务回调 |
| 全屏双监听、双加载 | 旧 `InterstitialAdsManager`、`RewardedAdsManager` 与新 SDK 同时订阅 MAX 会重复回调和计收 | 新链路不创建、不初始化旧全屏管理器，确认无旧全屏 MAX 订阅 |
| 全屏收入重复 | 旧全屏 `OnAdRevenuePaidEvent` 与新 SDK 默认 `ad_impression` 会各报一次 | 新链路切断旧全屏收入回调；Banner 收入经统一映射保留并单独核对 |
| 游戏特有配置写进 SDK | `UseUsInterstitialExperiment()` 把美国 Android 单元 ID 放进 `AdsConfig`，其他平台无法复用且和首批放量耦合 | 从 SDK 核心移除游戏特定预设；单元表、分界、地区/平台放量全部由宿主配置 |
| 依赖配置分散 | Firebase/Adjust 的初始化、RemoteConfig、用户属性、归因、收入事件分散在 Ant 多个类中，直接调用平台 | SDK 统一配置、状态机与执行；Ant 只提供配置值和业务回调，业务事件走 SDK 门面 |
| 采集时机不一致 | 各调用点自行判断 `FireBaseManager.IsReady` 或直接调用，初始化前后行为不统一 | 由 SDK 统一门面按各平台就绪状态判断；初始化成功即可采集，未就绪直接丢弃，不缓存补发，不引入分析同意门禁 |
| 对局上下文取错 | 通关后 `CurrentLevel` 已指向下一关；大厅每日奖励没有活跃对局 | 统一上下文提供器，展示时显式传不可变快照，不读可变全局值 |
| 同步回调导致状态卡死 | `TryShow` 被拦截时 `onClose` 或 `onResult` 可能同步到达 | 页面先锁按钮，再调用；适配层保证恰一次回调并统一收尾 |
| 开发分支自动发奖 | 旧代码在 `rewardAdsManager == null` 时部分页面直接发奖 | 生产新链路把“缺失 SDK”当 `Failed`；自动发奖只允许放在显式测试替身 |
| QA 污染线上数据 | Firebase、Adjust 配置指向正式环境时，调试新链路可能上报远程事件 | QA 使用本地接收器、模拟平台和假 Firebase/Adjust 初始化，不发起真实远程请求 |

## 3. 目标结构

### 3.1 模块职责

建议在 Ant 的 `Assets/AntGame/Scripts/Sdk/Ads/` 下增加新链路代码，与 `Assets/AntGame/Resources/sdk/` 里的旧管理器隔离；SDK 能力按现有分层落在 `SDK/Runtime/Platform/`、`SDK/Runtime/Tracking/` 和根入口，不新建与现有七层平行的第二套架构。

```mermaid
flowchart TD
    Boot[Loading 启动流程] -->|启动配置| Host[AntAdHostBootstrap / AntAdConfigSource]
    Host -->|AdsConfig: 单元表/分界/特征/FirebaseConfig/AttributionConfig| Sdk[AdsManager SDK]
    Sdk --> Runtime[AdSdkRuntime 初始化编排]
    Runtime -->|MAX 初始化与状态| MaxLife[Platform/Max MaxSdkLifecycle]
    Runtime -->|Firebase 初始化与配置| FbBoot[Platform/Firebase FirebaseBootstrap]
    Runtime -->|归因初始化与回调| Attr[Platform/Attribution AttributionBootstrap]
    MaxLife --> Max[AppLovin MAX]
    FbBoot --> Firebase[Firebase App / Analytics / RemoteConfig / Crashlytics]
    Attr -->|平台契约| Adapter[SDK 可选 Platform/Adjust 适配器]
    Adapter --> Adjust[Adjust SDK]
    Sdk --> Flow[Flow / Decision / Inventory 现有核心]
    Flow --> MaxFull[Platform/Max MaxFullScreenPlatform]
    MaxFull --> Max
    Flow -.加载与展示回调.-> Sdk
    Host -->|RemoteConfigApplied / AttributionChanged 业务回调| GameBiz[Ant 业务状态回写]
    Host -->|MAX 就绪后只初始化 Banner| Banner[旧 BannerAdsManager]
    Banner -->|Banner 创建、展示、收益回调| Max
    Banner -->|统一收入映射入口| Analytics[Tracking/Analytics AdAnalytics 门面]
    Page[13 个业务页面] -->|版位、奖励类型、回调| Service[AntAdsService]
    Context[AdGameContextProvider] -->|对局快照| Service
    Service -->|启动期固定选择| Legacy[LegacyMaxBackend]
    Service -->|启动期固定选择| New[AdsManagerBackend]
    Legacy -->|旧管理器调用| Old[InterstitialAdsManager / RewardedAdsManager]
    New -->|TryShow 与回调| Sdk
    Page -->|业务事件/用户属性/Adjust 事件| Analytics
    Analytics --> FbBoot
    Analytics --> Attr
    Feature[AdModelContextProvider] -->|8 项宿主特征| Flow
    Ledger[AdEngagementStore] -->|安装日、活跃日、当日游玩| Feature
```

上图中实线表示调用、配置或数据提供方向，虚线表示返回。各组件职责如下：

| 组件 | 归属 | 建议职责 |
| --- | --- | --- |
| `AdsManager`、`AdSdkRuntime` | SDK 根入口 | 唯一公共初始化与展示入口，内部由 `AdSdkRuntime` 编排 MAX、Firebase、Adjust 的初始化状态机、就绪回调与退出清理；`Flow`/`Decision`/`Inventory` 保持现有职责 |
| `Platform/Max` | SDK Platform | `MaxSdkLifecycle` 负责 MAX 初始化、`CountryCode`、Consent Flow 地理区域和 iOS ATT 状态；`MaxFullScreenPlatform` 只负责全屏加载、展示和回调 |
| `Platform/Firebase` | SDK Platform | 唯一封装 Firebase App/Analytics/RemoteConfig/Crashlytics 的地方；`FirebaseBootstrap` 完整执行依赖检查、Crashlytics、首次版本、初始用户属性、RemoteConfig 默认值/拉取/激活/应用、属性同步和失败回退 |
| `Platform/Attribution` | SDK Platform | 定义厂商无关的 `IAttributionPlatform`、`AttributionConfig`、`AttributionInfo` 与 `AttributionBootstrap`；负责归因初始化、归因回调、属性/事件映射、Token 去重和广告收入上报 |
| `Platform/Adjust` | SDK 可选平台扩展 | 独立的可选程序集/集成模块，仅在项目安装 Adjust 时编译；把统一的归因契约翻译为 Adjust 5.6.0 的 `InitSdk`、事件、广告收入与归因回调，不承载配置策略或游戏业务 |
| `Tracking/Analytics` | SDK Tracking | `AdAnalytics` 统一门面，向 SDK 和游戏提供事件、用户属性、归因事件、广告收入写入；内部按各平台就绪状态分发到 Firebase 和归因模块，切回 Unity 主线程并保证不重复上报 |
| `Tracking/Firebase` | SDK Tracking | 保留七点位映射、快照编码和 `FirebaseEventSink`；`FirebaseEventSink` 与旧收入事件映射都经 `Platform/Firebase`，不直接调用静态 Firebase 类型 |
| `AntAdHostBootstrap`、`AntAdConfigSource` | Ant 宿主 | 只组装单元表、分界、特征提供器、`FirebaseConfig`、`AttributionConfig`、可选 Adjust 适配器工厂和业务回调，然后调用 `AdsManager.Init(config)`；不初始化或直连任何外部 SDK |
| `BannerAdsManager` | Ant 旧代码 | 旧 SDK 的 Banner 管理器；两条链路均保留，新链路下只复用 SDK 已初始化的 MAX，不初始化 MAX 或旧全屏管理器；Banner 收入通过 `AdAnalytics` 同一收入映射入口上报 |
| `AntAdsService` | Ant 适配 | 13 个页面唯一全屏入口；负责对局快照、业务频控、提示层与叶子转场、回调单次保障、计时与忙碌状态收尾 |
| `LegacyMaxBackend` | Ant 适配 | 把旧插屏、激励管理器包装成 `AntAdsService` 的统一回调语义，仅用于开发期对照和回退 |
| `AdsManagerBackend` | Ant 适配 | 只调用 `AdsManager.Is*Ready`、`TryShowInterstitial`、`TryShowRewarded`，不自行维护奖励、加载或模型 |
| `AdGameContextProvider` | Ant 宿主 | 维护当前对局 `LevelId`、`UnitId`、`Flag`，向旧 `MsgLogger` 与新 SDK 提供同一份对局标识 |
| `AdModelContextProvider` | Ant 宿主 | 汇总固定设备信息和本地序列状态，返回只读 `AdModelContext`；每轮推理前由 SDK 调用一次 |
| `AdEngagementStore` | Ant 宿主 | 保存安装日、7 日活跃台账、当前 UTC 日游玩时长，并处理老用户迁移 |

迁移完成后，Ant 的 `FireBaseManager`、`AdjustCallback`、`AdjustManager` 不再承担初始化或直接上报职责：新链路只保留业务回调和数据映射，旧实现仅在 `LegacyMax` 对照路径中暂时保留并明确隔离；稳定后删除。未启用的 `ProjectAnalyticsService`、`AdjustAttributionService`、`MaxAdService`、`SdkServiceInstaller` 保持禁用或删除，避免双初始化。

### 3.2 单一链路不变量

以下约束应作为代码评审和测试的硬条件：

- 新链路启动过程中只允许 SDK 内的平台模块各调用一次 `MaxSdk.InitializeSdk()`、`FirebaseApp.CheckAndFixDependenciesAsync()` 和 `Adjust.InitSdk()`；旧 `ApplovinSDKManager.Init`、`FireBaseManager.InitSDK`、`AdjustCallback.Start`、`SdkServiceInstaller` 和 `MaxAdService` 的初始化职责不得同时启用。
- 新链路中 Ant 业务代码不再直接出现 `FirebaseAnalytics.*`、`FirebaseRemoteConfig.*`、`Crashlytics.*`、`Adjust.*`、`AdjustSdk.*`、`FirebaseApp.*` 调用。唯一出现 `AdjustSdk` 类型的地方是 SDK 自己的可选 `Platform/Adjust` 适配器，它只做平台协议翻译，不包含配置、状态机或游戏规则。
- SDK 核心（`Decision`、`Flow`、`Inventory` 以及通用的 `Platform/Contracts`、`Tracking/Analytics`）不得包含 Ant 的游戏单元 ID、Adjust Token、用户属性名或 Ant 类型；单元表、属性映射和事件 Token 全部由宿主配置。
- SDK 核心不得通过 `if (UNITY_IOS)` 或 `if (UNITY_ANDROID)` 决定是否启用插屏梯度；平台差异只体现在宿主提供的单元表、分界、地区确认和放量范围。
- 选择新链路时，不创建、不初始化 `InterstitialAdsManager` 和 `RewardedAdsManager`，不调用 `MaxSdk.LoadInterstitial`、`MaxSdk.LoadRewardedAd` 或对应 `Show`。
- 选择旧链路时，不调用 `AdsManager.Init`，不挂新 SDK 的全屏 MAX 回调。
- Banner 是例外：两条链路都保留 `BannerAdsManager`，但只处理 Banner 事件；新链路下它复用 SDK 已初始化的 MAX，不能代为初始化 MAX 或旧全屏管理器，其收入也走 `AdAnalytics` 统一映射，避免在 Ant 里再建一套 Firebase/Adjust 出口。
- 链路模式在启动时读取一次并固定；运行中不按场景、网络或初始化结果热切换。

### 3.3 SDK 分层改造与依赖方向

按照 [广告 SDK 代码分层](广告SDK代码分层.md) 的现有七层职责扩展，各模块只承担自己的内聚职责：

| 层/目录 | 本阶段职责 | 明确不负责或禁止依赖 |
| --- | --- | --- |
| `Decision`、`Flow`、`Inventory` | 保持现有选档、上探、库存、加载与展示算法；`ecpm-v1` 与缺失值处理不改；只调整 `AdsConfig` 装配和测试 | 不感知 Firebase、Adjust、MAX 初始化，不持有游戏单元表 |
| `Platform/Contracts` | 现有 `IAdLoader`、`IAdPresenter` 与平台数据结构；新增最小 `IAttributionPlatform` 接口 | 不引用具体平台 SDK 类型，不承载业务规则 |
| `Platform/Max` | 拆出 `MaxSdkLifecycle`：订阅早于初始化，处理已初始化时的 `MaxSdk.GetSdkConfiguration()`，保存 `CountryCode`、Consent Flow 地理区域和 iOS ATT 状态；`MaxFullScreenPlatform` 只保留全屏加载、展示与回调 | 不处理 Firebase/Adjust，不保存业务对局状态 |
| `Platform/Firebase` | `FirebasePlatform` 封装 App 检查、Analytics、RemoteConfig、Crashlytics 的全部底层调用；`FirebaseBootstrap` 实现初始化与配置状态机；配置 DTO 为 `FirebaseConfig`、`RemoteConfigConfig`、`CrashlyticsConfig` | 不引用 Ant 类型，不直接决定游戏 AB 分组，不感知广告库存 |
| `Platform/Attribution` | `AttributionConfig` 与 `AttributionBootstrap` 只依赖厂商无关的 `IAttributionPlatform` 与 `AttributionInfo`；负责初始化、归因回调分发、属性/事件映射、事件 Token 去重和收入上报 | 不直接引用 `AdjustSdk` 程序集，不把游戏业务状态写进 SDK |
| `Platform/Adjust`（可选） | 用独立可选程序集封装 Adjust 5.6.0，实现 `IAttributionPlatform`；未安装 Adjust 的项目不编译，核心 SDK 不产生硬依赖 | 不定义配置、去重或业务规则，不引用 Ant 类型 |
| `Tracking/Firebase` | 保留七点位映射、快照编码、`FirebaseEventSink` 与 `FirebaseReporter` 兼容包装；统一委托 `IFirebasePlatform` 并按平台就绪状态判断 | 不初始化 Firebase，不直接调用静态 Firebase 类型，不承载旧收入配置 |
| `Tracking/Analytics` | 新增 `AdAnalytics` 统一门面和 `LegacyAdRevenueMapper`；配置 `LegacyAdRevenueConfig`；负责事件、属性、归因事件与广告收入分发，旧收入映射通过 `IFirebasePlatform`/`IAttributionPlatform` 输出 | 不初始化 Firebase/Adjust，不暴露第三方 SDK 类型，不绕过平台就绪状态 |
| `Storage` | 保留统计存档；新增小的键值存储抽象（首次版本、事件去重键、旧收入累计）默认落 `PlayerPrefs`，测试可注入内存实现 | 不发远程请求，不依赖平台 SDK |
| `AdsManager`、根配置 | `AdsConfig` 接收 `Firebase`、`Attribution`、`LegacyAdRevenue` 子配置与初始化回调；`AdsManager` 保持薄门面并委托 `AdSdkRuntime` | 不把业务解析或厂商 API 写在根入口 |
| Ant 宿主 | 只保留配置源、业务回调（`AbTestConfig.ApplyRemoteValues`、`WalletService`、`MsgLogger` 业务状态等）和页面业务逻辑；Adjust 适配器通过 SDK 可选模块提供 | 不直接调用 Firebase/Adjust/MAX 初始化，不保存第二套配置或厂商类型 |

依赖方向固定为：`Ant 页面/宿主 → AdsManager/AdAnalytics 门面 → AdSdkRuntime/Tracking → Platform 契约 → 平台适配器 → 第三方 SDK`；`Flow/Decision/Inventory` 只依赖现有的 `Decision`/`Utils`/`Storage` 契约，不新增对 Firebase、Adjust 或 MAX 初始化模块的依赖。`Tracking/Analytics` 只依赖 `Platform/Contracts` 与自身事件模型，测试时可直接注入假的门面后端。

### 3.4 配置收口方式

所有依赖配置类、校验和执行时机由 SDK 定义并持有；Ant 的 `AntAdConfigSource` 只填入现网的值和委托。示意结构如下（字段名以实现时定稿为准）：

```csharp
var config = new AdsConfig(
    interstitialIds: PlatformInterstitialIds(),
    interstitialBoundaries: PlatformInterstitialBoundaries(),
    rewardedIds: rewardedIds)
{
    ModelContext = ReadAdModelContext,
    Firebase = new FirebaseConfig
    {
        Crashlytics = new CrashlyticsConfig { ReportUncaughtExceptionsAsFatal = true },
        FirstVersion = new FirstVersionConfig
        {
            PropertyName = "first_version",
            PlayerPrefsKey = "FirstVersion"
        },
        InitialUserProperties = ReadInitialAnalyticsProperties,
        RemoteConfig = new RemoteConfigConfig
        {
            Defaults = remoteDefaults,
            CacheHours = 12,
            Fields = remoteFields,
            OnApplied = snapshot => ApplyGameAbValues(snapshot)
        }
    },
    LegacyAdRevenue = new LegacyAdRevenueConfig
    {
        // 配置 Ad_Impression_Revenue, Total_Ads_Revenue_001 和 Adjust 广告收入的统一映射.
    },
    Attribution = new AttributionConfig
    {
        // 适配器由 SDK 的可选 Adjust 模块提供, Ant 不出现 AdjustSdk 类型.
        Platform = AdjustAttributionPlatformFactory.Create(),
        AppToken = "<adjust app token>",
        Environment = AttributionEnvironment.Production,
        CostDataEnabled = true,
        InitialUserProperties = adjustInitialProperties,
        UserPropertyBindings = adjustPropertyBindings,
        Events = attributionEvents,
        OnAttribution = info => OnAdjustAttribution(info)
    },
    OnStateChanged = OnSdkStateChanged
};
AdsManager.Init(config);
```

配置所有权约定：

- SDK 负责配置类型、默认值策略、校验、日志、状态流转、线程切换、持久化去重和失败降级；同一配置在 `Init` 时冻结，运行中不随意替换。RemoteConfig 快照和归因结果先映射为厂商无关的 `RemoteConfigSnapshot`、`AttributionInfo` 再交给宿主，Ant 不接触 Firebase/Adjust 类型。
- Ant 负责提供真实单元 ID、分界、RemoteConfig 默认值与字段映射、初始用户属性、Adjust Token 映射、RemoteConfig 与归因回调中的业务状态更新；这些值集中在一个配置源，不得再保留一套并行的 Firebase/Adjust 初始化配置。
- 今后接入其他分析平台时，按同样的 `Platform/Contracts` + `Tracking/Analytics` 方式扩展，不修改 `Flow`/`Decision`/`Inventory` 和页面。

## 4. 13.9.9 游戏初始化

### 4.1 启动时序

`CommonSdkManager` 的“等 10 帧、等 5 帧”改为显式完成信号。`AdsManager.Init(config)` 统一受理 MAX、Firebase 与 Adjust 的初始化和配置，SDK 暴露只读状态快照及状态变化回调，至少包含 `CountryCode`、Consent Flow 地理区域、iOS ATT 状态、`MaxReady`、`FirebaseReady`、`RemoteConfigApplied`、`AttributionReady` 和失败原因。默认方案如下：

1. 等待 `LoadingHeavyWorkGate`，Loading 场景继续覆盖游戏 UI。
2. 组装 `AdsConfig`：双端各自的插屏单元表与分界、激励 Base、`ModelContext`、`FirebaseConfig`、`AttributionConfig`、测试环境用的本地 `Sink`。Firebase 默认值、属性映射、Adjust 配置和业务回调也在这一步交给 SDK，初始化开始后不再补改配置。
3. 在 Unity 主线程调用一次 `AdsManager.Init(config)`。返回值 `true` 只表示 SDK 已受理，不代表广告库存或第三方平台已就绪。
4. `AdSdkRuntime` 校验并冻结配置，然后独立启动 MAX、Firebase、归因三个平台生命周期。三者互不等待，各自只启动一次，各自维护 `Initializing`、`Ready`、`Failed` 或 `TimedOut` 状态。
5. **MAX 生命周期**：`MaxSdkLifecycle` 先订阅回调，再检查 `MaxSdk.IsInitialized()`。若宿主或其他旧入口已经初始化 MAX，则用 `MaxSdk.GetSdkConfiguration()` 取回配置并直接标记就绪，不重复调用 `MaxSdk.InitializeSdk()`；否则调用一次初始化。成功后保存 `SdkConfiguration.CountryCode`、`ConsentFlowUserGeography` 和 iOS `AppTrackingStatus`，再开放全屏流程首轮预加载。国家码由 SDK 提供给 `AdModelContext`，Ant 不直接读 MAX 类型。
6. **Firebase 生命周期**：`FirebaseBootstrap` 调用一次 `FirebaseApp.CheckAndFixDependenciesAsync()`。返回 `Available` 后按配置完成 Crashlytics 开关、首次版本只写一次、初始用户属性、RemoteConfig 默认值设置、拉取、激活、应用与用户属性同步。`FirebaseReady` 只表示 Firebase App 可用；RemoteConfig 有独立状态，拉取失败、无网络或超时时回填默认值并调用一次 `OnApplied`，不阻塞广告和其他平台。全部 Firebase/RemoteConfig 逻辑都在 SDK 内执行，不再由 Ant 执行“Firebase 后置配置”。
7. **归因生命周期**：`AttributionBootstrap` 在配置了归因平台且工程包含 SDK 的可选 Adjust 模块时，调用一次 Adjust 初始化和归因回调注册；未提供配置或工程没有 Adjust 时跳过并记录日志，标记 `AttributionReady=false`，不阻断广告。归因回调到达后，SDK 完成用户属性同步、`ls_adjust_callback` 和业务回调；同一进程首次有效归因只上报一次，与现网 `WalletService.IsAdjustCallback` 口径一致。
8. 宿主通过 SDK 回调只做业务状态衔接：MAX 就绪后把 `CountryCode` 传给 Banner/AB 逻辑并按需调用旧 `BannerAdsManager.InitializeBannerAds(...)`；RemoteConfig 应用后由 SDK 把快照交给 `AbTestConfig.ApplyRemoteValues(...)`；归因回调后更新 `WalletService`、`MsgLogger` 等业务状态。Banner 只使用 MAX 的 Banner API，不创建旧插屏、激励管理器，也不再次初始化 MAX。
9. 各平台失败、超时或迟到成功都不阻塞其余平台。`MaxReady=false` 时请求按 SDK 现状安全收尾；`FirebaseReady=false` 时远程事件丢弃且不补发；`AttributionReady=false` 时归因事件与收入丢弃，广告继续；迟到成功只更新状态并允许之后的事件，不重放此前事件，也不重复初始化其他平台。

**这里说的 Consent Flow 是什么**：它是 AppLovin MAX 自带的条款与隐私政策同意流程，不是 Ant 自写的第二个弹窗，也不是分析采集同意。Ant 的 `ProjectSettings/AppLovinInternalSettings.json` 已经设置 `consentFlowEnabled=true`，并配置了隐私政策、服务条款和 iOS 多语言 ATT 文案。只要调用 `MaxSdk.InitializeSdk()`，MAX 会按用户地区和系统平台自动执行对应的 CMP（Android Google UMP、iOS UMP/ATT）流程，完成后才触发 `OnSdkInitializedEvent`。不要每次启动手动调用 `MaxSdk.CmpService.ShowCmpForExistingUser()`；只有产品明确需要“老用户重新同意”时才主动重弹，并在调用前检查 `HasSupportedCmp` 并处理 `FormNotRequired`、`FormUnavailable`、`IntegrationError`。`MaxSdkLifecycle` 负责保存结果，不把 Consent Flow 当成 Firebase/Adjust 的采集门禁。

如果以后还要把 Facebook、Taichi 等其他 SDK 纳入统一初始化，也按同样的可选平台模块接入，不改动 `Flow`/`Decision`/`Inventory`。是否要让 Firebase/Adjust 等待 MAX Consent Flow 是独立的产品与技术选择，见第 10 章；本方案默认独立初始化，与现网行为一致且故障隔离更好。

### 4.2 阶梯竞价与单元配置

本阶段 Android 和 iOS 插屏都要配置有效梯度，继续使用现有 `ecpm-v1` 模型、选档和上探能力；激励与 Banner 暂保持 Base。只要任一格式存在有效梯度，SDK 会在 `Init` 时自动加载内置模型：

| 格式与平台 | Base 单元 | 梯度与分界 | 本阶段处理 |
| --- | --- | --- | --- |
| Android 插屏 | `f5633c43d560e0a1` | 11 个 Android 单元（Base + 十档）和 9 个分界，当前写在 `UseUsInterstitialExperiment()` | 把这组游戏专有单元与分界迁到 `AntAdConfigSource`；核对 MAX 后台底价严格递增后配置 `InterstitialProbe.ConfirmAscendingFloors` |
| iOS 插屏 | `05a0a6a4f2ca34e2` | 待提供 iOS Base、各档单元与分界；SDK 不限制档位数 | 必须用与 Android 相同的 `InterstitialIds`、`InterstitialBoundaries` 配置接入，不再退化为“iOS 只走 Base”；底价清单和可上探地区由第 10 章确认 |
| Android 激励 | `7dd0cd2be7eeefea` | 暂不配置 `RewardedBoundaries` | `RewardedIds` 只传 Base，本阶段不启用激励上探 |
| iOS 激励 | `360d1a88c977eff6` | 暂不配置 `RewardedBoundaries` | `RewardedIds` 只传 Base，本阶段不启用激励上探 |
| Banner | `b5c66d3ad8929676` | 继续由旧 `BannerAdsManager` 使用单 Base | 本阶段不做 Banner 阶梯或新 SDK 库存迁移 |

**iOS 与 Android 的差异只在配置值和放量范围，不在 SDK 算法。** `InterstitialIds`、`InterstitialBoundaries`、`InterstitialProbe` 和 `ecpm-v1` 都不区分平台。`AntAdConfigSource` 按构建平台提供对应的单元表与分界；MAX 后台为 iOS 配好同结构单元后即可复用同一套选档、退档和上探逻辑，无需新增 iOS 特例。是否有首批国家/平台放量限制属于启动配置或第四阶段远程配置，不写进 SDK 核心。

SDK 已有的模型与上探能力不需要重新实现，第二阶段直接接入并验收：

- **eCPM 预测模型**：`AdsConfig.ResolveModel` 在任一格式有有效梯度和分界时读取内置 `model.bytes`，由 `EcpmPredictor` 根据 19 项候选预测美元 eCPM。当前 `ecpm-v1` 入选地区、格式和 7 项同格式历史共 9 项；预测价按分界查常规档 N。没有历史或模型失败时按最近结算价或 Base 兜底；之后随本机展示、结算数据积累逐轮选档。空值进入模型缺失分支，不视为推理失败。
- **主动上探**：`InterstitialProbe` 和 `RewardedProbe` 已实现，默认关闭。`ConfirmAscendingFloors` 用于确认某国家/这套单元底价严格递增，`Enabled` 控制是否启用上探；两者必须分开配置。上探使用最近三次已结算普通展示的连跌信号计算候选 H，并受 Base 就绪、同格式在途、30 分钟间隔、三次普通展示和 24 小时最多三次等频控限制。双端都具备启用能力；本阶段 Android、iOS 各自是否启用及开放哪些国家见第 10 章，激励上探保持关闭。
- **移除游戏特例**：删除 `AdsConfig.UseUsInterstitialExperiment()`，不再把美国 Android 单元 ID、分界和“仅 US”上探确认硬编码在 SDK 核心。原方法中的 Android 清单迁到 Ant 配置源；上探必须显式配置 `InterstitialProbe.Enabled` 与 `ConfirmAscendingFloors`，避免调用预置方法时隐式开启。

配置和规则要求：

- 每个平台的插屏单元表从 Base 开始，后续按实际底价升序排列；有 N 个单元时必须有 N−1 个正数分界，等值进入较高档。激励本阶段只传 Base、不传分界。Android 与 iOS 的单元数量可以不同，但各自必须满足同一校验规则。
- 单元、分界、Firebase/Adjust 配置统一收拢到一个只读配置源，不在多个页面重复硬编码。不要恢复当前未接入的 `MonetizationSettings` 第二套入口；旧 `ApplovinSDKManager` 只保留尚未迁移的 Banner、`HasRemoveAD` 等兼容访问，不再作为新链路的初始化入口。
- 初始化前设置 `config.ModelContext = ReadAdModelContext`。插屏有有效梯度时，SDK 会在 `Init` 时加载 `ecpm-v1` 并读取 8 项宿主特征；`Tracking.LocalStatistics = true` 必须开启，模型历史、上探频控和落地存档都依赖本地统计。
- `Tracking.LocalFiles` 沿用默认值，编辑器和开发包开启、正式包关闭；QA 可显式打开或改绑本地接收器。激励上探 `RewardedProbe.Enabled` 保持关闭。
- **常规插屏阶梯**和**主动上探**分开验收。常规阶梯是“模型预测价选档 N，加载失败退相邻档，再失败用 Base”；主动上探是满足连跌条件后按频控尝试更高档。关闭 `InterstitialProbe.Enabled` 时只运行常规阶梯。
- 启动时必须校验平台对应的插屏单元数量、分界长度、正数/有限值以及 Base 是否存在。校验不通过记录错误并退回可用 Base，但验收不得把这种降级当成阶梯通过，也不得用另一平台的单元表兜底。
- 新装用户没有历史时首轮使用 Base 或最近结算价兜底；产生展示和结算历史后再预测。验收要分别用 Android 与 iOS 配置构造已有历史后的选档、退档、Base 兜底、实际展示单元点位，以及开启上探时的连跌触发和频控，而不是只验证初始化成功。

### 4.3 启动开关与失败处理

增加一个启动期枚举，例如 `LegacyMax`、`AdsManager`。开发期本地可默认 `LegacyMax` 方便对照旧行为，QA 用例和测试注入显式选择 `AdsManager`；读取后缓存，不允许运行中改写。13.9.13 验收通过后，上线配置必须切到 `AdsManager` 并启用已确认的插屏梯度；继续默认旧链路或不接插屏梯度不能算第二阶段完成。第四阶段再把配置迁到远程控制并正式替换旧全屏入口。

| 场景 | 行为 |
| --- | --- |
| MAX 已被宿主初始化 | 订阅回调后用 `MaxSdk.GetSdkConfiguration()` 取回国家码、地理区域和 ATT 状态，直接标记就绪，不重复调用 `InitializeSdk()` |
| MAX 初始化失败或长时间无回调 | 记录错误和当前状态；页面展示请求安全结束，不影响 Firebase/归因初始化，不自动改走旧链路 |
| Firebase 依赖失败或超时 | 记录错误并置 `FirebaseReady=false`；广告和归因仍可初始化，远程事件不发送，本地统计保留；迟到成功只更新状态，不补发旧事件 |
| RemoteConfig 拉取失败、无网络或超时 | 应用默认值并调用一次 `OnApplied`，记录降级原因；不阻塞广告、不重复回调业务，后续成功只在新会话或显式刷新时应用 |
| 归因初始化失败、缺少配置或缺少可选 Adjust 模块 | 记录错误/警告并把 `AttributionReady` 置为假；广告仍可用，不重复调用初始化，也不回退旧链路 |
| `AdsManager.Init` 返回 `false` 或抛错 | 记录错误，置为新链路不可用；`onClose` 或 `Failed` 必须恰好回调一次 |
| 单元数组为空 | 对应格式停用；展示请求按无库存或失败安全收尾，不在页面层自行补发奖励 |
| 插屏阶梯配置缺失或无效 | 明确记录插屏梯度配置错误；该格式至少保留 Base 兜底，但上线验收不得通过 |
| 重复进入启动流程 | 初始化幂等；不会重复调用 `AdsManager.Init`、`MaxSdk.InitializeSdk`、`CheckAndFixDependenciesAsync`、`Adjust.InitSdk` 或重复订阅 MAX |
| 新链路运行中出错 | 不回退旧链路；下次冷启动按开关重新选择 |

## 5. 13.9.10 初始化与采集

### 5.1 采集口径：初始化成功即可采集

本阶段把广告隐私与数据采集分开，但不新增分析同意系统：

- **广告与个性化同意**仍由 MAX 内置 Consent Flow、CMP 和 iOS ATT 处理，由 `ProjectSettings/AppLovinInternalSettings.json` 配置。它决定广告平台如何使用设备数据与是否个性化，不是 Firebase/Adjust 的采集开关。
- **Firebase 采集**沿用旧 SDK 行为：`FirebaseApp` 依赖检查成功后即可自动采集和接收 `AdAnalytics` 事件；不调用 `SetAnalyticsCollectionEnabled(false)`，不让 MAX Consent Flow 阻塞 Firebase 初始化。
- **Adjust 采集**沿用旧 SDK 行为：Adjust 初始化成功后即可归因、发送事件和广告收入；不调用 `TrackMeasurementConsent(false)` 或 `Disable`。
- 因此不引入 `AdAnalyticsGate`、不增加首启分析同意弹层、不定义分析同意的默认值或持久化键，也不新增“拒绝分析时关闭 Firebase 全局自动采集”的分支。将来若产品/法务要求分析同意，应作为一个独立需求修改 SDK 与 Ant，不在本阶段暗含。

旧链路（迁移前 Ant 现网代码）的基线与此一致：

- `FireBaseManager.InitSDK()` 在 `Firebase.FirebaseApp.CheckAndFixDependenciesAsync()` 返回 `Available` 后置 `IsReady=true`，随后立刻配置 Crashlytics、用户属性和 RemoteConfig；代码没有任何分析同意判断或停采调用。
- 游戏手写事件和用户属性只判断 `FireBaseManager.IsReady`；`MsgLogger` 从 `Task.Run` 直接调用 `FirebaseAnalytics`。
- `AdjustCallback.Start()` 直接调用 `Adjust.InitSdk(...)`（Production、开启成本数据归因、注册归因回调），没有等待 MAX Consent Flow，也没有测量同意控制；`AdjustManager` 直接上报事件与收入。
- 结论：现网实际口径就是“平台初始化成功后允许采集”。新 SDK 原样继承，不在初始化流程里附加新的产品决策。

各就绪状态对应行为：

| 状态 | 行为 |
| --- | --- |
| `FirebaseReady=false` | `AdAnalytics` 的 Firebase 事件和属性直接丢弃，不排队、不补发；SDK 七点位同样丢弃；本地统计和广告继续 |
| `FirebaseReady=true` | Firebase 自动采集正常开启；`AdAnalytics`、`FirebaseReporter` 和 SDK 七点位正常发送 |
| `RemoteConfigApplied=false` | 不阻塞 Firebase 事件；就绪后应用默认值或远程值并通知一次业务 |
| `AttributionReady=false` | Adjust 事件和收入丢弃且不补发；广告与 Firebase 不受影响 |
| `AttributionReady=true` | 归因回调、映射事件和广告收入正常上报 |
| `MaxReady=false` | 广告库存不可用、展示请求安全结束；Firebase/Adjust 初始化与采集不因此停摆 |
| `onClose` / `onResult` | 始终按展示结果交付一次，不依赖 Firebase/Adjust 状态 |

`Tracking.CanSend` 仅保留为宿主附加过滤扩展点，默认返回 `true`，不再承担分析同意或 `FirebaseReady` 判断。默认 Firebase 出口的有效发送条件统一为“SDK 已初始化、Firebase 就绪、`CanSend` 允许”；默认归因出口为“归因就绪、`CanSend` 允许”。Ant 不需要设置 `config.Tracking.CanSend`。

### 5.2 Firebase、RemoteConfig、归因与收入全部由 SDK 执行

原来说的“Firebase 后置配置”不再留给 Ant，全部落到 SDK 的 `Platform/Firebase`、`Platform/Attribution`、`Tracking/Analytics`，由配置驱动、统一切回 Unity 主线程执行：

| 能力 | SDK 内归属 | 从 Ant 迁入的内容 |
| --- | --- | --- |
| Firebase App 与 Crashlytics | `Platform/Firebase/FirebaseBootstrap` | `CheckAndFixDependenciesAsync` 只调用一次；`ReportUncaughtExceptionsAsFatal` 按配置设置；就绪状态由 SDK 提供，不再保留 `FireBaseManager.IsReady` 作为第二状态源 |
| 首次版本 | `Platform/Firebase` + `Storage` 键值存储 | `PlayerPrefs["FirstVersion"]` 为空时写入 `Application.version`，并写 `first_version` 用户属性；已存在时不重复写 |
| 初始用户属性 | `Platform/Firebase` | 通过 `FirebaseConfig.InitialUserProperties` 提供设置类属性（`sound`、`music`、`vibration`、`night_mode` 等）、`language`、归因初始值和其他游戏属性；Firebase 就绪时统一写入，不再由 Ant 在多个 `Push*` 方法里直接调用 |
| RemoteConfig | `Platform/Firebase/RemoteConfig` | 默认值（`test_group_1` 至 `test_group_6`、`AbTestConfig.KeyLevelSource`、`AbTestConfig.KeyBanner`）、12 小时缓存、拉取、激活、离线/失败回退默认值、用户属性字段映射和业务回调全部由 SDK 编排 |
| Adjust 初始化与归因 | `Platform/Attribution` + 可选 `Platform/Adjust` | App Token、Production 环境、日志级别、成本数据开关、归因初始属性、首次有效归因去重、`ls_adjust_callback`、归因用户属性（`ad_group`、`campaign`、`network`、`creative`、`cost_type`、`cost_amount`、`cost_currency`）以及业务回调 |
| Adjust 业务事件 | `Platform/Attribution` | 主线通关等级到 `Complete_Level_*` Token 的映射迁入 `AttributionConfig`；Ant 只传业务事件键和关号，SDK 用 `Storage` 的持久化键去重，替代 `AdjustManager` 中的 Token 表和 `adjust_event_sent_*` |
| 旧广告收入映射 | `Tracking/Analytics/LegacyAdRevenueMapper` | `Ad_Impression_Revenue`、`Total_Ads_Revenue_001`（0.01 USD 阈值与持久化累计）和 Adjust `applovin_max_sdk` 广告收入的字段映射与去重；全屏由 SDK 展示事件驱动，Banner 由 `AdAnalytics` 显式上报原始收入，底层分别委托 `IFirebasePlatform` 与 `IAttributionPlatform` |

RemoteConfig 的具体行为：

1. `FirebaseApp` 可用后设置默认值，按配置缓存时长拉取并激活。
2. 无网络、拉取失败或超时都应用默认值，保证 `AbTestConfig` 仍能得到一套确定的实验参数；只调用一次 `OnApplied`。
3. SDK 把厂商无关的 `RemoteConfigSnapshot` 交给宿主业务回调 `AbTestConfig.ApplyRemoteValues(...)`。
4. 按 `RemoteConfigConfig.Fields` 把生效值写成用户属性；AB 分组归一化后的最终值由配置中的解析/归一化规则统一提供，避免 Ant 再直接调用 `FirebaseAnalytics.SetUserProperty`。

归因与收入映射的具体行为：

- 归因回调只处理本进程第一次非空归因，保持旧 `WalletService.IsAdjustCallback` 的语义；初始属性在 Firebase 就绪时写入默认值（`campaign`、`ad_group`、`network`、`creative`、`cost_amount` 为 `"null"`，`cost_type`、`cost_currency` 为空字符串），有效回调到达后再覆盖。
- 全屏展示由 SDK 自己的七点位发送标准 `ad_impression`；`LegacyAdRevenueConfig` 只为同一笔已归属实收补发 `Ad_Impression_Revenue`、达到阈值的 `Total_Ads_Revenue_001` 和 Adjust 广告收入，不再发送第二笔 `ad_impression`。
- 旧 Banner 仍由 `BannerAdsManager` 接收 MAX 回调；在新链路下它把原始收入交给 `AdAnalytics.TrackAdRevenue(...)`，由 SDK 按旧口径发送 Banner 的 `ad_impression`、`Ad_Impression_Revenue`、`Total_Ads_Revenue_001` 与 Adjust 广告收入。两条收入入口共用同一配置和累计存储。
- `Total_Ads_Revenue_001` 累计达到 0.01 USD 才发送，发送后同时清空内存值与持久化累计值，避免旧实现只改 `PlayerPrefs` 导致同一进程后续累计重复计入。此项在第三阶段 BQ 对账时专项核验。

### 5.3 `AdAnalytics` 门面与 Ant 迁移清单

Ant 只通过 `LSFramework.Ads.Tracking.Analytics.AdAnalytics` 发送游戏事件、用户属性、归因事件和原始广告收入。门面统一处理线程切换、就绪判断和分发，不向 Ant 暴露任何 Firebase/Adjust 类型：

```csharp
AdAnalytics.LogEvent("ls_enter_page", parameters);
AdAnalytics.SetUserProperty("coins", value);
AdAnalytics.SetUserProperties(attributes);
AdAnalytics.TrackAttributionEvent("main_level_complete", clearedLevel);
AdAnalytics.TrackAdRevenue(revenue);
```

迁移对应关系如下：

| Ant 现有入口 | 新链路处理 | 迁移后 Ant 保留的职责 |
| --- | --- | --- |
| `MsgLogger.LogEvent()`、`MsgLogger.SetUserProperty()` | 改调 `AdAnalytics`，不再检查 `FireBaseManager.IsReady`，不再使用 `Task.Run` 调 Firebase | 业务事件名、参数字典和上下文字段拼装 |
| `MsgLogger.PopupSession.ProfileEdit` 的 `avatar`、`avatar_frame` 写入 | 改调 `AdAnalytics.SetUserProperty` | 头像业务值读取 |
| `GameSettings.PushAnalyticsUserProperties()`、`AntLocalization.PushLanguageUserProperty()` | 改为 `FirebaseConfig.InitialUserProperties` 的取值来源；运行中变化改调 `AdAnalytics.SetUserProperty` | 提供当前设置/语言值，不判断 Firebase 就绪 |
| `FireBaseManager.InitSDK()`、内部 `RemoteConfig` 类 | 删除新链路调用；由 `Platform/Firebase` 执行 | 只提供默认值、字段映射与 `ApplyRemoteValues` 业务回调 |
| `FireBaseManager.SendFirebaseMaxSDKAdRevenuePaidEvent()` | 删除新链路调用；由 SDK 收入映射执行 | 提供配置与必要的历史累计键名 |
| `AdjustCallback.Start()` | 删除；由 SDK 可选 Adjust 适配器初始化一次 | 只提供 Token、环境、成本开关等配置值 |
| `AdjustCallback.AttributionChangedDelegate()` | SDK 执行去重、事件与属性写入，再把 `AttributionInfo` 交给业务回调 | 更新 `WalletService.IsAdjustCallback`、`MsgLogger` 等业务状态 |
| `AdjustManager.SendAdjustRevenue()` | 删除；由 SDK 统一广告收入映射执行 | 无 |
| `AdjustManager.TrackMainLevelComplete()`、`SendAdjustEvent()` | 改调 `AdAnalytics.TrackAttributionEvent(...)`，Token 与去重键在 `AttributionConfig` | 只传业务事件语义与关号 |
| 未启用的 `ProjectAnalyticsService`、`SdkServiceInstaller`、`MaxAdService` | 保持禁用或删除 | 无，禁止重新启用造成双初始化 |

新链路下，`FireBaseManager`、`AdjustCallback`、`AdjustManager` 不再作为运行时依赖；可在开发对照分支暂时保留旧实现，但不能被 `AdsManager` 链路创建或调用。代码评审要求新链路相关文件搜索不到 `FirebaseAnalytics.`、`FirebaseRemoteConfig.`、`Crashlytics.`、`FirebaseApp.`、`Adjust.`、`AdjustSdk.` 直接调用。

### 5.4 新旧链路的阶段口径

新链路 QA 模式下：

- SDK 默认绑定 `FirebaseEventSink`，按七点位映射发送；QA 改绑本地接收器，并注入假 Firebase、假归因平台或禁用远程初始化，不实际发送线上事件。
- `InterstitialAdsManager`、`RewardedAdsManager` 不再创建，不再触发全屏的旧 Firebase/Adjust 收入回调；全屏七点位、`Ad_Impression_Revenue`、`Total_Ads_Revenue_001` 和 Adjust 广告收入由新 SDK 各上报一次。
- `BannerAdsManager` 仍保留，但新链路下只复用 MAX、只接收 Banner 事件，收入经 `AdAnalytics` 统一映射；不与 SDK 全屏库存冲突。
- `ls_ad_click`、`ls_ad_hidden` 暂不由新链路发送，第三阶段通过 `Tracking.OnShowEvent` 接入；这是阶段边界，不作为第二阶段回归失败。
- `level_start`、`level_end`、`ls_reward_ad`、`ls_continue_level` 等游戏业务事件保持原义与参数，改为经 `AdAnalytics` 输出，不在本阶段改写数据口径。
- 第三阶段重点做 BQ 对账、全链路收入去重验证、Taichi 迁移确认以及点击/关闭接入，不再承担“首次把 Firebase/Adjust 接入 SDK”的职责。
- 旧链路的业务事件、Adjust、Taichi 行为保持不变，避免在尚未完成去重验收前影响正式版本。选择 `LegacyMax` 时仍由旧 `FireBaseManager`、`ApplovinSDKManager` 和 `AdjustCallback` 负责初始化，不调用 `AdsManager.Init`；两条链路不可在同一进程混用。

## 6. 13.9.11 对局上下文与特征

### 6.1 `AdShowContext` 统一来源

新增 `AdGameContextProvider`，把当前对局身份从 `MsgLogger` 和 `GameSession` 的分散状态收拢成一份快照，并让旧 `level_start`、`level_end` 使用同一个 `UnitId`。

| 字段 | 来源与规则 | 无活跃对局时 |
| --- | --- | --- |
| `LevelId` | 开局时固定。主线使用进度关号字符串；每日挑战沿用 `MM-dd` 形式，保留前导零 | `null` |
| `UnitId` | 每次真正开局、主动重开、失败重开或进入下一关时生成新值；同一局复活沿用原值 | `null` |
| `Flag` | 主线 `normal`，每日挑战 `daily` | `null` |
| `RewardType` | 只在单次激励请求传入，不写入默认上下文；沿用现有小写值 | 仍按本次奖励填写 |

生命周期约束：

1. `LoadAsync`、`LoadDailyAsync`、`ContinueToNextLevelAsync` 和重开路径在开始新局时生成新 `UnitId` 并更新上下文。
2. 复活只继续当前局，不调用开始新局逻辑，因此 `UnitId` 和 `LevelId` 不变。
3. 通关后 `GameSession.ReportWin()` 会推进 `CurrentLevel`，但结算页的 `GameWin`、`Double_Coin` 必须使用开局快照，不能重新读取下一关号。
4. 失败页、`FreeReviveView` 和暂停重开在结算前仍属于当前局，使用当前局快照；点击重开后的新局由 `StartLevel` 生成新快照。
5. 离开对局进入大厅或每日页时清空默认上下文；每日奖励和每日挑战解锁属于无活跃对局，不能拿上一局残留的 `UnitId` 误归因。
6. 适配层在每次调用 `TryShow*` 时显式传入上下文快照，不只依赖 `AdsManager.UpdateGameContext()` 的全局状态。

`UnitId` 当前规则是“Unix 秒加 4 位随机大写字母”，同一秒内重复开局存在极小碰撞概率。建议把生成逻辑迁到 `AdGameContextProvider`，沿用现有格式以保持埋点兼容；训练端只把 `unit_id` 当不透明字符串，不解析其格式。

### 6.2 宿主 8 项 `AdModelContext`

| SDK 字段 | Ant 来源 | 边界与缺失规则 |
| --- | --- | --- |
| `Country` | SDK 的 MAX 环境快照中的 `CountryCode`，初始化成功后缓存 | SDK 统一规范为大写地区码；空值或未知用 `UNKNOWN`，不用系统区域或 RemoteConfig 猜测 |
| `DeviceBrand` | Android `Build.MANUFACTURER`；iOS 固定 `apple` | 建议去空格后小写，对齐 GA4 `device.mobile_brand_name`；编辑器或取不到时用 `UNKNOWN`，不用 `SystemInfo.deviceModel` 冒充品牌 |
| `OsVersion` | Android `Build.VERSION.RELEASE`；iOS 系统版本字符串 | 只保留主版本数字，例如 `14`、`18`；取不到时用 `UNKNOWN`。不能直接传 `Android OS 14 / API-34` 给 SDK，因为当前模型投影只按 `.` 截断 |
| `Language` | `Application.systemLanguage` 映射到小写 ISO 639-1 代码，例如 `en`、`zh`、`ja` | 不能用玩家手动选择的游戏 UI 语言代替系统语言；映射失败用 `UNKNOWN` |
| `InstallDays` | 首次打开或迁移得到的 UTC 安装日 | 距安装日的完整 UTC 天数，首日 `0`；没有可信安装日的升级用户为空 |
| `ActiveDays7D` | 最近 7 个 UTC 日的活跃日台账 | 今天及前 6 天中有前台参与或关卡活动的天数，`0` 到 `7`；覆盖不足时为空 |
| `SessionSeconds` | 进程级前景单调时钟累计 | 冷启动开始，应用进入后台或触发系统暂停时暂停，回前台继续；切换关卡、重开和普通应用内广告不重置，杀进程重启后从 `0` 重新累计 |
| `TodayPlayTime` | 当日最终 `level_end.play_time` 台账 | 按 UTC 日、按 `unit_id` 去重后的秒数，`floor(有效毫秒值 / 1000)`；当日没有已结束对局时真实零为 `0`，覆盖不足时为空 |

说明：

- `AdModelContext` 是 SDK 每轮推理前读取一次的宿主输入，SDK 再补广告格式和 10 项同格式历史，组成 19 项候选。
- 双端启用通用插屏梯度后，SDK 会在每轮推理前读取这 8 项宿主输入，并加载内置 `ecpm-v1` 模型。当前模型的入选特征为地区、格式及 7 项同格式历史共 9 项，尚未使用 `ActiveDays7D`、`TodayPlayTime` 等游戏内序列特征；它们仍会原样进入决策快照，供后续模型训练和升级使用。因此本阶段必须把口径做对，但不能仅凭当前模型未使用就填造数据。
- 字符串类别未知值用 `UNKNOWN`，数值或时长未知用 `null`，真实零值保留，不用 `0` 代替未知。
- 数值为空进入模型时走模型的缺失值分支，不会被自动当成 `0`；当前训练配置 `nan_mode: Min` 会在每个分裂节点记录缺失值应走的方向。若宿主把未知写成 `0`，模型就会把它当成真实观测。
- 历史训练按 GA `ga_session_id` 近似会话，客户端无法直接取得同一个 ID。本方案先用进程前景时长作为可复现口径，不额外模拟 GA 的无活动切会话规则；正式启用该特征前需确认这一差异。
- 模型是离线训练的固定版本 `ecpm-v1`，不会在设备上在线更新；“根据积累的数据进行选档”指每轮用本机同格式历史（`ecpm_lag_1` 至 `ecpm_lag_3`、`ecpm_mean_3`、`ecpm_mean_10`、`ecpm_std_10`、`history_ad_count`）做推理。新装用户前几次展示没有足够历史时按 Base 或末价兜底，随着展示与结算记录积累再逐步预测到档位。

**既定规则：老用户覆盖不足时，`ActiveDays7D` 和升级当天 `TodayPlayTime` 返回 `null`。** 这是推理输入的数据不完整，不是推理失败。宿主在每轮推理前通过 `AdModelContext` 上报特征，老用户升级前没有 7 日活跃和当日游玩台账，升级后的第一个 7 日窗口和升级当天只能观测到一部分。如果此时填 `0` 或只填已观测的部分，会把真实的高活跃玩家错写成低活跃或零时长；因此用 `null` 表示“未知”。SDK 的 `AdModelContext` 已把 `ActiveDays7D` 和 `TodayPlayTime` 定义为可空字段，并在归一化时保留合法的 `0`、把负数等非法值转为 `null`；空值进入模型后按缺失分支处理，不会自动变成 `0`。当前内置 `ecpm-v1` 实际只入选了地区、格式和 7 项同格式历史共 9 项，所以这两项为 `null` 不会改变本阶段预测结果；它们仍会写入 `ls_ad_snapshot`，目的是给后续模型保留真实口径。真正会导致推理失败的是模型加载失败、输入结构错误或回调异常，与这里的特征缺失是两回事。

### 6.3 本地台账与迁移规则

建议新建版本化本地台账 `Version=1`，至少包含以下字段。台账建议保存在 `Application.persistentDataPath` 下的版本化 JSON 文件，采用临时文件写完后替换的原子写方式；它独立于远程采集，`Tracking.CanSend=false` 或 Firebase/Adjust 未就绪时仍然记录和保存：

- `InstallDayUtc`：首次触达的 UTC 日期，格式 `yyyyMMdd`。
- `LedgerStartDayUtc`：本地台账开始可靠覆盖的 UTC 日期。
- `ActiveDaysUtc`：最近 7 个有活动的 UTC 日期集合，超出窗口即裁剪。
- `PlayDayUtc`：当前游玩时长所属 UTC 日。
- `PlayMsByUnit`：当前 UTC 日各 `unit_id` 的最新有效 `play_time` 毫秒值；当日总时长是各值之和。

计算与更新：

1. **安装日**：优先读取新台账；缺失时迁移旧 `ab_install_day`。新装且没有旧进度的用户写入当天并返回 `0`；有旧进度但没有有效 `ab_install_day` 的用户不能伪造为今天安装，保留空值并开始建立台账。建议让 `AbTestConfig` 的安装日读写也复用该来源，避免启动顺序不同导致旧代码先写入当天。
2. **7 日活跃**：应用进入可交互前台、开始关卡或恢复游戏时标记当天一次，不需要每帧写入。新装用户从安装日开始，安装前不存在活动的日期不计为缺失；升级用户从台账建立日开始，在覆盖不足 7 天时 `ActiveDays7D` 返回空。
3. **会话时长**：使用单调时钟分段累计前景时间，不依赖 `DateTime.UtcNow` 差值；读取特征时只计算当前累计值，不修改状态。
4. **当日游玩时长**：在所有实际产生 `level_end` 的路径统一记录最终 `play_time`。复活后再次结算同一 `unit_id` 时，用新值替换该 `unit_id` 的旧值，只补差额，不累加两次。跨 UTC 日时切换到新的一天。记录动作独立于远程采集，不能用 Firebase/Adjust 就绪状态或 `CanSend` 阻断本地特征台账。
5. **时钟异常与损坏**：设备时间回拨时不做负天数或突然清空，记录告警并保留已有覆盖标记；台账损坏时记录告警、以当天为新覆盖起点，未覆盖字段返回空。

对老用户的固定规则：

- 升级当天若无法知道当天早些时候的游玩时长，`TodayPlayTime` 返回空，从下一个完整 UTC 日开始返回真实值或 `0`。
- 升级后未覆盖完整 7 天窗口时，`ActiveDays7D` 返回空；达到完整覆盖后再返回值。
- 不返回“已观测部分”，因为那会系统性低估活跃和游玩时长；模型和 SDK 已能处理缺失值，现有模型未使用这两项，后续模型也可直接使用缺失分支。
- 这条规则只影响老用户升级后的过渡窗口和升级当天，不影响新装用户从首日开始的准确值，也不改变当前模型的其他输入。

举例说明：一个老玩家已连续活跃 20 天，今天 15:00 升级新版本，升级前今天已玩了 2 小时，升级后又玩了 5 分钟。

- 新台账从 15:00 才开始，今天只观测到 1 个活跃日；如果返回 `1`，模型会误以为他是低频玩家，而真实 `ActiveDays7D` 应为 7。
- 今天的 `level_end` 台账只记录到升级后的 5 分钟；如果返回 `300` 秒，真实 `TodayPlayTime` 可能已是 7500 秒，数据会被系统性低估。
- 因此升级后第一个 7 日窗口内 `ActiveDays7D` 返回 `null`，升级当天 `TodayPlayTime` 返回 `null`；等功能上线满 7 天、或跨到下一个完整 UTC 日后，再分别在快照中写真实计数或真实零值。`InstallDays` 可从旧 `ab_install_day` 迁移，`SessionSeconds` 从本次进程启动重新累计，这两项不需要等待 7 天。

### 6.4 读取与验证方式

- 固定设备信息在启动时只读一次并缓存，台账在内存中维护，`AdModelContextProvider.Read()` 不访问场景、不发事件、不产生文件写入副作用。
- Ant 自己的特征单元测试覆盖 8 项口径；AdsManager 现有离线用例已覆盖 `ModelContext -> PredictionInput.ModelInput -> ls_ad_snapshot` 的 SDK 读取和投影，不因接入 Ant 改动公开接口。
- 验证 `ActiveDays7D=null`、`TodayPlayTime=null` 与真实 `0` 在归一化、快照和模型输入中保持不同，离线模型用例覆盖数值特征的缺失分支。
- 联合验收时，自动测试使用假梯度、固定自定义 `Model` 委托和本地 `Sink` 检查双端配置、首装无历史兜底、历史积累后选档、缺失值分支与最终单元选择；真实静态梯度配置另做配置完整性校验，不在自动化测试中发真实广告请求。不得为了测试方便把假单元带进正式配置。

### 6.5 `reward_type` 映射

统一映射一次，页面不再分别拼字符串：

| Ant 奖励类型 | `reward_type` |
| --- | --- |
| `Revive` | `revive` |
| `Speed` | `speed` |
| `Coin` | `coin` |
| `Slot` | `slot` |
| `ExtraSlot` | `extraslot` |
| `Shuffle` | `shuffle` |
| `PickUp` | `pickup` |
| `Magic` | `magic` |

旧 `MsgLogger` 通过 `type.ToString().ToLower()` 生成字段，因此 `ExtraSlot` 的实际值是 `extraslot`，不是 `extra_slot`；`extra_slot` 出现在 `BoosterType` 的 `ls_take_booster` 中，属于另一个字段。第二阶段保持旧 `reward_type` 值 `extraslot`，不擅自加下划线，第三阶段再由数据侧决定是否统一。

`Daily_Challenge_Unlock` 当前旧代码使用 `MsgLogger.RewardType.Coin` 且数量为 0，实际业务是解锁历史日期。为保持第二阶段口径连续，建议暂时继续发送 `coin`，第三阶段再与数据分析确认是否迁移为新值。

## 7. 13.9.12 全屏统一接入

### 7.1 适配层与后端接口

页面只依赖 `AntAdsService`，不直接访问 MAX、`AdsManager` 或旧全屏管理器。后端在启动时固定为以下之一：

- `LegacyMaxBackend`：调用现有 `InterstitialAdsManager`、`RewardedAdsManager`，保持旧链路行为，只用于逐页迁移对照和开发期回退；它只在启动开关选择 `LegacyMax` 时使用，依赖旧 MAX/Firebase/Adjust 初始化链路，不能和 `AdsManager.Init` 同进程混用，也不用于最终上线配置。
- `AdsManagerBackend`：调用新 `AdsManager`，是 QA 验收和上线目标后端；它使用 SDK 已统一初始化的 MAX、MaxSdkLifecycle 持有的环境信息、Android/iOS 各自的插屏梯度配置和统一展示会话，激励仍使用各自 Base 单元。全屏收益由 SDK 统一映射，页面不直接上报。

建议适配方法语义如下：

```csharp
bool IsInterstitialReady { get; }
bool IsRewardedReady { get; }

void ShowInterstitial(AdInterstitialRequest request, Action onClosed);
void ShowRewarded(AdRewardedRequest request, Action<SdkAdShowResult> onResult);
```

其中：

- `AdInterstitialRequest` 包含 `placement`、可选叶子合上标记和是否属于当前对局。
- `AdRewardedRequest` 包含 `placement`、明确的 `rewardType` 和是否属于当前对局。
- 适配层从 `AdGameContextProvider` 取当前快照，或对无对局的每日页面显式传空上下文；不要为 `rewardType` 设置全局可变字段。
- 示例中的 `SdkAdShowResult` 是 `LSFramework.Ads.Flow.Show.AdShowResult` 的类型别名，用来与 `GameKit.Services.AdShowResult` 区分。后者多出的 `Skipped` 只用于旧服务接口，不能混入新三态逻辑。

### 7.2 插屏流程

1. 页面先判断业务资格，例如 `HasRemoveAD()`、AB 插屏开关、关卡进度是否大于 `0.01`。业务明确不选插屏时不调用适配层，也不向 SDK 记一次机会。
2. 业务选中机会后进入适配层。适配层先处理保留的全局插屏间隔策略，再调用后端。
3. 新后端先调用 `AdsManager.IsInterstitialReady()`，它只用于决定是否播放提示：
   - 返回 `true` 时，按旧体验展示 `ADSTimeView`；`GameWin` 同时在提示层下方开始叶子合上，等待 `0.7` 秒实时时间，再隐藏提示并提起叶子覆盖层。
   - 返回 `false` 时，不播放 `ADSTimeView`，直接提交 `TryShowInterstitial`。这样 SDK 仍能记录这次业务机会被 `NoInventory` 或启动中拦截，而不是漏记。
4. 调用 `AdsManager.TryShowInterstitial(placement, onClose, context)`。回调可能同步到达，适配层必须用 `try/finally` 保证回调一次且清理临时状态。
5. 无论正常关闭、无库存、全屏忙还是展示失败，`onClose` 都按页面约定继续后续流程，例如继续重试或执行结算返回。返回值不当作成功标志。

保留原有 `120` 秒间隔时需要注意：旧代码的 `lastShowTime` 同时受激励结束影响。第二阶段建议先保持“任意全屏展示后 120 秒内不再出插屏”的现状，迁移期继续共享原时间字段，避免开发期旧后端与 QA 新后端解释不同；是否改成只看插屏单独确认。

### 7.3 激励流程

1. 页面在调用前设置忙碌标记或禁用按钮，再传 `placement`、`rewardType` 和上下文；不能等 `Show` 返回后才加锁。
2. 适配层直接调用 `AdsManager.TryShowRewarded(...)`。隐藏后下一帧补奖、重复奖励通知、展示失败、全屏互斥和只交付一次最终结果都由 SDK 处理，Ant 不复制这些状态机。
3. 回调结果严格对应业务：

| 结果 | 业务动作 |
| --- | --- |
| `Rewarded` | 只在此时发奖、解锁、复活、刷新资源或进入下一流程；结算页每日局仍按原逻辑不发金币 |
| `Dismissed` | 不发奖，恢复按钮和忙碌标记，按各页面原逻辑留在当前页 |
| `Failed` | 不发奖，恢复按钮和忙碌标记，按原页面习惯提示广告未就绪或直接返回 |

4. `TryShowRewarded` 返回 `false` 只说明平台没有正常发起展示，页面不得据此重复调用回调或自行发奖。发奖和恢复统一等 `onResult`。
5. 生产新链路中，SDK 未初始化、格式停用或单元缺失都走 `Failed`。旧代码在管理器为空时自动发奖的开发分支不能带入新链路；需要自动成功时使用测试专用的假后端。

### 7.4 互斥、异常与状态收尾

- 全屏展示与等待补奖期间的互斥权完全交给 SDK；适配层不复制这套状态机，以免 SDK 等待下一帧补奖期间状态不一致。页面层的按钮锁只防重复点击，不用于判断 SDK 是否可展示。
- 新链路在播放 `ADSTimeView` 的 `0.7` 秒里还没有把展示交给 SDK，但用户已经看到全屏提示。适配层需要一个只覆盖这段提示期的短时意图闸门，进入提示前占用，提交 `TryShowInterstitial` 后立即释放，由 SDK 接管后续展示与补奖互斥；提示期间到达的其他全屏请求直接按失败或关闭回调一次，避免第二个广告盖到提示层上。
- 回调允许同步执行。页面必须在调用前完成锁定，并在回调所有分支中恢复；需要跨帧等待的流程不能依赖“调用返回后再执行”。
- 每次展示进入一个统一的展示作用域。`MsgLogger.BeginAdPlacement()`、`MsgLogger.BeginRewardAd()` 和对应结束清理收拢到适配层成对调用，页面不再自行配对；进入时暂停 `LevelPlayTimer`，在终态回调 `finally` 中恢复并清理旧 `PendingAdPlacement`、`PendingRewardType` 等状态。这样成功回调里调用 `MsgLogger.RewardAd()` 再次写入挂起状态时，也会在外层 `finally` 被统一收尾，不出现中途关闭分支漏清理。
- 回调本身抛出异常时，适配层仍应执行内部清理并记录错误，不能让忙碌标记和计时器永久卡住。
- 旧链路的 `RewardedAdsManager` 自己已有隐藏后一帧补奖；`LegacyMaxBackend` 只做结果映射，不重复增加延迟或重发奖励。

## 8. 13.9.13 业务页面迁移

### 8.1 插屏 4 处

| 页面与入口 | 版位 | 对局上下文 | 原有前置与回调要点 |
| --- | --- | --- | --- |
| `SettlementView.OnClaimReward` | `GameWin` | 已完成关卡的主线关号或每日 `MM-dd`、该局 `UnitId`、对应 `Flag` | 去广告、AB `ShouldShowInterstitialAfterClear`（沿用原参数 `_isDaily ? GameSession.CurrentLevel : _clearedLevel`）；开启 `leafCoverBehindAdsTime`；回调清除展示状态并 `Return()` 一次。不能用已推进的 `CurrentLevel` 代替已完成关号 |
| `PauseView.RetryWithInterstitial` | `Restart_Active` | 当前局快照 | 去广告、`ProgressPercent > 0.01`、AB `ShouldShowInterstitialAfterClear`；先调用 `TryEndLevelOnRestart()`，插屏结束后 `RetryAsync()`，所有分支释放 `_busy` |
| `LoseView.StartRetryFlow` | `Restart_Passive` | 当前失败局快照 | 去广告、`ProgressPercent > 0.01`、AB `ShouldShowInterstitialOnDeathRetry`；结束后关闭面板、记录点击并重载；失败或跳过也要进入原流程 |
| `FreeReviveView.OnClickRetry` | `Restart_Passive` | 当前失败局快照 | 条件同上；结束后执行原 `RetryAsync(reportClick)`，不复活、不发奖 |

### 8.2 激励 9 处

| 页面与入口 | 版位 | `reward_type` | 对局上下文 | 原有前置与回调要点 |
| --- | --- | --- | --- | --- |
| `LoseView.OnClickReviveAd` | `Revive` | `revive` | 当前失败局快照 | 仅 `Rewarded` 记录奖励、上报继续关卡、执行 `DoRevive()`；`Dismissed` 和 `Failed` 恢复 `_busy`，失败时提示 |
| `InGameHud.OnClickAdSpeed` | `AdSpeed` | `speed` | 当前局快照 | 仅 `Rewarded` 调用 `GrantAdReward()`、恢复倍速并刷新入口；三态都复位 `_adSpeedBusy`，失败提示 |
| `SpeedUpView.OnClickAd` | `SpeedUp` | `speed` | 当前局快照 | 仅 `Rewarded` 记录奖励、授予加速并关闭弹窗；`Dismissed`、`Failed` 复位 `_busy`，失败提示；免费领取分支不变 |
| `SettlementView.OnClaimRewardWithAD` | `Double_Coin` | `coin` | 已完成关卡快照 | 增加调用中忙碌标记；仅 `Rewarded` 补发差额金币并 `Return()`，每日局不补金币但仍返回；`Dismissed` 留在结算页可再次点击；`Failed` 提示并返回 |
| `AddBoosterView.OnClickAd` | `Booster` | 按道具映射为 `slot`、`shuffle`、`pickup` 或 `magic` | 当前局快照 | 仅 `Rewarded` 记录奖励、上报点击并 `GrantWithFly`；`Dismissed`、`Failed` 复位 `_busy`，失败提示 |
| `DailyRewardView.OnClickTopAd` | `Daily_Rewards_top_ad` | 按实际奖励映射 | 无活跃对局，传空上下文 | 仅 `Rewarded` 再次校验 `TryClaimTopAd()` 后发放；关闭和失败均复位忙碌并刷新按钮，失败提示 |
| `DailyRewardView.OnClickAd(index)` | `Daily_Rewards_{index}` | 按实际奖励映射 | 无活跃对局，传空上下文 | 仅 `Rewarded` 走 `CompleteAdClaim()`，内部再次 `TryClaimAd(index)` 保证幂等；关闭和失败复位忙碌，失败提示 |
| `DailyChallengeView.StartUnlockAdThenPlay` | `Daily_Challenge_Unlock` | 暂沿用 `coin` | 无活跃对局，传空上下文 | 仅 `Rewarded` 再次调用 `TryUnlockDayByAd()`，成功后启动每日挑战；失败和关闭复位 `_busy` 并刷新按钮，失败提示。成功后才创建每日局上下文 |
| `FreeSlotOffer.TryClaimViaRewardedAd` | `Booster` | `extraslot` | 当前局快照 | 仅 `Rewarded` 走 `FinishRewardedClaim()`，再由 `ClaimNow()` 校验并发放扩展槽；关闭和失败复位 `_busy`，失败提示 |

### 8.3 统一修改规则

- 13 个调用点全部改为依赖 `AntAdsService`，页面不再判断 `rewardAdsManager == null` 或 `interstitialAdsManager == null`。
- 页面不再调用 `MsgLogger.BeginAdPlacement()`、`MsgLogger.BeginRewardAd()` 和对应 End 清理来驱动计时；这些改为适配层统一管理，页面保留成功后的 `MsgLogger.RewardAd()` 等业务事件。
- 现有业务前置条件、AB 判断、去广告判断、奖励金额计算和页面跳转顺序保持不变，只收拢重复的资格查询，不顺手改变运营策略。
- `DailyRewardService.TryClaim*`、`DailyChallengeService.TryUnlockDayByAd`、`FreeSlotOffer.ClaimNow()` 等二次校验保留在成功分支内，防止回调期间外部状态变化造成重复领取。
- `SettlementView` 的 `GameWin` 叶子合上与展开时序保留；`ADSTimeView` 和叶子层的前后顺序由插屏适配流程统一控制。
- 所有激励页的三个结果分支都要显式写清，不允许只处理成功分支后把其余情况留给旧管理器的“默认失败”或空回调。
- 移除生产新链路的自动发奖兜底：`SpeedUpView`、`AddBoosterView`、`FreeSlotOffer`、`InGameHud`、`LoseView` 中旧的管理器为空即发奖逻辑只允许保留在显式测试后端或旧链路兼容分支。

### 8.4 建议实施顺序

1. **先改 SDK 平台与配置层**：增加 `FirebaseConfig`、`RemoteConfigConfig`、`AttributionConfig`、`LegacyAdRevenueConfig` 与厂商无关的回调模型；拆出 `Platform/Max/MaxSdkLifecycle`；实现 `Platform/Firebase`、`Platform/Attribution`、可选 `Platform/Adjust`、`Storage` 键值存储、`Tracking/Analytics/AdAnalytics` 门面；移除 `AdsConfig.UseUsInterstitialExperiment()`，补齐 Firebase/Adjust 的 UPM、程序集与可选编译配置。此步先让 SDK 离线用例全绿，不让 Ant 反向驱动核心结构。
2. **再接 Ant 宿主配置与数据层**：实现 `AntAdHostBootstrap`、`AntAdConfigSource`、`AdGameContextProvider`、`AdModelContextProvider`、`AdEngagementStore`，把双端插屏单元/分界、Firebase 默认值与字段、Adjust Token 与回调统一放进配置源；用回调更新 `AbTestConfig`、`WalletService`、`MsgLogger`，不在 Ant 保留 Firebase/Adjust 初始化或直连写入。
3. **迁移页面与双后端**：引入 `AntAdsService`、`LegacyMaxBackend` 和 `AdsManagerBackend`，逐页迁移 13 个调用点；开发期 `LegacyMax` 用于旧行为对照，`AdsManager` 使用 SDK 的双端通用插屏梯度与激励 Base。
4. **完成自动验证与编译**：用假后端、模拟平台、假 Firebase/Adjust、可控时钟和本地接收器覆盖初始化、RemoteConfig、归因、收入映射、上下文、缺失值、双端梯度选档与上探、同步回调和互斥；分别执行 AdsManager 的 Release 构建、离线测试、Unity Android/iOS 条件编译，以及 Ant 在 Unity `6000.3.30f1` 的编译和 ReSharper 零警告检查。
5. **切上线配置并进入后续阶段**：13.9.13 验收后把启动配置切到 `AdsManager`，启用 Android/iOS 插屏梯度与已确认的上探地区；第三阶段做 BQ/收入对账与点击、关闭接入，第四阶段做广告策略远程配置、美国 Android 首批放量与隔离真机验收。不把旧全屏、只有 Android 梯度或开发期 `LegacyMax` 留作正式发布状态。

## 9. 任务拆解与验收

### 9.1 对应 13.9.9–13.9.13

| 任务 | 主要产出 | 完成判定 |
| --- | --- | --- |
| 13.9.9 初始化 | SDK 的 `AdSdkRuntime`、`MaxSdkLifecycle`、`FirebaseBootstrap`、`AttributionBootstrap`、可选 `Platform/Adjust`、配置 DTO 与状态回调；双端插屏单元/分界配置；移除 `UseUsInterstitialExperiment()`；旧 Banner 单独衔接；启动期链路开关 | MAX、Firebase、归因各初始化一次且默认互不阻塞；已有 MAX 时不重复初始化并能取回 `CountryCode`、地理区域和 ATT 状态；Crashlytics、首次版本、用户属性、RemoteConfig 均由 SDK 完成；Android 与 iOS 各自梯度配置通过校验；新链路不创建旧全屏；激励保持 Base；Banner 在 MAX 就绪后正常创建 |
| 13.9.10 采集与归因 | 初始化成功即可采集；`AdAnalytics` 统一门面；SDK 托管 Firebase/RemoteConfig/Adjust 配置与事件、属性、收入映射；移除 Ant 新链路直连；QA 本地出口 | 不新增分析同意或全局停采；未就绪事件丢弃不补发，就绪后正常发送；RemoteConfig 成功/失败都应用一次并回写属性；Adjust 归因事件、业务事件去重和广告收入各上报一次；全屏与 Banner 旧收入映射保留且不重复；Ant 新链路无 Firebase/Adjust 直连 |
| 13.9.11 对局与特征 | `AdGameContextProvider`、`AdModelContextProvider`、版本化台账、奖励类型映射 | 8 项特征口径与文档一致；结算和每日页面上下文正确；跨 UTC 日、复活重算、升级覆盖不足时 `ActiveDays7D=null`、升级当天 `TodayPlayTime=null` 可验证且不写成 0；快照原样保留空值，模型走缺失分支 |
| 13.9.12 全屏接入 | `AntAdsService`、旧/新后端、内置 `ecpm-v1` 模型、Android/iOS 通用插屏梯度与上探接入、插屏提示与叶子转场、激励三态回调、统一计时清理 | Android 与 iOS 各自按配置执行模型预测档、退档和 Base 兜底，上探按显式开关、国家确认与频控执行；激励保持 Base；同步/异步回调只交付一次；`Rewarded` 才发奖；全屏互斥和失败路径无卡死 |
| 13.9.13 业务回调 | 4 处插屏和 9 处激励迁移、逐页忙碌与幂等处理、QA 验收记录、上线配置切换 | 13 处版位、奖励类型、上下文和回调全部符合下表；开发期 `LegacyMax` 对照无回归；上线配置为 `AdsManager` 且启用双端插屏梯度，不保留旧全屏或双链路并行 |

### 9.2 自动化验收矩阵

所有自动测试使用假后端、模拟平台或本地接收器，不发送真实 MAX 请求，不发送 Firebase 或 Adjust 远程事件。

| 范围 | 必测场景 | 预期 |
| --- | --- | --- |
| 初始化生命周期 | 重复启动、MAX 未初始化/已初始化/失败/超时、Firebase 成功/失败/超时/迟到成功、归因成功/抛错/缺配置/可选模块缺失、`Init` 失败、场景重载；每个平台只允许一次调用 | MAX、Firebase、归因默认各自独立启动，状态互不阻塞；重复调用幂等，不重复订阅 MAX 或重复初始化任何平台；已初始化 MAX 时不调用 `InitializeSdk()`，能通过 `GetSdkConfiguration()` 取回国家码等环境；迟到成功只更新状态不补发；任一平台失败不阻断广告；新链路不创建旧全屏、不回退旧链路 |
| Firebase 托管配置 | Crashlytics、首次版本已有/首次写入、初始用户属性、RemoteConfig 成功/缓存/无网络/失败/超时、字段归一化与属性映射、业务回调 | `CheckAndFixDependenciesAsync()` 只一次；`FirebaseReady` 之后自动采集可用；首次版本跨重启只写一次；初始属性包含设置、语言与归因默认值；RemoteConfig 无论成功或降级都只调用一次 `OnApplied`，业务得到确定参数且属性同步；Ant 新链路不执行任何 Firebase 初始化或写入 |
| 归因与 Adjust 适配 | Adjust 初始化一次、首次非空归因、重复归因、初始归因属性、有效归因覆盖、主线关卡 Token、重复领取、广告收入、可选适配器缺失 | 归因初始化只一次；首次非空归因发送一次 `ls_adjust_callback` 并更新业务状态，重复回调不再重复上报；归因属性初值与覆盖值正确；Token 映射来自配置且 `Storage` 去重跨重启有效；收入只上报一次；无 Adjust 模块时跳过且不抛错；Ant 不出现 `AdjustSdk` 类型 |
| 双端插屏配置 | Android 单元/分界、iOS 不同单元/分界、单元数量与分界数量不匹配、非正分界、Base 缺失、另一平台配置不串用、移除 `UseUsInterstitialExperiment()` 后迁移配置 | 两个平台分别选择自己的完整单元表与分界；SDK 核心无平台分支；数量为 N 的单元必须有 N−1 个正分界；非法配置记录错误并只用本平台 Base 兜底，验收不通过；激励只传 Base |
| 插屏梯度、上探与模型 | 首装无历史、已有历史后预测到各档、首档失败退一档、两档失败用 Base、并发上限、常规阶梯关闭/开启上探、各国家 `ConfirmAscendingFloors` 确认/未确认、连跌触发与频控 | 只有插屏有有效梯度时加载内置 `ecpm-v1` 并记录预测价与档位；无历史按规则退回；退档与 Base 兜底正确；上探必须同时满足显式开关、国家确认与频控，未确认国家不提升；Android/iOS 各自通过同一组算法验证，常规阶梯与上探分别判定 |
| 对局上下文 | 新关、重开、复活、通关推进关号、失败、回大厅、每日关、每日奖励、每日解锁 | 同局 `UnitId` 稳定，新局更换；结算取已完成关号；无对局页面上下文为空，不串上一局 |
| 8 项特征与缺失值 | 首日、UTC 跨日、7 日窗口滑动、升级覆盖不足、后台暂停与恢复、复活后二次 `level_end`、同一局多次结束、真实 `0` 与空值、Firebase/Adjust 未就绪 | 安装日首日 0；升级当天 `TodayPlayTime=null`，7 日覆盖不足时 `ActiveDays7D=null`，新装与覆盖完整后返回真实计数或真实 `0`；`null` 不改写成 0 且原样进入快照并走模型缺失分支；远程采集未就绪不影响台账；同一 `unit_id` 只补差额；读取无副作用且每轮至多读取一次 |
| 采集与收入映射 | `FirebaseReady=true/false`、迟到就绪、本地统计、七点位、`Ad_Impression_Revenue`、`Total_Ads_Revenue_001` 阈值前后与跨重启、Adjust 广告收入、全屏与 Banner 双入口、重复收入 | `FirebaseReady=false` 或 `AttributionReady=false` 时事件丢弃且不补发，本地统计仍正常；就绪后事件正常；全屏标准 `ad_impression` 只有一笔，旧收入映射不再补第二笔；Banner 旧收入经 `AdAnalytics` 只报一次；累计达到 0.01 USD 后发送并清空内存与持久化值；无默认分析同意开关，不调用停采 API |
| 插屏流程 | 有库存、无库存、提示动画期间库存失效、全屏忙、启动中、同步回调、去广告/AB 不满足 | 业务不选不记机会；业务选中但无货仍调用 `TryShow` 记录拦截；`onClose` 恰一次；每个页面均恢复忙碌和计时 |
| 激励流程 | `Rewarded`、`Dismissed`、`Failed`、先隐藏后补奖、重复通知、回调内重入、二次点击、幂等校验失败 | 只有 `Rewarded` 发奖；三态全部复位；重复点击被拒且不二次发奖；异常不遗留挂起状态；全程保持 Base 单元 |
| 链路隔离与 Banner | 新链路启动、旧链路启动、Banner 创建/展示/刷新、Banner 收入路由 | 新链路只由 SDK 初始化 MAX、Firebase 与 Adjust，旧 `FireBaseManager`/`AdjustCallback`/`ApplovinSDKManager` 不参与，无旧全屏监听与加载；旧链路不调用 `AdsManager.Init`；Banner 在两条链路上均正常且不重复初始化 MAX，新链路收入走 `AdAnalytics` |
| 页面映射 | 13 个调用点的版位、`reward_type`、上下文、成功/关闭/失败分支 | 与第 8 节表格逐项一致；结算叶子时序与每日解锁进关保持原样；失败路径不自动发奖 |
| 本地接收与隔离 | QA 本地 `FirebaseEventSink` 接收器、决策/快照/请求/加载/机会/失败/收益本地输出、事件参数映射 | 七点位参数与 `ShowContext` 一致；所有自动测试使用假平台/本地接收器，不发出任何真实 MAX 请求、Firebase 事件或 Adjust 请求 |

### 9.3 构建与证据

- **SDK 依赖清单**：根 `SDK/package.json` 当前只有 MAX 9.7.1 和 Firebase Analytics 13.4.0；但 App、RemoteConfig、Crashlytics 也是 13.4.0，均可作为标准 Firebase 依赖显式补入（`com.google.firebase.app`、`com.google.firebase.analytics`、`com.google.firebase.remote-config`、`com.google.firebase.crashlytics`）。同步更新 `SDK/README.md` 的安装说明、`Tool/AI.Scripts/Get-AdsDependencies.ps1`、发布脚本和离线 ZIP 导出清单。`SDK/Runtime/package.json` 继续作为本地源码入口不声明依赖，Ant 的 `Assets/Firebase/Plugins` 已提供全部 13.4.0 DLL。
- **Adjust 可选打包**：`Platform/Adjust` 作为 SDK 可选集成程序集或独立可选包，按 `ADJUST_SDK`/UPM 版本定义启用；核心 `AdsManager` 程序集不硬引用 `AdjustSdk.Scripts`。必须验证“有 Adjust”和“无 Adjust”两种工程都能编译，Ant 只通过 SDK 类型选择适配器，不直接出现 `AdjustSdk`。
- **程序集与条件编译**：核对 `SDK/Runtime/AdsManager.asmdef` 对 MAX 源码程序集、Firebase DLL/程序集和可选 Adjust 的程序集引用；Unity 下 Android、iOS 与编辑器条件的 `UNITY_*`/ATT 分支分别编译，离线 .NET 构建仍需可用。普通修改不改 MAX/Firebase 厂商插件本身。
- **AdsManager 验证**：执行 `dotnet build AdsManager.slnx -c Release`，再执行 `dotnet run --project Test/Ads.Tests.csproj -c Release --no-build`；Release 构建和改动处 ReSharper 零错误、零警告。新增/修改的模块职责与事件字段同步更新 [广告 SDK 代码分层](广告SDK代码分层.md) 和 [广告埋点对接](广告埋点对接.md)。
- **Ant 验证**：在 Unity `6000.3.30f1` 至少完成 Android 编辑器目标编译，并验证 iOS 编译条件；改动文件 ReSharper 零错误、零警告。Ant 的 `ADJUST_SDK`、`FIREBASE_REMOTE_CONFIG`、`FIREBASE_CRASHLYTICS` 宏与旧 Banner/旧后端对照分支保留可编译状态。
- **自动测试与证据**：为 Ant 增加可注入时钟、存储、平台就绪状态、远程配置与广告后端的测试；自动测试只使用假 Firebase/Adjust 初始化、假 MAX 与本地接收器，不依赖真实服务。保存本地接收记录、测试输出、Unity 编译结果和双端配置校验报告，作为 13.9.9–13.9.13 验收证据；真实请求、远程分析和隔离真机验证留到第四阶段 13.9.24。

## 10. 待确认事项

1. **iOS 插屏梯度清单与双端上探范围**：需要提供 iOS 插屏 Base 单元、全部梯度单元 ID 和分界。若与 Android 同为 11 个单元、9 个分界，请直接确认；若档位数不同，按实际数量配置即可。另请确认：Android 与 iOS 是否都开启主动上探，以及各自允许 `ConfirmAscendingFloors` 的国家列表。默认 Android 先沿用 `US`，iOS 未确认底价前不开启对应国家上探；美国 Android 只是首批放量，不限制 iOS 使用同一套梯度能力。
2. **三平台初始化顺序**：本方案默认 MAX、Firebase、Adjust 各自独立初始化，任一平台就绪即可提供自身能力，采集口径为对应平台初始化成功即可，互不等待。如果要求 Firebase/Adjust 必须等 MAX Consent Flow 完成后再启动，请明确指定；否则按独立初始化实施，与现网行为一致且故障隔离更好。
3. **依赖打包边界**：建议 `SDK/package.json` 显式声明 Firebase App、Analytics、RemoteConfig、Crashlytics 四个 13.4.0 依赖，作为 SDK 的标准能力；Adjust 作为 SDK 的可选平台扩展（独立可选程序集或包，安装 Adjust 才编译），Ant 新链路完全不出现 Adjust 类型。是否接受这一打包方式，还是希望 RemoteConfig/Crashlytics 也做成独立可选模块？
4. **收入映射迁移范围**：为避免 Ant 继续直连 Firebase/Adjust，本方案计划在第二阶段一并迁移全屏与 Banner 的 `Ad_Impression_Revenue`、`Total_Ads_Revenue_001` 和 Adjust 广告收入映射，并修正 `Total_Ads_Revenue_001` 达到 0.01 USD 后内存累计未清零的问题。请确认按此实施，还是第二阶段只迁初始化与业务事件、收入暂时保留旧路径。
5. **上线切换门槛**：开发期保留 `LegacyMax`/`AdsManager` 开关。13.9.13 验收通过后是否直接切上线为 `AdsManager`，第三、第四阶段只做 BQ 对账、远程配置和真机验收？如果必须等第三阶段收入对账完成才允许正式切换，请明确切换门槛。

以下小项如无异议，按现网口径保留：激励与 Banner 本阶段只走 Base；全局全屏间隔继续按旧逻辑保留 120 秒；`Daily_Challenge_Unlock` 暂沿用 `coin`；`SessionSeconds` 按进程前景时长累计，不模拟 GA 会话切分。已确认事项不再重复询问：Android/iOS 都做插屏梯度，模型与 SDK 保持通用，缺失值由模型处理并按积累数据选档，初始化成功即可采集，Firebase/Adjust 等配置与流程全部收进 SDK。
