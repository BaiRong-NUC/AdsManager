# Ant 接入新广告 SDK 第二阶段方案（13.9.9–13.9.13）

**2026-12-24，Ant `feature/ant-ads-sdk-test` 已合入 `android` 主线 `b2719eba`，版本 3.5.0（350）。** 正式游戏使用唯一的 `AdsManagerBackend`。`Life` 版位与原有 13 处入口共用全屏服务。[3.5.0 回放记录](#95-生命补给与礼包回放) · [真实平台接收与投放进度](插屏主动上探V1任务表.md#139-ant-接入与首测准备)

[接入总图](#1-从游戏到平台) · [依赖核对](#2-依赖核对) · [模块职责](#3-模块职责) · [初始化时序](#4-1399-游戏初始化) · [页面清单](#8-13913-业务页面迁移) · [验收记录](#9-验收记录)

## 1. 从游戏到平台

以玩家点击复活为例，页面把版位 `Revive` 和奖励用途 `revive` 交给 `AntAdsService`。SDK 确定实际库存、核对平台回调并释放全屏权。页面只在收到 `Rewarded` 后执行复活。收入可能早于确认或晚于关闭，由 SDK 依原库存继续结算。

```mermaid
flowchart TB
    Boot[AntAppBootstrapper] -->|Gate 开放，调用一次 Init| Entry[AdsManager]
    Config[AntAdConfigSource] -->|单元、实验、归因与收入配置| Boot
    Entry -->|注入平台和调度器| Runtime[Lifecycle]
    Runtime -->|按帧启动| Platforms["Firebase · Adjust<br/>MAX"]
    Platforms -.就绪状态和失败原因.-> Runtime
    Runtime -.发布 AdSdkState.-> Entry
    Runtime -->|MAX 就绪后第 5 帧| Ready["创建隐藏 Banner<br/>启动全屏预加载"]
    UI[Ant 页面与 HUD] -->|版位、用途或显隐请求| Host[AntAdsService]
    Host -->|对局快照和展示请求| Entry
    Entry -->|全屏展示或 Banner 显隐| Flow[Flow]
    Ready -->|首轮需求| Flow
    Flow -.关闭、激励三态或可见性.-> Entry
    Entry -.本次回调与状态.-> Host
    Host -.恢复计时、通知页面.-> UI
    Flow -->|展示事实和归属| Tracker[Tracking]
    Tracker -->|默认广告出口| Sink[Firebase 和 Adjust]
    Tracker -.点击、正常关闭.-> Msg[Ant 业务埋点]
    classDef game fill:#e0f2fe,stroke:#0369a1,color:#0c334d
    classDef sdk fill:#e7f6ec,stroke:#278451,color:#12452c
    classDef native fill:#fff2d9,stroke:#b47c1a,color:#634306
    class Boot,Config,UI,Host,Msg game
    class Entry,Runtime,Ready,Flow,Tracker sdk
    class Platforms,Sink native
```

浅蓝色为游戏，绿色为 SDK，浅橙色为平台。实线说明调用或数据输入，虚线说明结果或状态通知。图中省略了只负责转发的 `AdsManagerBackend`。完整的[选档、库存与采集图](广告SDK代码分层.md#选档库存与采集)单独说明一笔请求如何跨轮复用。

| 看到的现象 | 先查哪里 | 验证依据 |
| --- | --- | --- |
| `Init` 已返回，广告还没有就绪 | `AdsManager.State.MaxReady`、就绪后 5 帧、各格式的库存预览 | 启动受理、平台可用、具备库存是三个不同时间点 |
| 提示出现时购买了去广告 | `AntAdsService.ShowInterstitial` | 交给 SDK 前重查权益，隐藏提示并执行一次结束通知 |
| 玩家看完激励，隐藏先于奖励 | `AdShowSession` 和 MAX 适配器 | 隐藏当帧记时长，原会话等一帧再结算。提前关闭不发奖 |
| 同一版位连续播放，前一条收入晚到 | `MaxFullScreenPlatform`、`AdShowOpportunity` | 核对单元、版位、素材与渠道，按原 `ShowId`、`LoadId` 记账 |
| Banner 自己出现或遮住道具栏 | `InGameHud.ShouldShowBanner`、`BannerFlow` | 游戏管显示条件和预留高度，SDK 管当前素材、刷新及显示意图 |
| 关卡已推进，收入算在哪一局 | `LevelRunAnalytics` 和 `AdShowContext` | 取请求时的已完成关号、对局 ID 和模式，避免回调时读到下一关 |

## 2. 依赖核对

### 2.1 包与原生资源

Ant 的 `Packages/manifest.json` 从 `Packages/` 相对引用 `file:../../../../../C#/AdsManager/SDK`。唯一入口为 [SDK/package.json](../../SDK/package.json)，`SDK/Runtime` 只放运行时代码与资源。`Packages/packages-lock.json` 中根包来源为 `local`，深度为 0。依赖在导入前检查锁文件，导入后再检查实际包和程序集引用。

| 包名 | 锁定版本 | Ant 如何解析 | 用途 |
| --- | --- | --- | --- |
| `com.applovin.mediation.ads` | 9.7.1 | AppLovin registry | MAX 加载、展示、CMP 与回调 |
| `com.adjust.sdk` | 5.6.0 | OpenUPM registry | 归因、通关事件和广告收入 |
| `com.google.external-dependency-manager` | 1.2.190 | 本地 tgz | EDM4U 解析原生依赖 |
| `com.google.firebase.app` | 13.4.0 | 本地 tgz | 检查并修复 Firebase 依赖 |
| `com.google.firebase.analytics` | 13.4.0 | 本地 tgz | 游戏事件、广告点位和属性 |
| `com.google.firebase.remote-config` | 13.4.0 | 本地 tgz | 默认值、拉取、激活及回退 |
| `com.google.firebase.crashlytics` | 13.4.0 | 本地 tgz | 未捕获异常上报设置 |

五份归档在游戏根目录 `GooglePackages/`，使用 `file:../GooglePackages/...`。Unity 的 [AdsManager.asmdef](../../SDK/Runtime/AdsManager.asmdef) 显式引用 `MaxSdk.Scripts`、`AdjustSdk.Scripts`，Firebase 四个预编译 DLL 自动引用。EDM4U 在编辑器解析原生依赖。验收直接读取 `AdsManager.dll` 和 `Assembly-CSharp.dll` 的引用表，后者只需要 AdsManager 即可使用上述广告能力。[安装方式](../../SDK/README.md#ant-本地联调)

### 2.2 哪些资源属于游戏

| 处理 | 具体内容 | 原因 |
| --- | --- | --- |
| 删除 | `Assets/AntGame/Resources/sdk` 中的管理器、两个旧场景对象、未启用的第二套 SDK 服务、配置菜单与选择开关 | 消除重复初始化、重复加载和重复上报 |
| 迁移 | `MsgLogger.cs` 与原 `.meta` 到 `Assets/AntGame/Scripts/Sdk/Analytics/` | 关卡、道具、奖励等业务事件仍需使用，统一转交 `FirebaseReporter` |
| 由 UPM 提供 | MAX、Adjust、Firebase、EDM4U 的插件实现、重复编辑器资源及原生静态库 | 同一插件只解析一个来源 |
| 保留 | `Assets/MaxSdk/Resources/AppLovinSettings.asset`、`Assets/Adjust/Resources/AdjustSettings.asset`、`ProjectSettings/AppLovinInternalSettings.json` 和 `Assets/google-services.json` | 保存本项目的应用配置、隐私流程和平台标识 |
| 保留 | `Assets/MaxSdk/Mediation/` 下 18 组网络的双端 XML，`Assets/MaxSdk/AppLovin/Editor/Dependencies.xml` 中的 UMP 4.0.0 | 这些是项目选用的聚合网络及同意流程依赖。MAX 核心已经由 UPM 提供 |

`SdkPresenceDefines` 通过 Unity 实际注册的包路径检测程序集，沿用工程所需的存在性宏。Ant 的生产适配器为 `AdsManagerBackend`。`IAntAdsBackend` 供独立验收注入本地录制器，录制器只在验证副本编译。

## 3. 模块职责

### 3.1 游戏侧

游戏侧路径相对 `Assets/AntGame/Scripts/`。

| 入口 | 负责什么 | 交付给谁 |
| --- | --- | --- |
| `Bootstrap/AntAppBootstrapper.cs` | 等待 `LoadingHeavyWorkGate`，主线程提交配置 | `AdsManager.Init` |
| `Sdk/Ads/Integration/AntAdUnits.cs` | 按平台生成新的单元表、分界和上探条件 | `AntAdConfigSource` |
| `Sdk/Ads/Integration/AntAdConfigSource.cs` | 组装 `AdsConfig`，提供远程分组、收入配置、通关映射、模型输入和业务回调 | 启动器、`AbTestConfig`、`MsgLogger` |
| `Sdk/Ads/Features/AntAdFeatures.cs` | 分段统计前景时间，按当轮国家码合并设备与游戏数据 | `AntAdConfigSource.ReadModelContext` |
| `Sdk/Ads/Features/AntDeviceFeatures.cs`、`AntActivityLedger.cs` | 缓存设备信息，按 UTC 日保存安装日期、活跃日和关卡终值 | `AntAdFeatures` |
| `Sdk/Ads/Integration/AntAdsService.cs` | 游戏展示资格、提示、间隔、对局快照、计时恢复、页面结果 | `AdsManagerBackend` 与页面 |
| `Sdk/Ads/Integration/AntAdsBackend.cs` | 将奖励类型统一映射为小写，转发预览、展示及 Banner 显隐 | `AdsManager` |
| `Sdk/Analytics/MsgLogger.cs`、`LevelPlayTimer.cs` | 维护本局标识、业务埋点和游玩时长 | `FirebaseReporter` 与本局计时 |
| `UI/InGameHud.cs`、`Sdk/IAP/IAPService.cs` | AB、最低关卡、每日挑战、去广告权益和布局 | `AntAdsService.SetBannerVisible` |

### 3.2 SDK 侧

| 原来容易混在一起的工作 | 当前归属 | 代码入口 |
| --- | --- | --- |
| 启动、接收器装配与业务规则 | 入口绑定 Unity 生命周期，Lifecycle 进行初始化和装配，业务规则归游戏 | [AdSdkRuntime](../../SDK/Runtime/Lifecycle/AdSdkRuntime.cs) · [AdTrackingFactory](../../SDK/Runtime/Lifecycle/AdTrackingFactory.cs) |
| 平台回调与具体广告流程 | Platform 只接收加载及单次展示的契约，Flow 持有业务流程和会话 | [IAdPlatformCallbacks](../../SDK/Runtime/Platform/Contracts/IAdPlatformCallbacks.cs) · [IAdPresentation](../../SDK/Runtime/Platform/Contracts/IAdPresentation.cs) |
| 单元配置与选档 | Ant 提供真实单元。Decision 读取本轮输入并判断常规档、上探和后备档 | [Decision](../Layers/Decision.md) |
| 备货、展示、缓存与重试 | Flow 提交需求和占用请求，Inventory 管理每个格式和单元的真实加载及库存 | [Flow](../Layers/Flow.md) · [Inventory](../Layers/Inventory.md) |
| 全屏互斥与 Banner 显隐 | `AdShowFlow` 管插屏和激励，`BannerFlow` 独立管理单个视图 | [展示会话](../../SDK/Runtime/Flow/Show/AdShowSession.cs) · [Banner](../../SDK/Runtime/Flow/Banner/BannerFlow.cs) |
| 特征状态、事件记录与持久化 | `Decision/Features` 管同格式历史，Tracking 分发事实，Storage 实现本地存储 | [分层与接口](广告SDK代码分层.md#依赖怎么划分) |
| 事件字段与厂商调用 | Tracking 生成字段，原生 Firebase、Adjust 和 MAX 调用归各自的平台适配器 | [Tracking](../Layers/Tracking.md) · [Platform](../Layers/Platform.md) |

共享展示和加载数据在 `Contracts`，事件契约在 `Tracking/Events`，历史接口在 `Decision/Features`。这些目录仍编入同一个 Unity 程序集。迁移公开类型时随文件保留原 GUID。[调用方迁移表](../../SDK/README.md#公开类型迁移)

## 4. 13.9.9 游戏初始化

### 4.1 启动时序

```mermaid
sequenceDiagram
    participant Ant as AntAppBootstrapper
    participant SDK as AdsManager / Lifecycle
    participant F as Firebase
    participant J as Adjust
    participant M as MAX
    participant A as Banner 与全屏流程
    Ant->>SDK: Gate 开放，提交一次配置
    SDK->>F: 第 0 帧发起依赖检查
    SDK-->>Ant: 启动是否受理
    par Firebase 独立完成
        F-->>SDK: 依赖状态
        SDK->>F: 初始属性与 Remote Config
        F-->>SDK: 激活结果或异常
        SDK-->>Ant: OnApplied 的生效分组
    and 固定帧序
        SDK->>J: 第 5 帧注册回调、初始化
        J-->>SDK: 初始化调用结果
        Note over SDK,J: 首次有效归因可稍后返回
        SDK->>M: 第 10 帧订阅后初始化或复用
        M-->>SDK: 国家码、地理区域、ATT 或错误
        SDK-->>Ant: OnStateChanged
        opt MAX 首次就绪后再等 5 帧
            SDK->>A: 创建隐藏 Banner，开放全屏流程并首次选档
            A->>Ant: 插屏推理前读取一次 ModelContext
            Ant-->>A: 此时已发布的国家码与宿主输入
            A-->>SDK: 正式选档的摘要和快照，随后按库存缺口备货
        end
    end
```

`Init` 返回 `true` 表示请求已受理。图中采用典型异步时序，复用配置或本地模拟可在调用内同步返回。Firebase 的依赖检查、远程配置、Adjust 首次归因回调都可独立完成，启动 MAX 只按预定帧数推进。各平台状态和失败原因由 `AdsManager.State` 与 `OnStateChanged` 提供。[完整状态表](../Layers/Lifecycle.md#状态快照)

MAX Consent Flow 依据项目隐私配置处理 Google UMP 和 iOS ATT，结果随 MAX 配置返回。Firebase 依赖就绪后处理 Crashlytics、首次版本、初始属性和远程分组。Adjust 初始化成功后单独开放归因出口。

### 4.2 阶梯竞价与单元配置

`AntAdUnits.Create()` 按编译目标选择对应单元，`AntAdConfigSource.Create()` 提供模型上下文。单元表首项为 Base，后续每个 ID 对应一个梯度。若总单元数为 N 且 N ≥ 2，分界数量为 N−2，分界必须为有限、严格递增的正数，等值进入高档。

| 格式与平台 | Base 单元 | 梯度与分界 | 当前行为 |
| --- | --- | --- | --- |
| Android 插屏 | `f5633c43d560e0a1` | Base 加 P5 至 P95 十档，9 个分界 | 使用 `ecpm-v1`。仅对 `US` 确认上探条件，其他国家仍可常规选档 |
| iOS 插屏 | `05a0a6a4f2ca34e2` | 单 Base，分界留空 | 直接加载 Base，关闭上探 |
| Android 激励 | `7dd0cd2be7eeefea` | 单 Base，分界留空 | 10 处入口共用，关闭上探 |
| iOS 激励 | `360d1a88c977eff6` | 单 Base，分界留空 | 10 处入口共用，关闭上探 |
| Banner | Android `b5c66d3ad8929676`；iOS `24ef94982ba1d703` | 各端独立单元 | `BannerConfig` 和 `BannerFlow` 管理，独立于全屏会话 |

- [Android 单元表](AppLovin-MAX-广告变现策略总结.md#美国插屏单元表)来自既有业务配置。初始化时仅在存在有效梯度、需要内置模型时读取模型文件。Android 插屏具备梯度，iOS 当前全屏配置只用 Base。验收脚本会在两个编辑器目标单独检查模型资源，游戏实际推理按配置执行。
- `ModelContext` 在推理前读取一次。常规轮先按预测价冻结 N，首档明确失败才退相邻低档。最新展示待结算或预测不可用时优先按同格式已知末价回退，无历史用 Base。
- `ConfirmAscendingFloors` 和 `Enabled` 共同决定上探资格，另需满足连续三次普通展示已结算且价格连跌、Base 就绪和同格式频控。高档 H 明确失败时回到同轮 N。实际后台底价顺序留在首测前核对。[选档与上探](../Layers/Decision.md#输出与回退)
- [训练对照样本](../../Test/AI.Test/Decision/EcpmExamples.json)中的分界与训练配置逐项比较。[C# 回归](../../Test/AI.Test/Decision/EcpmParityTest.cs)读取同一样本，核对模型及查档行为。[Unity 宿主验收](../../Test/AI.Test/Unity/AntHostCheck.cs)再将游戏生成的 11 个 ID 和 9 个分界与[离线配置](../../Test/AI.Test/Unity/AntInterstitialFixture.cs)逐项对齐。测试配置仅随验收副本编译。

### 4.3 失败、重入与退出

| 条件 | 处理方式 | 验证 |
| --- | --- | --- |
| 重复进入加载流程、同步完成或退出 | 重复 `Init` 复用运行时。退出时解除生命周期、平台事件、延迟任务及公共上报出口 | [初始化](../../Test/AI.Test/Lifecycle/InitializationTest.cs) |
| 帧调度登记抛错 | 在主线程继续当前步骤一次，原任务迟到时按同一个执行标志拦截 | `FrameScheduleFailureDoesNotStall` |
| Firebase 失败或超时 | 发布失败原因，继续 Adjust、MAX 和备货。首次就绪时复查授权，尝试发送首轮已冻结的决策对 | `FirebaseFailureModesDoNotBlockSchedule`、`FirebaseTimeoutAndLateSuccess`、[首轮决策回归](../../Test/AI.Test/Tracking/StartupDecisionTest.cs) |
| Remote Config 默认值注册、拉取、激活失败或超时 | 采用冻结默认值并通知一次 `OnApplied`。字段缺失按配置回退，真实零值单独处理 | `RemoteConfigFailureIsolation`、`RemoteConfigTimeoutAtEachStage` |
| Adjust 配置缺失或调用抛错 | 记录 `AttributionError`，继续在累计第 10 帧启动 MAX | `AttributionFailureModesDoNotBlockMax` |
| MAX 已启动、复用失败或初始化超时 | 先订阅再复用，已有实例避免第二次初始化。保留迟到成功入口，首次有效结果只安排一次预加载 | `RecoverInvalidExistingMax`、`MaxInitializationTimeoutAndLateSuccess` |
| Base 缺失、空梯度、重复 ID 或非法分界 | 无 Base 仅停用当前格式。存在 Base 且梯度无效时只走 Base。其他格式独立运行 | `InvalidUnitsStayLocal` |
| 旧素材在下一次同版位展示时回调 | 根据已知素材和渠道排除冲突，提前奖励和收入等展示确认。无法唯一归属的收入仅留诊断 | [同版位回放](../../Test/AI.Test/Unity/MaxSessionIsolationTest.cs) |
| Banner 创建或加载失败 | 创建失败时停用本轮 Banner。仍需显示时网络故障按 2、4、8 秒重试，隐藏、成功或退出时取消。普通失败或重试耗尽后等待下一次显示请求 | [Banner 回归](../../Test/AI.Test/Flow/BannerFlowTest.cs) |

MAX 的原生通知没有 SDK 的展示流水号。如果两次展示的可见标识全部相同或缺失，就无法进一步区分所有重复回调。[匹配规则与上限](../Layers/Platform.md#迟到回调)

## 5. 13.9.10 初始化与采集

### 5.1 平台配置与事件

| 能力 | 输入与状态 | 执行与结果 |
| --- | --- | --- |
| Firebase App | 依赖检查默认 15 秒超时 | 可用后应用 Crashlytics 致命异常开关，首次版本写入 `FirstVersion` 并映射到 `first_version`，读取游戏设置与当前语言 |
| Remote Config | `test_group_1` 到 `test_group_8`，缓存 12 小时，默认拉取超时 10 秒 | 默认值、拉取、激活、归一化与一次性回调集中在 `FirebaseBootstrap`。`AbTestConfig.ApplyRemoteValues` 接收生效值，`RemoteConfigApplied` 独立于 `FirebaseReady` |
| Adjust | 游戏提供生产环境、日志级别、成本数据选项及映射。SDK 处理首个有效归因 | 同步 `campaign`、`ad_group`、`network`、`creative`、`cost_amount`、`cost_currency`、`cost_type`。`ls_adjust_callback` 在 Firebase 已就绪时投递一次 |
| 主线通关 | `GameSession.ReportWin` 保存刚完成的关号，调用 `FirebaseReporter.TrackAttributionEvent` | `ResolveEventToken` 先查游戏映射。沿用 `adjust_event_sent_` 标记，成功后登记，平台抛错允许重试 |
| 游戏埋点 | `MsgLogger.LogEvent`、`SetUserProperty` | 共用 `FirebaseReporter`。业务设置、语言、头像、道具、关卡和奖励由游戏负责 |
| 点击与关闭 | `Tracking.OnShowEvent` 提供 `ShowClicked`、`ShowClosed` | 游戏记录 `ls_ad_click` 和 `ls_ad_hidden`，沿用 `ad_unique_id=LoadId`、`ad_display_time`，点击额外记录 `index` |

`FirebaseReady` 和 `AttributionReady` 分别决定各平台能否发送。默认广告出口在 Firebase 迟到时为每种格式暂存已获授权的首轮 `ls_ad_decision` 和 `ls_ad_snapshot`，首次就绪时按原始决策标识复查 `Tracking.CanSend` 并投递。其他事件按发生时的条件处理。`Tracking.LocalStatistics` 默认开启，`LocalFiles` 在编辑器和开发包默认开启。广告流程使用 `AdsLog` 记录可定位的错误和回退结果。

### 5.2 收入从哪里来

```mermaid
flowchart TD
    Full[全屏收入] -->|原展示和库存唯一匹配| Paid[RevenuePaid]
    Full -->|多个或无匹配| Dropped[RevenueUnmatched 仅诊断]
    Paid -->|携带真实 LoadId| Default[默认 FirebaseEventSink]
    Banner[BannerFlow] -->|已展示素材首次有效实收| Default
    Default -->|标准单次计收| Standard[ad_impression]
    Default -->|AdsConfig.Revenue 已配置| Mapper[AdRevenueMapper]
    Mapper -->|归因就绪且为正值| Adjust[Adjust 收入]
    Mapper -->|Firebase 已就绪| Single[Ad_Impression_Revenue]
    Single -->|受理的正金额| Balance[共用 tmp_value 余额]
    Balance -->|满 0.01 USD 交付并清零| Total[Total_Ads_Revenue_001]
```

图中为 Ant 当前使用的默认出口。`AdRevenueConfig` 采用游戏已有的 0.01 USD 阈值。依次收到 0.006、0.005、0.002 USD 时，阈值事件交付 0.011 USD 一次，余额为 0.002 USD。标准收入用于实际营收统计，Taichi 与 Adjust 作为各自的派生事件，合并统计时避免重复相加。

全屏实收绑定原 `ShowId` 和 `LoadId`。提前收入的时间戳取原始回调时间。Banner 发送 `ad_format=BANNER`，只有平台、格式、广告单元、金额、币种和可用的渠道与版位，独立于全屏决策样本。

自定义 `Tracking.Sink` 替换默认广告出口。接收 Banner 时同时实现 `IBannerRevenueSink`。游戏主动上报仍走公共接口。完整字段及训练过滤见[埋点对接](广告埋点对接.md#7-ad_impression)。

## 6. 13.9.11 对局上下文与特征

### 6.1 `AdShowContext` 统一来源

`MsgLogger.StartLevel` 创建 `UnitId` 并调用 `LevelRunAnalytics.ResetForNewRun`。`AntAdsService.BeginGame` 将该局快照交给 `AdsManager.UpdateGameContext`。展示时另取该请求独立的值拷贝，结算页面仍指向已完成关卡。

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

`UnitId` 沿用 Unix 秒、下划线和 4 位随机大写字母的组合。相同秒内的独立开局仍有小概率产生相同标识。训练端把 `unit_id` 当作不透明字符串。

### 6.2 宿主 8 项 `AdModelContext`

**Ant 的 8 项宿主输入已接入。** 启动器在初始化游戏设置前记录旧进度和安装日，Gate 放行后获取设备信息并恢复活动台账。每轮插屏预测前，`AntAdConfigSource.ReadModelContext` 读取当前 MAX 国家码、缓存的设备字段和游戏统计，返回本轮独立副本。

```mermaid
flowchart TD
    Boot[AntAppBootstrapper] -->|启动、焦点与暂停| Session[AntAdFeatures]
    Device[AntDeviceFeatures] -->|品牌、系统主版本、系统语言| Session
    Logger[MsgLogger] -->|开局、结算的 unit_id 与毫秒值| Session
    Session -->|登记活动与结算| Ledger[AntActivityLedger]
    Ledger -.安装天数、七日活跃、当日已结算秒数.-> Session
    State[AdsManager.State] -->|实时国家码| Read[ReadModelContext]
    Session -->|设备信息、会话秒数与日统计| Read
    Read -->|每轮一份 AdModelContext| Decision[Decision]
```

| SDK 字段 | Ant 来源 | 边界与缺失规则 |
| --- | --- | --- |
| `Country` | SDK 的 MAX 环境快照中的 `CountryCode`，初始化成功后缓存 | SDK 统一规范为大写地区码；空值或未知用 `UNKNOWN`，不用系统区域或 RemoteConfig 猜测 |
| `DeviceBrand` | Android `Build.MANUFACTURER`，iOS 固定 `apple` | 去首尾空格并转小写，例如 `samsung`。编辑器或取不到时用 `UNKNOWN` |
| `OsVersion` | Android `Build.VERSION.RELEASE`，iOS `Device.systemVersion` | 只保留主版本数字，例如 `18.2.1` 取 `18`。编辑器或解析失败时用 `UNKNOWN` |
| `Language` | `Application.systemLanguage` 映射为小写 ISO 639-1 代码 | 与玩家选择的界面语言独立。简体和繁体中文均为 `zh`，映射失败用 `UNKNOWN` |
| `InstallDays` | 首次打开或迁移得到的 UTC 安装日 | 距安装日的完整 UTC 天数，首日 `0`；没有可信安装日的升级用户为空 |
| `ActiveDays7D` | 最近 7 个 UTC 日的活跃日台账 | 今天及前 6 天中有前台参与或关卡活动的天数，`0` 到 `7`；覆盖不足时为空 |
| `SessionSeconds` | 进程级前景单调时钟累计 | 冷启动开始，应用进入后台或触发系统暂停时暂停，回前台继续；切换关卡、重开和普通应用内广告不重置，杀进程重启后从 `0` 重新累计 |
| `TodayPlayTime` | 当日最终 `level_end.play_time` 台账 | 按 UTC 日、按 `unit_id` 去重，`floor(有效毫秒值之和 / 1000)`。当日没有已结束对局时为 `0`，覆盖不足时为空 |

说明：

- `AdModelContext` 是 SDK 每轮推理前读取一次的宿主输入，SDK 再补广告格式和 10 项同格式历史，组成 19 项候选。
- Android 插屏在初始化时加载内置 `ecpm-v1`。每轮只在推理前读取一次 `ModelContext`。模型使用地区、格式和 7 项同格式广告历史，完整快照仍可保留其余输入。[字段对照](PixelAntsColony-数据维度对齐.md)
- 字符串类别未知值用 `UNKNOWN`，数值或时长未知用 `null`，真实零值保留，不用 `0` 代替未知。
- 数值为空进入模型时走模型的缺失值分支，不会被自动当成 `0`；当前训练配置 `nan_mode: Min` 会在每个分裂节点记录缺失值应走的方向。若宿主把未知写成 `0`，模型就会把它当成真实观测。
- 历史训练按 GA `ga_session_id` 近似会话，客户端无法直接取得同一个 ID。本方案先用进程前景时长作为可复现口径，不额外模拟 GA 的无活动切会话规则；正式启用该特征前需确认这一差异。
- 模型是离线训练的固定版本 `ecpm-v1`，不会在设备上在线更新；“根据积累的数据进行选档”指每轮用本机同格式历史（`ecpm_lag_1` 至 `ecpm_lag_3`、`ecpm_mean_3`、`ecpm_mean_10`、`ecpm_std_10`、`history_ad_count`）做推理。新装用户前几次展示没有足够历史时按 Base 或末价兜底，随着展示与结算记录积累再逐步预测到档位。

升级用户缺少可靠历史时，`ActiveDays7D` 和升级当天 `TodayPlayTime` 需要返回 `null`。当完整窗口可见时，再填入实际计数，包括真实的 0。

### 6.3 本地台账与迁移规则

游戏在 `Application.persistentDataPath/ant-ad-activity-v1.json` 保存 `Version=1` 的台账。先写同目录临时文件，再原子替换。保存失败时保留内存中的新值，下次活动或切入后台时重试。台账独立于 `Tracking.LocalFiles`、远程授权与 Firebase、Adjust 就绪状态。

- `InstallDayUtc`：首次触达的 UTC 日期，格式 `yyyyMMdd`。
- `LedgerStartDayUtc`：本地台账开始可靠覆盖的 UTC 日期。
- `FromFirstLaunch` 记录台账是否始于首次打开，决定首日游玩和活跃窗口是否完整。
- `ActiveDaysUtc` 保存最近 7 个 UTC 日中有活动的日期，超出窗口即裁剪。
- `PlayDayUtc`：当前游玩时长所属 UTC 日。
- `PlayMsByUnit`：当前 UTC 日各 `unit_id` 的最新有效 `play_time` 毫秒值；当日总时长是各值之和。

计算与更新：

1. **安装日** 优先读取台账，首次接入时迁移有效的 `ab_install_day`。首次启动且没有旧记录时写入当天，安装天数从 `0` 起算。已有进度但安装日无法确认时保留空值。启动器将可信日期同步给 `AbTestConfig`，首日实验也据此判断。
2. **7 日活跃** 启动、回前台、开局、结算和持续处于前台跨日均登记活动，同一天只记一次。新装从首日即可计算。升级从建档日算起，在第 7 个 UTC 日开始返回完整窗口的计数。
3. **会话时长** 以 `Time.realtimeSinceStartupAsDouble` 分段累计。失焦或系统暂停时结束当前段，焦点和运行状态全部恢复后开始下一段。跨关、跨 UTC 日继续累计，冷启动重新计时。
4. **当日游玩时长** 在 `MsgLogger.EndLevel` 通过重复结算检查后、发送远程事件前记录主线和每日挑战的最终值。复活重结算沿用同一 `unit_id`，用新值覆盖旧值。示例中首局从 1650 毫秒更新为 2800 毫秒，第二局为 500 毫秒，合计 3300 毫秒，快照值为 `3` 秒。
5. **异常恢复** UTC 日期回拨时保留已有记录，日期恢复前将按日统计留空。台账损坏时记录 `AdsLog.Warn`，从当天重新计算覆盖范围。临时读取异常时保护原文件，本次仅在内存记录。

对老用户的固定规则：

- 升级当天若无法知道当天早些时候的游玩时长，`TodayPlayTime` 返回空，从下一个完整 UTC 日开始返回真实值或 `0`。
- 升级后未覆盖完整 7 天窗口时，`ActiveDays7D` 返回空；达到完整覆盖后再返回值。
- 不返回“已观测部分”，因为那会系统性低估活跃和游玩时长；模型和 SDK 已能处理缺失值，现有模型未使用这两项，后续模型也可直接使用缺失分支。
- 这条规则只影响老用户升级后的过渡窗口和升级当天，不影响新装用户从首日开始的准确值，也不改变当前模型的其他输入。

举例说明：一个老玩家已连续活跃 20 天，今天 15:00 升级新版本，升级前今天已玩了 2 小时，升级后又玩了 5 分钟。

- 新台账从 15:00 才开始，今天只观测到 1 个活跃日；如果返回 `1`，模型会误以为他是低频玩家，而真实 `ActiveDays7D` 应为 7。
- 今天的 `level_end` 台账只记录到升级后的 5 分钟；如果返回 `300` 秒，真实 `TodayPlayTime` 可能已是 7500 秒，数据会被系统性低估。
- 若在 12 月 22 日 UTC 首次升级并建档，`TodayPlayTime` 从 12 月 23 日开始提供，`ActiveDays7D` 从 12 月 28 日开始统计 22 至 28 日的活动。`InstallDays` 可从旧 `ab_install_day` 迁移，`SessionSeconds` 从本次进程启动重新累计。

### 6.4 读取与验证方式

- 使用 `-LocalFiles` 构建观测包。在观测台打开「选档决策 → 插屏 → 预测前输入」，按 `DecisionId` 核对 `DecisionSelected.Data.PredictionInput.ModelInput`。新装首轮应看到安装 `0` 天、活跃 `1` 天和已结算游玩 `0` 秒。已有快照保留当时读到的值。
- [Ant 宿主回放](../../Test/AI.Test/Unity/AntFeaturesCheck.cs) 在隔离工程校验 8 项输入、设备字段归一化、前后台交错、闰日、升级窗口、存档恢复和复活重结算。SDK 回归覆盖 `ModelContext → PredictionInput.ModelInput → ls_ad_snapshot` 的读取和投影。
- 验证 `ActiveDays7D=null`、`TodayPlayTime=null` 与真实 `0` 在归一化、快照和模型输入中保持不同，离线模型用例覆盖数值特征的缺失分支。
- 联合验收时，自动测试使用假梯度、固定自定义 `Model` 委托和本地 `Sink` 检查通用算法、Android 梯度与 iOS 单 Base 配置、首装无历史兜底、历史积累后选档、缺失值分支与最终单元选择；Android 正式梯度配置与 iOS 单 Base 配置另做配置完整性校验，不在自动化测试中发真实广告请求。不得为了测试方便把假单元带进正式配置。

### 6.5 `reward_type` 映射

`AdsManagerBackend.ShowRewarded` 在转交 SDK 时对 `MsgLogger.RewardType` 调用 `ToLowerInvariant()`，页面只传枚举。

| Ant 奖励类型 | `reward_type` |
| --- | --- |
| `Revive` | `revive` |
| `Speed` | `speed` |
| `Coin` | `coin` |
| `Life` | `life`，普通生命，`ls_reward_ad.num` 为实际增加的条数 |
| `InfiniteLife` | `infinitelife`，无限生命，`ls_reward_ad.num` 按分钟记录，钱包按秒保存 |
| `Slot` | `slot` |
| `ExtraSlot` | `extraslot` |
| `Shuffle` | `shuffle` |
| `PickUp` | `pickup` |
| `Magic` | `magic` |

`ExtraSlot` 对应 `extraslot`。道具事件 `ls_take_booster` 另有 `extra_slot` 字段值，两个协议分别维护。`Daily_Challenge_Unlock` 继续用 `coin` 和数量 0 表示历史日期解锁，业务含义可在第三阶段复核。

## 7. 13.9.12 全屏统一接入

### 7.1 插屏与激励的不同收尾

```mermaid
flowchart TD
    Tap[页面点击] --> Kind{插屏还是激励}
    Kind -->|结算或免费复活页重开| Check{"业务条件、间隔及<br/>去广告权益允许吗"}
    Kind -->|暂停或常规失败重开| Retry{扣命与活动挽留结果}
    Retry -->|取消| Back[返回原页]
    Retry -->|生命耗尽| Empty[回厅打开补给页]
    Retry -->|可继续| Check
    Empty -->|主动点击补生命| Reward
    Check -->|否| Closed[继续结算或重开]
    Check -->|是| Preview{有可用库存吗}
    Preview -->|是| Prompt["提示 0.7 秒<br/>复核去广告权益"]
    Prompt -->|已购买| Closed
    Prompt -->|允许| Inter[TryShowInterstitial]
    Preview -->|无库存也提交一次机会| Inter
    Inter -.关闭、拦截或失败.-> Closed
    Kind -->|激励| Reward[TryShowRewarded]
    Reward -.一次 onResult.-> Result{实际结果}
    Result -->|Rewarded| Grant[校验后发奖]
    Result -->|Dismissed| Cancel[留页，恢复按钮]
    Result -->|Failed| Fail[按页面处理失败]
    Grant --> Finish[按需恢复计时]
    Cancel --> Finish
    Fail --> Finish
    Closed --> Finish
```

| 边界 | 实际处理 |
| --- | --- |
| 业务条件 | 页面决定 AB、进度、奖励用途和跳转。`AntAdsService` 额外核对权益、提示占用与插屏间隔。权益禁止、间隔内或业务放弃时不产生新的 SDK 展示请求 |
| 插屏间隔 | 沿用 `Time.time` 的游戏时间口径。插屏提交成功、激励获奖或主动关闭会重置 120 秒间隔。第 119 秒仍拦截，第 120 秒允许再次提交 |
| 提示与转场 | 预览只决定提示。`GameWin` 在 `ADSTimeView` 下提前合上叶子，按真实时间等待 0.7 秒，再隐藏提示并把叶子置前。提示期间拒绝第二次全屏请求，显式释放提示协程时清理提示和计时 |
| 互斥 | 提示结束后由 SDK 持有全屏权，`IsFullScreenBusy` 包括单帧补奖等待。游戏的 `IsPresenting` 用于暂停计时和前后台业务判断 |
| 同步或重复回调 | 页面在调用前加锁。`InterstitialCompletion` 合并平台关闭和提交结果，同步关闭在本次提交返回、间隔更新后交付。未提交时仍然同步收尾。重复关闭只交付一次，重入时按请求序号保护新广告的暂停状态 |
| 先隐藏再补奖 | 首次隐藏时记录实际关闭时长，保留原会话到下一帧。仅在收到本次有效奖励并结束后交付 `Rewarded`，无奖励的正常关闭为 `Dismissed` |
| 拦截或失败 | 插屏走 `onClose`，激励走 `Failed`。`TryShow` 的返回值只用于确认提交状态，页面操作由回调驱动 |

### 7.2 Banner 显隐

- `InGameHud.ShouldShowBanner` 综合 `AbTestConfig.BannerEnabled`、`AntAdsService.HasRemoveAds`、主线最低关卡与每日挑战模式。AB 或国家改变、钱包变化、进入或离开页面时重新计算。购买去广告后由 `IAPService` 立即撤销显示意图。
- `AntAdsService.SetBannerVisible` 转给 `AdsManager.ShowBanner()` 或 `HideBanner()`。`BannerHeight` 表示配置的尺寸。Ant 道具栏的静态位置和进退场动画使用 `InGameHud` 预制体的底部锚点偏移，有 Banner 时为 -140，无 Banner 时为 -285。实际显隐读取 `IsBannerShowing`。
- 默认底部居中、透明背景、宽 330、HUD 预留高 100、`MY_PLACEMENT`，显示时自动刷新。创建时由平台首载，处于隐藏状态时只保留加载结果。重复调用显隐不反复创建，隐藏时停止刷新，展示过的素材允许迟到一笔收入。[Banner 时序](../Layers/Flow.md#banner-的独立流程)

## 8. 13.9.13 业务页面迁移

### 8.1 插屏 4 处

| 页面与入口 | 版位 | 对局上下文 | 原有前置与回调要点 |
| --- | --- | --- | --- |
| `SettlementView.OnClaimReward` | `GameWin` | 已完成关卡的主线关号或每日 `MM-dd`、该局 `UnitId`、对应 `Flag` | 去广告、AB `ShouldShowInterstitialAfterClear`（沿用原参数 `_isDaily ? GameSession.CurrentLevel : _clearedLevel`），开启 `leafCoverBehindAdsTime`，回调清除展示状态并 `Return()` 一次。不能用已推进的 `CurrentLevel` 代替已完成关号 |
| `PauseView.RetryWithInterstitial` | `Restart_Active` | 当前局快照 | 去广告、`ProgressPercent > 0.01`、AB `ShouldShowInterstitialAfterClear`，先调用 `TryEndLevelOnRestart()`，插屏结束后 `RetryAsync()`，所有分支释放 `_busy` |
| `LoseView.StartRetryFlow` | `Restart_Passive` | 当前失败局快照 | 去广告、`ProgressPercent > 0.01`、AB `ShouldShowInterstitialOnDeathRetry`，结束后关闭面板、记录点击并重载，失败或跳过也要进入原流程 |
| `FreeReviveView.OnClickRetry` | `Restart_Passive` | 当前失败局快照 | 条件同上，结束后执行原 `RetryAsync(reportClick)`，不复活、不发奖 |

### 8.2 激励 10 处

| 页面与入口 | 版位 | `reward_type` | 对局上下文 | 原有前置与回调要点 |
| --- | --- | --- | --- | --- |
| `LoseView.OnClickReviveAd` | `Revive` | `revive` | 当前失败局快照 | 仅 `Rewarded` 记录奖励、上报继续关卡、执行 `DoRevive()`，`Dismissed` 和 `Failed` 恢复 `_busy`，失败时提示 |
| `InGameHud.OnClickAdSpeed` | `AdSpeed` | `speed` | 当前局快照 | 仅 `Rewarded` 调用 `GrantAdReward()`、恢复倍速并刷新入口，三态都复位 `_adSpeedBusy`，失败提示 |
| `SpeedUpView.OnClickAd` | `SpeedUp` | `speed` | 当前局快照 | 仅 `Rewarded` 记录奖励、授予加速并关闭弹窗，`Dismissed`、`Failed` 复位 `_busy`，失败提示，免费领取分支不变 |
| `SettlementView.OnClaimRewardWithAD` | `Double_Coin` | `coin` | 已完成关卡快照 | 使用展示中的忙碌标记，仅 `Rewarded` 补发差额金币并 `Return()`，每日局不补金币但仍返回，`Dismissed` 留在结算页可再次点击，`Failed` 提示并返回 |
| `AddBoosterView.OnClickAd` | `Booster` | 按道具映射为 `slot`、`shuffle`、`pickup` 或 `magic` | 当前局快照 | 仅 `Rewarded` 记录奖励、上报点击并 `GrantWithFly`，`Dismissed`、`Failed` 复位 `_busy`，失败提示 |
| `DailyRewardView.OnClickTopAd` | `Daily_Rewards_top_ad` | 按实际奖励映射 | 无活跃对局，传空上下文 | 仅 `Rewarded` 再次校验 `TryClaimTopAd()` 后发放，关闭和失败均复位忙碌并刷新按钮，失败提示 |
| `DailyRewardView.OnClickAd(index)` | `Daily_Rewards_{index}` | 按实际奖励映射 | 无活跃对局，传空上下文 | 仅 `Rewarded` 走 `CompleteAdClaim()`，内部再次 `TryClaimAd(index)` 保证幂等，关闭和失败复位忙碌，失败提示 |
| `DailyChallengeView.StartUnlockAdThenPlay` | `Daily_Challenge_Unlock` | 暂沿用 `coin` | 无活跃对局，传空上下文 | 仅 `Rewarded` 再次调用 `TryUnlockDayByAd()`，成功后启动每日挑战，失败和关闭复位 `_busy` 并刷新按钮，失败提示。成功后才创建每日局上下文 |
| `FreeSlotOffer.TryClaimViaRewardedAd` | `Booster` | `extraslot` | 当前局快照 | 仅 `Rewarded` 走 `FinishRewardedClaim()`，再由 `ClaimNow()` 校验并发放扩展槽，关闭和失败复位 `_busy`，失败提示 |
| `LifeView.OnClickAd` | `Life` | `life` | 大厅补给，`inGame: false` | 先结算自然恢复，再补 1 条，上限 5 条。满命自动关闭，未满保留弹窗。提前关闭、失败、重复通知和自然回满均不会额外入账 |

### 8.3 页面验收重点

页面在提交前锁定按钮，成功、关闭或失败都会恢复操作。`DailyRewardService.TryClaim*`、`DailyChallengeService.TryUnlockDayByAd` 和 `FreeSlotOffer.ClaimNow` 在奖励确认后重查资格。展示服务负责作用域和计时，页面保留发奖数量、业务埋点及原本的跳转规则。SDK 不可用时，插屏继续原业务，激励只执行失败分支。

`IAPService` 在游戏启动时核对 `RemoveAD` 和钱包 `NoAds`。任一侧有永久权益就恢复另一侧，跳过礼包内容。去广告弹窗与商店共用在途状态，关闭弹窗后仍由服务接收购买结果。失败按商品标识恢复入口，成功后关闭插屏与 Banner，玩家仍可主动看激励。[逐页验收结果](#95-生命补给与礼包回放)

## 9. 验收记录

### 9.1 里程碑

| 任务 | 本次落地 | 验收状态 |
| --- | --- | --- |
| 13.9.9 初始化 | 单一启动入口、根包七依赖、双端单元、按帧初始化、状态快照、回退和独立 Banner | **通过**。覆盖双端 Unity 导入、代码编译、Android EDM4U 和模拟平台故障回放 |
| 13.9.10 采集与归因 | Firebase、Remote Config、Adjust、通关去重、Taichi 累计、业务公共入口 | 本地平台逐笔收入与达标事件已对齐，待补归因回调、通关去重和远程实验组合 |
| 13.9.11 对局与特征 | 当局展示上下文、8 项模型输入和 UTC 活动台账，Ant 提交 `50b2a551` | Android 与 iOS 目标隔离导入、宿主回放和条件编译通过。三星真机确认设备品牌、系统主版本和系统语言 |
| 13.9.12 展示接入 | 单一生产适配器、间隔、提示、结束回调、全屏互斥和 Banner | 通过两端 Play Mode 假梯度及 Android 真机本地平台回放，覆盖同步、异步、重复通知和在途购买 |
| 13.9.13 业务回调 | 4 处插屏与 10 处激励，HUD、购买权益和游戏时长共用新入口 | 3.5.0 两个编辑器目标回放 14 处版位。3.3.1 的 13 处真机回放记录见下文 |

第三阶段 13.9.14–13.9.18 继续核对七点位、点击与关闭以及 Firebase、Adjust、Taichi 归属。第四阶段 13.9.19–13.9.24 涵盖策略远程配置、首测范围、MAX 后台底价、隔离真机和发布验收。

### 9.2 可复现结果

| 检查 | 结果 | 证据入口 |
| --- | --- | --- |
| SDK 编译与模拟平台 | Release 零错误、零警告。172 项通过，覆盖首次备货、延迟就绪、授权变更、退出和回调重入 | [测试入口](../../Test/TestRunner.cs) · [启动决策](../../Test/AI.Test/Tracking/StartupDecisionTest.cs) |
| Python 与训练数据 | 6 + 15 + 9 = 30 项通过。compileall、Pyright 标准模式与 Ruff 通过 | [训练检查](../../Training/README.md) · [交付样本](../../Test/AI.Test/Training/test_evaluate.py) |
| SDK 的 Unity 分支 | 使用实际插件按 Android、iOS、Android Editor 条件编译通过 | [真实插件编译脚本](../../Tool/AI.Scripts/Test-AdsUnity.ps1) |
| 切换后的 Ant | `feature/ant-ads-sdk-test`，单入口迁移 `fe3f5570`。原 20 份退役脚本的 GUID 无场景或预制体引用。游戏程序集引用 `AdsManager`，厂商调用归 SDK | [编辑器验收](../../Test/AI.Test/Unity/AntAdsImportCheck.cs) |
| Android 与 iOS 独立导入 | Unity 6000.3.30f1，两个目标各从空 Library 解析。7 个插件版本相符，5 份 Google 归档摘要一致，114 份 SDK 源文件和对应元数据齐备。模型 34,376 字节 | [隔离导入脚本](../../Tool/AI.Scripts/Test-AntAds.ps1) |
| 聚合与 UMP | MAX 识别 18 组聚合网络，XML 含双端声明。Android EDM4U `ResolveSync` 成功，18 项 Maven 适配器、附加仓库及 UMP 4.0.0 均在模板中 | [平台边界](../Layers/Platform.md) |
| 业务行为 | 模拟激励三态与重复通知、回调重入、每日空上下文、提示期间购买去广告、协程释放、无库存、119/120 秒边界和 Banner。Ant 独立脚本通过 18 项事件、26 项计时检查 | [游戏服务回放](../../Test/AI.Test/Unity/AntHostCheck.cs) |
| 安装与导出 | 空白 Unity 项目从本机 Git 源码提交 `67774bb` 安装成功，锁文件与预期提交一致。ZIP 解压结构核对到 8 个包，包含 7 个依赖和 AdsManager | [Git 安装验收](../../Tool/AI.Scripts/Test-AdsGitRelease.ps1) · [离线导出](../../Tool/AI.Scripts/Export-AdsSdk.ps1) |

**2026-12-22 Android 首轮对账**使用 Unity 6000.3.30f1、三星 SM-S9010 和独立包名 `com.pixel.ants.colony.sdkqa`。隔离副本移除联网权限，在平台接口处提供本地加载、展示、收入和依赖检查回调。游戏通过原有 `AdsManager.Init` 入口启动，模型、库存、JSONL 和七点位编码使用实际 SDK。下表中的接收数来自本地接收器。

| 依赖就绪时机 | JSONL 正式决策 | `ls_ad_decision` / `ls_ad_snapshot` | 本地请求 / 接收的 `ls_ad_request` |
| --- | ---: | ---: | ---: |
| 修复前，首次回放 | 5 | 3 / 3 | 7 / 7 |
| 修复后，立即成功 | 5 | 5 / 5 | 7 / 7 |
| 修复后，延迟 3.5 秒 | 5 | 5 / 5 | 7 / 4 |

两次修复后回放都按完整 `decision_id` 核对摘要、快照和原 `decision_time_ms`。插屏首轮读取模拟 MAX 发布的 `US`。激励只配 Base，跳过推理，地区为 `UNKNOWN`。迟到场景有 3 次发单发生在 Firebase 就绪前，依照即时投递规则只写入本地记录。两轮各通过 14 项检查，覆盖双格式首载、Banner、插屏冷却、激励互斥、重复奖励、提前关闭、展示失败及后续补货。

### 9.3 复查方法与实际限制

在 AdsManager 根目录按 [Ant 独立导入验收](../../README.md#ant-独立导入验收) 执行。验证副本放在 `TMP/`，`Import.log` 中的 `QA139` 行记录依赖、模型、目标、配置和回放结果。原工程的 Library 可以保留。Ant 仓库另运行以下两个本地脚本。

```powershell
./Tools/Validate-Analytics260.ps1
./Tools/Validate-LevelPlayTimer.ps1
```

- 本次 Android 隔离包验证游戏入口、SDK 组件与本地事件映射。真实 MAX 填充、Firebase 与 BigQuery 远程对账、Xcode 原生构建及发布仍待对应阶段验收。
- iOS Bundle ID 仍使用 Unity 模板值，工程缺少 `GoogleService-Info.plist`，MAX 的 iOS AdMob App ID 为空。验收只输出这三项的存在状态。
- 原工程的 `FeedbackView.cs.meta` 与 `HomeLevelNode.cs.meta` 分别与 Unity 包资源存在 GUID 冲突，Unity 在验证副本内自动重分配。原工程的 UI 资源由原维护流程处理。游戏程序集条件编译两端各有 27 条既有警告，广告改动行未命中。
- 本地测试时使用当前源码根包。`v1.0.0` 是早期包快照。测试分支切换与远端发布分开记录。[变更记录](../../SDK/CHANGELOG.md)

### 9.4 版位回放与 Android 候选包

本节记录 2026-12-22 的 3.3.1（331）验收，3.5.0（350）见[生命补给与礼包回放](#95-生命补给与礼包回放)。

Ant `590f5d7b` 合入主线 15 个提交，后续 `0070cf06`、`e2da4cdd`、`88a49bc8` 分别处理插屏与 Banner、去广告权益、奖励与页面跳转。正式配置先核对 Android 11 个插屏单元及 9 个分界、iOS 单 Base 和双端激励单 Base。回放只在隔离工程替换平台，并为两种格式设置相同的 Base、低档、高档和一条测试分界。

| 场景 | 2026-12-22 验收结果 |
| --- | --- |
| 冷启动和两档切换 | 无价先取 Base，预测等于分界时进入高档。激励高档模拟无填充后选中低档，插屏确认实际使用高档。覆盖提示中购买、冷却 119/120 秒边界、单帧补奖与重复关闭。|
| HUD、加速和道具 | 地区、实验组和钱包切换后，Banner 与道具栏偏移同时恢复。HUD 与加速页按实际秒数发放。免费倍速、四种道具、虚线槽和飞入收尾均通过。|
| 失败与重开 | 暂停、普通失败、免费复活三个页面经按钮重开，每次建立唯一新局。第 10 关回放临时将本地起始关调至 10。复活覆盖站台有巢和已有空位两种情况，保留原局并恢复计时。|
| 每日与结算 | 顶部奖励和四个连续奖励逐笔核对，提前关闭可重新领取。历史日解锁后进入对应日期并回日历。循环关 801 读取 81 的数据，进度到 802 后展示仍归属 801。另验证 750 关双倍差额和 44 关失败回厅。|
| 购买 | 冷启动分别从钱包或旧标记恢复。模拟下单失败、关面板转商店、礼包延迟发货、重新进入页面和已购用户通关，仅主动激励仍可提交。|
| 本地对账 | 两端编辑器及 Android 隔离包每轮均为 56 次模拟全屏提交，含 17 次主动注入的失败。41 组决策与快照、61 笔请求与结果均按完整 ID 对齐。36 笔全屏实收、1 笔 Banner 实收与 Adjust、Taichi 本地接收金额逐笔一致，累计阈值事件 18 次。 |

将手机末轮 JSONL 和对应日志一并导入观测台，再导出完整 JSON 并重新导入。471 条 SDK 事件、620 条日志保留原始关联，6 组插屏和 35 组激励决策均匹配快照。加载为 60 成功、1 次模拟无填充。39 次确认展示里，`PlaybackReward` 两次和 `PlaybackBase` 一次只验证展示与关闭，未注入收入，观测台保留 3 笔待结算。`ls_ad_opportunity` 的 211 条记录涵盖一次机会中的多个状态。[观测台说明](../Tools/AdsMonitor.md#没接手机时复盘日志)

SM-S9010 使用独立包 `com.pixel.ants.colony.placementqa`，移除网络权限，平台回调和商店交付来自本地。Android 正式候选包 `com.pixel.ants.colony` 版本 `3.3.1 (331)` 已通过签名、清单和结构验证，`LocalFiles=false`。正式包保留原生适配器，检查 IL2CPP 元数据未发现回放入口与假单元。

10% 指 Google Play 分阶段发布比例，由发布人在控制台设置。上传前需确认当前版本码可用、MAX 美国插屏实际底价顺序及各平台接收口径。真实 MAX 填充、商店交易和远程入库需用对应平台记录核对。[验收命令](../../README.md#ant-独立导入验收)

### 9.5 生命补给与礼包回放

2026-12-24，测试分支通过 `3a61b16a`、`862215bc`、`1478d1d2` 和 `943f87cd` 同步 `android` 从 `806a3ad7` 到 `b2719eba` 的 56 个提交。Unity 6000.3.30f1 先按生产依赖导入 Android 与 iOS 工程，再在隔离副本使用可控时钟、模拟平台、商店和本地接收器。

| 验收场景 | 3.5.0（350）检查内容 |
| --- | --- |
| 大厅与资源 | 检查 55 个 UI 预制体的脚本绑定和 7 种头像框。点击爬塔、去广告、设置和反馈按钮。核对 `HOME_TREETOP` 和 `REMOVE_ADS` 本地化、倒计时指针转动及关闭复位，重开活动时只有已领宝箱显示开箱特效。 |
| 补给页顶栏 | 以 3 条生命打开补给页，获得激励后顶栏与正文同步到 4 条。推进时钟核对两处倒计时，模拟礼包到账与过期，检查无限生命标记、余额和重复点击保护。 |
| 补命和重开 | 普通生命每 20 分钟恢复 1 条。激励失败、提前关闭、重复奖励、观看期间自然回满和金币不足分别核对实际余额。取消重开保留进度，确认后扣命，无限生命免扣。最后一条耗尽时回厅补给，`Life` 机会记录清空上一局的 `level_id`、`unit_id`、`flag`。 |
| 每日奖励 | 顶部首份按两天轮换 50 金币与 15 分钟无限生命。冷却期间广告领取 5 分钟倍速。连续五天各领取 4 格，按实际奖品核对金币、时长、四种道具及 `reward_type`。 |
| 购买 | `no_ads_bundle` 发放 1000 金币、4 种道具各 1 份、30 分钟倍速、120 分钟无限生命及永久权益。`no_ads` 只恢复永久权益。模拟商店关页、失败重试、其他商品迟到失败和延迟成功，核对 `small_bundle` 与 `limited_bundle` 独立到账。 |
| 本地对账 | 每个目标覆盖 14 处版位、121 次全屏提交，其中主动模拟 38 次展示失败。85 组决策与快照、126 笔请求与结果按完整 ID 匹配。450 行机会状态对应展示过程中的多个阶段。80 笔全屏收入与 1 笔 Banner 收入逐笔核对，累计阈值事件 40 次。 |

本轮每端将 2 份 JSONL 分卷与同一轮 `Play.log` 导入观测台，得到 995 条事件和 1318 条日志。6 组插屏、79 组激励决策均匹配快照，坏行和重复事件均为 0。Android 完整 JSON 报告重新导入后仍为 85 组。回放主动注入 1 次加载无填充和 38 次展示失败，另有 3 次仅校验展示与关闭，观测台将其标为待结算。

使用 `-PlayPlacements` 重跑页面回放。使用 `-LocalFiles` 构建手机观测包后，可在选档决策页查看 JSONL 明细。3.5.0 的 Android 观测包已通过正式签名、清单、ARM64 和 IL2CPP 入口校验。正式发布包使用默认构建参数。[回放命令](../../README.md#ant-独立导入验收) · [构建与安装](../Tools/AdsMonitor.md#构建与安装-android-release)
