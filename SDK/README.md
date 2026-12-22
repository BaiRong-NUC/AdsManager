# AdsManager

本文对应 13.9.9 源码。Ant 测试分支已用单一 `AdsManager.Init` 启动，支持插屏、激励、Banner、Firebase 和 Adjust。包清单中的 `1.0.0` 尚未重新发布，历史标签 `v1.0.0` 是早期四依赖版本。[变更记录](CHANGELOG.md)

## 安装

根 [SDK/package.json](package.json) 是唯一 UPM 入口，声明并带入 MAX 9.7.1、EDM4U 1.2.190、Firebase App/Analytics/RemoteConfig/Crashlytics 13.4.0 与 Adjust 5.6.0 共 7 项依赖。原 `SDK/Runtime/package.json` 复用游戏 `Assets` 插件的入口已退役。同一套第三方插件在工程内只能保留一份解析来源。

### Ant 本地联调

联调当前源码时，按下方步骤准备依赖来源后，在 Unity 的 **Window → Package Manager → + → Install package from disk** 选择根 [SDK/package.json](package.json)。这个入口直接编译本地源码，并由包清单解析全部第三方依赖。修改 SDK 后回到 Unity 刷新即可。

Ant 已完成以下迁移。其他工作副本可以用同一清单核对安装。

1. 让 UPM 提供 MAX、Adjust、EDM4U 及 Firebase 四件套的脚本与原生库。清理 `Assets` 中相同插件的实现、重复资源和静态库时，保留游戏自己的 `Assets/MaxSdk/Resources/AppLovinSettings.asset`、`Assets/Adjust/Resources/AdjustSettings.asset`、`Assets/MaxSdk/Mediation/` 下的 18 组网络声明、`Assets/MaxSdk/AppLovin/Editor/Dependencies.xml` 中的 UMP 4.0.0 及对应 `.meta`。同时保留 `Assets/google-services.json`、项目自己的 iOS `GoogleService-Info.plist`（如有）和 `ProjectSettings/AppLovinInternalSettings.json`。
2. Google 官方 Unity scoped registry 已不可用（`https://unityregistry-pa.googleapis.com` 返回 404）。将 5 个 Google 官方 `.tgz`（EDM4U 与 Firebase App/Analytics/RemoteConfig/Crashlytics 13.4.0）放到工程根目录的 `GooglePackages/`，与 `Packages/` 同级，并在清单中用 `file:../GooglePackages/...` 引用。该目录不能放在 `Packages/` 内，否则 Unity 会把它当作缺少 `package.json` 的内嵌包。
3. 在 `Packages/manifest.json` 配置 AppLovin 与 OpenUPM 两个 scoped registry，并把 `com.lsframework.ads` 改为引用根 `SDK` 目录。路径从游戏的 `Packages/` 目录算起，两个仓库位置变化时重新选择本地清单。

```json
{
  "scopedRegistries": [
    {
      "name": "AppLovin",
      "url": "https://unity.packages.applovin.com/",
      "scopes": ["com.applovin"]
    },
    {
      "name": "OpenUPM",
      "url": "https://package.openupm.com",
      "scopes": ["com.adjust.sdk"]
    }
  ],
  "dependencies": {
    "com.google.external-dependency-manager": "file:../GooglePackages/com.google.external-dependency-manager-1.2.190.tgz",
    "com.google.firebase.analytics": "file:../GooglePackages/com.google.firebase.analytics-13.4.0.tgz",
    "com.google.firebase.app": "file:../GooglePackages/com.google.firebase.app-13.4.0.tgz",
    "com.google.firebase.crashlytics": "file:../GooglePackages/com.google.firebase.crashlytics-13.4.0.tgz",
    "com.google.firebase.remote-config": "file:../GooglePackages/com.google.firebase.remote-config-13.4.0.tgz",
    "com.lsframework.ads": "file:../../../../../C#/AdsManager/SDK"
  }
}
```

在 `Packages/packages-lock.json` 中核对 `com.lsframework.ads` 的 `source` 为 `local`、`depth` 为 `0` 且 `dependencies` 列出 7 项声明；5 个 Google 包的 `source` 为 `local-tarball`，`com.applovin.mediation.ads` 与 `com.adjust.sdk` 的 `source` 为 `registry`。每个第三方包只有一条解析记录，且版本与根包声明一致。成员和构建机需保留同一份 `GooglePackages/`；联调时 Unity 编译本地工作区中的文件，包括未提交的修改。

### Git 安装

先按上一节配置五个 Google 归档与两个注册表，再在 **Package Manager → Install package from git URL** 中指定含本次代码的提交。源码仓库的包位于 `SDK/`，发布仓库的包位于根目录。以下模板中的 `<commit>` 填写对应仓库中可读取的完整提交哈希。

```text
https://gitee.com/BaiRong-NUC/AdsManager.git?path=/SDK#<commit>
ssh://git@codeup.aliyun.com/67ce6fd9e77e9167fa2fc500/admanager/AdsManager.git?path=/SDK#<commit>
```

本次已验证本机 Git 源码提交的 `?path=/SDK` 安装。远端发布后可直接用发布提交的 `#<commit>` 安装根包。安装后比对 `Packages/packages-lock.json` 的 `hash` 与 7 项 `dependencies`。

### 官方安装包

Google 的 5 个包必须使用下表 1 至 5 的官方 `.tgz`，因为官方 scoped registry 已不可用。AppLovin 与 Adjust 优先使用 scoped registry，不能访问 registry 时再下载表中 6、7 项并用 **Install package from tarball** 逐项安装。也可以运行 PowerShell 7.2 或更高版本的[依赖下载脚本](../Tool/AI.Scripts/Get-AdsDependencies.ps1)，一次下载并校验全部 7 个包；其中 Google 的 5 个 `.tgz` 放入工程根目录 `GooglePackages/`，其余两项按 registry 或 tarball 二选一。Unity 通过项目清单按版本引用本地包，安装后保留这些文件；团队成员和构建机应使用项目约定的相对路径。同一版本不要同时保留 `.tgz` 与 registry 解析结果。

| 顺序 | 依赖 | 官方安装包 |
| --- | --- | --- |
| 1 | External Dependency Manager for Unity | [1.2.190](https://dl.google.com/games/registry/unity/com.google.external-dependency-manager/com.google.external-dependency-manager-1.2.190.tgz) |
| 2 | Firebase App | [13.4.0](https://dl.google.com/games/registry/unity/com.google.firebase.app/com.google.firebase.app-13.4.0.tgz) |
| 3 | Firebase Analytics | [13.4.0](https://dl.google.com/games/registry/unity/com.google.firebase.analytics/com.google.firebase.analytics-13.4.0.tgz) |
| 4 | Firebase Remote Config | [13.4.0](https://dl.google.com/games/registry/unity/com.google.firebase.remote-config/com.google.firebase.remote-config-13.4.0.tgz) |
| 5 | Firebase Crashlytics | [13.4.0](https://dl.google.com/games/registry/unity/com.google.firebase.crashlytics/com.google.firebase.crashlytics-13.4.0.tgz) |
| 6 | AppLovin MAX | [9.7.1](https://unity.packages.applovin.com/com.applovin.mediation.ads/-/com.applovin.mediation.ads-9.7.1.tgz) |
| 7 | Adjust | [5.6.0](https://package.openupm.com/com.adjust.sdk/-/com.adjust.sdk-5.6.0.tgz) |

### 完整 SDK 包

使用本次源码导出的 `AdsManager-<version>.zip`，将其中 `Packages/` 合入项目。Unity 应识别 AdsManager 和七个内嵌依赖包。合入前核对同名内嵌目录、清单来源与版本，保留一份实现和游戏配置。

### 项目配置

游戏使用自定义程序集时添加 `AdsManager` 引用。配置 MAX SDK Key、广告网络、Firebase 平台配置文件、`ProjectSettings/AppLovinInternalSettings.json` 中的 Consent Flow 选项，以及 `AdsConfig` 中的 Firebase、Remote Config 与 Adjust 配置。移动端原生依赖由 EDM4U 和平台构建工具解析。

第三方 SDK 初始化统一由 `AdsManager` 完成，游戏不再调用 `FirebaseApp.CheckAndFixDependenciesAsync()`、`Adjust.InitSdk()` 或 `MaxSdk.InitializeSdk()`，也不再在业务代码直接调用 `FirebaseAnalytics`、`FirebaseRemoteConfig`、`Crashlytics` 或 `Adjust`。若宿主在 `Init` 之前已经初始化 MAX，SDK 会通过 `MaxSdk.GetSdkConfiguration()` 复用配置，不重复初始化。

### 公开类型迁移

下表中的命名空间均以 `LSFramework.Ads.` 开头。迁移后重新编译调用方，Unity 资源随原 `.meta` 移动。

| 类型 | 原命名空间 | 当前命名空间 |
| --- | --- | --- |
| `AdShowContext` | `Flow.Show` | `Contracts` |
| `AdLoadReason` | `Tracking.Events` | `Contracts` |
| `IAdEventSink`、`IAdDecisionSnapshotSink` | `Tracking` | `Tracking.Events` |
| `IAdStatisticsStore` | `Storage.Statistics` | `Decision.Features` |
| `AdConsentFlowGeography`、`AdAppTrackingStatus` | `Lifecycle` | `Platform.Contracts` |

`AdShowResult` 位于 `Flow.Show`。自定义展示平台通过 `IAdPresentation` 接收单次展示，MAX 加载回调用 `IAdPlatformCallbacks`。初始化统一走 `AdsManager.Init(config)`。原 `UseUsInterstitialExperiment()` 调用改为由游戏装配单元和分界，见[美国插屏实验](#美国插屏实验)。

## 初始化与展示

Ant 的 `AntAppBootstrapper` 在 `LoadingHeavyWorkGate` 开放后调用 `AdsManager.Init(AntAdConfigSource.Create())`。示例中的属性提供方、实验表、令牌和回调由游戏传入。初始化使用 Unity 主线程。

```csharp
using System.Collections.Generic;
using LSFramework.Ads;
using LSFramework.Ads.Contracts;
using LSFramework.Ads.Flow.Show;
using LSFramework.Ads.Tracking.Analytics;
using LSFramework.Ads.Platform.Attribution;
using LSFramework.Ads.Platform.Contracts;
using LSFramework.Ads.Platform.Firebase;

// 在同一份配置中填入插屏和激励各自的基准单元 ID, 未配置的格式停用.
var config = new AdsConfig(
    rewardedIds: new[] { "rewarded-base-id" },
    interstitialIds: new[] { "interstitial-base-id" })
{
    Banner = new BannerConfig { AdUnitId = "banner-id" },
    Revenue = new AdRevenueConfig(),
    Firebase = new FirebaseConfig
    {
        Crashlytics = new CrashlyticsConfig { ReportUncaughtExceptionsAsFatal = true },
        FirstVersion = new FirstVersionConfig { PlayerPrefsKey = "FirstVersion", PropertyName = "first_version" },
        InitialUserProperties = ReadAnalyticsProperties,
        RemoteConfig = new RemoteConfigConfig
        {
            Defaults = remoteDefaults,
            CacheHours = 12,
            Fields = remoteFields,
            OnApplied = snapshot => ApplyGameAbValues(snapshot)
        }
    },
    Attribution = new AttributionConfig
    {
        AppToken = adjustAppToken,
        Environment = AttributionEnvironment.Production,
        LogLevel = AttributionLogLevel.Info,
        CostDataEnabled = true,
        InitialUserProperties = ReadAdjustProperties,
        UserPropertyBindings = new List<AttributionUserPropertyBinding>
        {
            new AttributionUserPropertyBinding
            {
                PropertyName = "campaign",
                Field = AttributionField.Campaign,
                DefaultValue = "null"
            }
        },
        OnAttribution = info => ApplyAttribution(info)
    },
    OnStateChanged = state => ApplySdkState(state)
};
AdsManager.Init(config);

// 每局开始时更新, 展示请求会保留当时的快照.
AdsManager.UpdateGameContext(new AdShowContext { LevelId = "12", UnitId = "round-42", Flag = "normal" });
AdsManager.TryShowInterstitial("GameWin");
```

`Init` 返回 `true` 表示已受理启动请求。平台状态和库存需分别读取。通过 `AdsManager.State` 或 `AdsConfig.OnStateChanged` 读取 `FirebaseReady`、`RemoteConfigApplied`、`AttributionReady`、`MaxReady`、`CountryCode`、`ConsentFlowGeography`、`AppTrackingStatus` 和各平台错误原因。激励使用 `RewardedIds`，通过 `TryShowRewarded(placement, onResult)` 接收一次最终结果。默认启用本地统计和梯度加载失败退档。

### SDK 托管初始化

初始化由 `AdSdkRuntime` 按帧推进。Firebase 依赖检查和 Adjust 启动结果独立于 MAX 备货。Firebase 迟到成功时，默认广告出口尝试交付本次运行中已授权的[首轮决策与快照](#数据出口)。其他平台沿用原来的初始化进度。

| 时机 | SDK 执行内容 | 状态与失败处理 |
| --- | --- | --- |
| 第 0 帧 | 调用一次 `FirebaseApp.CheckAndFixDependenciesAsync()`，不等待结果 | 返回 `Available` 后依次配置 Crashlytics 致命异常开关、首次版本只写一次并写入用户属性，然后设置 Remote Config 默认值、拉取、激活、映射字段属性并调用一次 `OnApplied` |
| 第 +5 帧 | 调用一次 `Adjust.InitSdk` 并注册归因回调 | 初始化调用成功即 `AttributionReady=true`；`AppToken` 缺失或调用抛错时记录 `AttributionError`，MAX 仍按 +10 帧启动 |
| 第 +10 帧 | 先订阅 `OnSdkInitializedEvent`；MAX 已初始化则读取 `GetSdkConfiguration()` 复用，否则登记超时并调用一次 `InitializeSdk()` | 成功后保存 `CountryCode`、`ConsentFlowGeography` 和 iOS `AppTrackingStatus`；失败或超时记录 `MaxError`，迟到成功仍会更新状态 |
| MAX 就绪后 +5 帧 | 按配置创建隐藏的 Banner，开放活动流程并按格式首次选档和预加载 | 需要推理时读取一次宿主，此时可读取 MAX 发布的国家码。异步预测期间 Base 可以先加载 |

超时和次数均由配置驱动。`FirebaseConfig.DependencyTimeout` 默认 15 秒，`RemoteConfigConfig.FetchTimeout` 默认 10 秒，`AdsConfig.MaxInitializationTimeout` 默认 15 秒，小于等于零关闭对应超时。

| 状态字段 | 含义 |
| --- | --- |
| `FirebaseReady` | Firebase App 可用，默认远程埋点与 `FirebaseReporter` 开始生效 |
| `RemoteConfigApplied` | Remote Config 已应用远程值或回退默认值，`OnApplied` 只调用一次 |
| `AttributionReady` | 归因平台初始化调用成功 |
| `MaxReady` | MAX 返回有效配置，全屏流程已开放或即将开放首轮预加载 |
| `CountryCode`、`ConsentFlowGeography`、`AppTrackingStatus` | MAX 返回的规范化国家码、Consent Flow 地理区域与 iOS ATT 状态 |
| `FirebaseError`、`RemoteConfigError`、`AttributionError`、`MaxError` | 对应步骤的失败或降级原因，成功时为空 |

Remote Config 失败、无网络或超时都会回退到 `RemoteConfigConfig.Defaults` 构造的 `RemoteConfigSnapshot`，并保持广告与 Firebase 事件可用。本进程第一次非空归因回调会同步配置的 Firebase 用户属性、按旧口径发送一次 `ls_adjust_callback`，再调用 `OnAttribution`。

**Consent Flow** 是 MAX 自带的条款与隐私同意流程（Android Google UMP、iOS UMP/ATT），由 `ProjectSettings/AppLovinInternalSettings.json` 配置，在 `MaxSdk.InitializeSdk()` 后由 MAX 自动执行，不是 Firebase/Adjust 的分析采集开关。SDK 沿用初始化成功即可采集的规则。Firebase 依赖检查成功后自动采集与事件发送生效，Adjust 初始化成功后归因与事件生效；不新增分析同意弹层、`PlayerPrefs` 开关或停采调用，也不调用 `SetAnalyticsCollectionEnabled(false)`。

### 激励结果

`AdShowResult` 位于 `LSFramework.Ads.Flow.Show`。以复活为例，游戏在请求前锁定按钮，在 `onResult` 中恢复操作并处理结果。以下业务方法由游戏提供。

```csharp
// 被拦截时回调可能同步到达, 因此先锁定按钮.
SetReviveButtonEnabled(false);
AdsManager.TryShowRewarded("Revive", result =>
{
    SetReviveButtonEnabled(true);
    switch (result)
    {
        case AdShowResult.Rewarded:
            RevivePlayer();
            break;
        case AdShowResult.Dismissed:
            // 玩家提前关闭, 留在当前页面.
            break;
        case AdShowResult.Failed:
            ShowAdNotReady();
            break;
    }
}, rewardType: "revive");
```

| 结果 | 交付条件 |
| --- | --- |
| `Rewarded` | 收到本次展示的有效奖励，等展示结束后交付一次。奖励一经确认，后到的展示失败仍按已获奖处理 |
| `Dismissed` | 已确认展示并正常关闭，等到下一帧仍未收到匹配的奖励 |
| `Failed` | 未初始化、无效版位、格式停用、全屏忙、无库存，或未获奖时遇到展示失败、调用异常、未确认展示即关闭 |

`TryShowRewarded` 的返回值仅表示平台 `Show` 是否正常返回。发奖和页面恢复统一由 `onResult` 处理。MAX 先隐藏时，SDK 在隐藏当帧记录关闭和时长，再保留原会话到下一帧接收补奖。等待期间插屏和激励共用的全屏权仍被占用。SDK 释放展示权后通知游戏，结果回调中可以发起下一次展示。

### 游戏与 SDK 的交接

| 游戏操作 | SDK 行为 |
| --- | --- |
| 在 Unity 主线程调用 `Init(config)` | 按固定帧序启动 Firebase、Adjust、MAX。重复调用复用原运行时。Base 缺失只停用相应格式，重复或空梯度、分界数量错误或无效只使该格式退回 Base |
| 读取 `AdsManager.State` 或配置 `OnStateChanged` | 获取 Firebase、Remote Config、归因和 MAX 就绪状态、国家码、Consent Flow 地理区域、iOS ATT 状态及失败原因 |
| 进入关卡调用 `UpdateGameContext` | 每次进入生成新的 `UnitId`，同一关卡可沿用 `LevelId` 和 `Flag`。离开传 `null` 清空。单次展示传 `context` 可覆盖本次对局 |
| `IsInterstitialReady()` 或 `IsRewardedReady()` | 从主线程预览全屏权和实际库存，任一可用的梯度或 Base 都能返回 `true`。查询只读，允许重复调用 |
| `TryPreloadInterstitial()` 或 `TryPreloadRewarded()` | 发出新请求时返回 `true`，命中库存或复用在途请求时返回 `false` |
| 游戏按进度决定版位并调用 `TryShow` 系列方法 | 插屏通过 `onClose` 恢复操作。激励通过 `onResult` 区分获奖、提前关闭和失败，只有 `Rewarded` 才发奖 |
| `IsFullScreenBusy` | 读取全屏展示和单帧补奖期间的占用状态，供游戏管理计时；SDK 在提交时再次检查 |
| `ShowBanner()`、`HideBanner()` | 游戏按 AB、关卡和权益提交或撤销显示意图。实际显隐读 `IsBannerShowing`，界面预留高度读 `BannerHeight` |
| 切换前后台或退出 | 回到前台复核库存。失焦时 `FlushTracking()` 保存本地数据，退出时取消任务、解除平台绑定、关闭本地接收器。自定义 `Sink` 由游戏管理 |

### 展示提示与全屏互斥

插屏和激励都通过 `AdsManager` 展示。激励展示和等待补奖期间，`IsInterstitialReady()` 返回 `false`，实际调用 `TryShowInterstitial` 会记录 `FullScreenBusy` 并通知本次 `onClose`。插屏展示期间请求激励会收到 `Failed`。

1. 游戏根据关卡、购买状态和间隔确定一次有效的展示机会。用 `IsInterstitialReady()` 决定是否播放提示动画。启动中、格式停用、全屏忙或没有可用库存时返回 `false`。
2. 有提示时在动画结束后提交，无提示时立即提交。每次业务机会调用一次 `TryShowInterstitial(placement, onClose)`，SDK 在提交时重新选库存。无库存会记录 `NoInventory`，只查询后直接跳过会漏记这次机会。
3. 在 `onClose` 里恢复游戏。被拦截也会收到一次结束通知，可能在 `TryShowInterstitial` 返回前同步到达。返回值供记录是否已发起展示。

### Banner

`BannerConfig.AdUnitId` 为空时停用。Ant 采用底部居中、透明背景、宽 330、预留高 100、`MY_PLACEMENT` 与显示时刷新。高度供 HUD 布局使用，实际素材高度由 MAX 决定。MAX 就绪后第五帧创建隐藏视图，使用平台自动首载。创建前调用 `ShowBanner()` 会保存意图并返回 `false`，加载完成后仅在仍有显示意图时出现。`HideBanner()` 会撤销意图、停止刷新并隐藏。

首载或刷新遇到 `NetworkError`、`NetworkTimeout` 或 `NoNetwork` 时，若游戏仍要求显示，SDK 依次等待 2、4、8 秒重试。等待期间重复调用 `ShowBanner()` 会复用已排队的请求。隐藏、加载成功或退出会取消重试。其他错误、隐藏期间加载失败或自动重试耗尽后，下一次 `ShowBanner()` 可再次加载。

`BannerConfig.AutoRefreshOnShow` 默认为 `true`。显示时调用 `MaxSdk.StartBannerAutoRefresh`，隐藏时调用 `MaxSdk.StopBannerAutoRefresh`，正常刷新周期由 MAX 管理。当前集成的 MAX Android 13.7.1 优先使用平台下发的刷新间隔，内置回退值为 30 秒。相邻两次加载成功的时间差还受网络耗时和显隐时机影响。[MAX Unity 自动刷新接口](https://developers.applovin.com/en/max/unity/ad-formats/banner-and-mrec-ads/)

Banner 有独立的单元和收益通道，插屏或激励占用全屏权期间也可处理 Banner 回调。

## 接入预测

**配置有效梯度后，`AdsManager.Init(config)` 自动加载 `ecpm-v1`。** 资源随 SDK 安装，使用 `Resources/AdsManager/model.bytes`。启动时读取、解压和校验一次，激励与插屏共享模型，分别使用各自的价格历史、单元表和分界。两种格式都只有 Base 或分界无效时跳过加载。已设置 `config.Model` 时优先使用该委托，支持异步返回美元 eCPM。

用 `config.ModelContext` 返回 `LSFramework.Ads.Decision.Data.AdModelContext`，每轮只读一次。固定字段为 `Country`、`DeviceBrand`、`OsVersion`、`Language`，序列字段为 `InstallDays`、`ActiveDays7D`、`SessionSeconds`、`TodayPlayTime`。SDK 补齐格式与同格式广告历史。内置模型从 19 项候选中取地区、格式及 7 项历史。预测变化量加回最近一次实收价后得到美元 eCPM。[19 项特征说明](../Docs/Analyzes/PixelAntsColony-数据维度对齐.md)

### 配置双格式

下面的 `interIds` 和 `rewardedIds` 各自从 Base 开始，后续按实际梯度升序排列。每种格式有 N 个梯度就配 N−1 个正数分界。只提供 Base 时该格式跳过预测。游戏提供各自的单元、价格表和宿主特征。

```csharp
var config = new AdsConfig(
    rewardedIds: rewardedIds,
    interstitialIds: interIds,
    rewardedBoundaries: rewardedBoundaries,
    interstitialBoundaries: interBoundaries)
{
    ModelContext = ReadAdModelContext
};
AdsManager.Init(config);
```

| 常规轮可见状态 | 选档依据 | `ls_ad_request.predicted_value` |
| --- | --- | --- |
| 内置模型有同格式历史，最新展示已结算 | 预测美元 eCPM，等于分界时进高档 | 梯度请求记录预测价，包括零 |
| 最新展示待结算、资源损坏或推理失败 | 使用本轮冻结的最近一笔同格式已结算价格 | 省略，参考价见 `ls_ad_decision.reference_ecpm` |
| 内置模型首次启动无价格、统计关闭或没有有效分界 | 仅 Base | 省略 |

重启时先恢复历史，MAX 就绪后的首次备货、正常关闭和上探结束后的常规恢复分别开启新一轮。每轮最多预测一次，预测价 P 查出的常规档 N 在本轮固定，重试和退档沿用同一个决策。迟到收益只供后续读取。[上探规则](../Docs/Analyzes/AppLovin-MAX-广告变现策略总结.md#美国插屏主动上探)

### 更新内置模型

1. 按[训练指南](../Training/README.md#8-导出和反读验证)完成最终测试和反读。核对交付清单中的版本、特征、格式、目标、大小和 SHA-256。
2. 替换 [model.bytes](Runtime/Decision/Model/Resources/AdsManager/model.bytes) 的文件内容，保留 `.meta` 和 GUID。资源路径为 `AdsManager/model`，同一个游戏中的该路径需唯一。下一次 SDK 初始化时加载新版本。
3. 用本次导出的 `examples.json` 更新[测试对照样本](../Test/AI.Test/Decision/EcpmExamples.json)，同步核对[资源摘要和结构](../Test/AI.Test/Decision/EcpmModelReaderTest.cs)及依赖首版价格的用例。对照样本只在测试工程使用。重新运行[离线回归](../README.md)和 Unity 接入验证。

## 美国插屏实验

Ant 将单元和价格分界集中在游戏的 `AntAdUnits.Create()`。Android 插屏使用 Base、P5 至 P95 十档与九个分界。预测价 7 落在 `[6.856, 10.1298)`，对应 P15。iOS 插屏与双端激励只配 Base。数值来自[美国插屏单元表](../Docs/Analyzes/AppLovin-MAX-广告变现策略总结.md#美国插屏单元表)。

```csharp
// 仅在 Android 传入这套十档单元, 按本轮实际国家判断能否上探.
config.InterstitialIds = androidInterstitialIds;
config.InterstitialBoundaries = androidBoundaries;
config.ModelContext = ReadAdModelContext;
config.InterstitialProbe.ConfirmAscendingFloors = country => country == "US";
config.InterstitialProbe.Enabled = true;
```

以上配置写入已有初始化流程，所有配置准备好后统一调用一次 `Init`。首测前需要对照 MAX 后台核实梯度实际底价递增。其他地区按常规流程选档。运行中关闭 `config.InterstitialProbe.Enabled` 后，下一次备货、回前台或展示时结束未消费的上探，已提交的会话继续结算。

`InterstitialProbe.Enabled` 与 `RewardedProbe.Enabled` 默认分别关闭。自定义梯度时，给对应格式的 `ConfirmAscendingFloors` 绑定本地判断，输入为本轮规范化地区，只有该地区参加实验且这套梯度的实际底价严格递增时才返回 `true`。激励使用自己的 `RewardedIds` 和 `RewardedBoundaries`。配置缺失、地区未知或确认异常时走常规路径。

上探依赖 `Tracking.LocalStatistics` 的同格式展示和结算记录。首轮常规备货。确认展示正常关闭后，先用预测价 P 固定 `N = Tier(P)`。最近三次同格式确认展示须均为普通展示、都已结算、30 分钟内满足 `A > B > C > 0` 且首尾跌幅至少 20%。用最新实收 C 算 `S = C × 1.25`，`H = min(Tier(S), N + 1)`。只有 `H > N`、Base 就绪、没有其他梯度且两档都可请求时才允许上探。

额度按安装和格式独立计算。距上次高档发单至少 30 分钟，上轮结束后新增三次普通展示，滚动 24 小时最多三次。仅 H 取得加载权时登记一次。H 失败后的 N 仍使用首次预测的 P，第二笔梯度失败后只用 Base。等待异步预测或梯度时允许 Base 垫播，换轮后旧预测失效。

例如实收 `8 → 6.5 → 5.6`，判定价为 7。预测为 6 时，常规 P5 可上探 P15。预测为 7 时，常规 P15 已达到判定档，跳过上探。预测缺失或无效时只走常规回退。

## 插屏和激励的加载与展示

每种格式每轮最多发两笔梯度请求，重试和补货也计入。Base 独立常备，允许与一笔梯度并行。只有当前梯度明确加载失败、无填充或加载调用抛错，才尝试下一档。

| 路径 | 首次请求 | 首次加载失败 | 再次加载失败 |
| --- | --- | --- | --- |
| 常规，默认开启 `LowerOnLoadFailure` | 预测档，例如 P95 | 仅退相邻一档 P85。P5 失败直接用 Base | 使用 Base |
| 常规，显式设为 `false` | 预测档 | 可重试时同档最多重试一次 | 使用 Base |
| 主动上探 | 上探档 H，例如 P15 | 仅在首次机会绑定前、上探仍有效时回到本轮原常规档 N，例如 P5 | 使用 Base |

梯度在途时，本次展示直接尝试 Base。Base 关闭、手动预加载、回前台或上探到期后，SDK 继续等原请求。迟到成功的库存留给后续机会，旧请求失败才执行最新一轮的备货需求。两份库存都就绪且 MAX 单次美元估值有效时优先较高者，估值相同或缺失时优先梯度。先选的库存复核未通过时再试另一份。每次机会最多提交一次 `Show`。[备货与展示流程图](../Docs/Layers/Flow.md)

## 数据出口

### 宿主展示回调

初始化前为 `config.Tracking.OnShowEvent` 指定 `Action<AdEvent>`。该订阅与默认七点位或自定义 `Tracking.Sink` 并行，每次通知前单独检查 `Tracking.CanSend`。授权关闭期间的事件直接丢弃。业务回调异常由 `AdTracker` 隔离。`AdEvent` 和 `AdEventType` 位于 `LSFramework.Ads.Tracking.Events`。

| `EventType` | 游戏可使用的 `Data` 字段 | 交付条件 |
| --- | --- | --- |
| `ShowSucceeded` | `LoadId`、`ShowId`、`AdUnitId`、`Placement`、`ShowContext` | 首次确认展示时固定本次业务关联 |
| `ShowClicked` | 上述关联、从 1 开始的 `ClickIndex`、`ShowDurationMs` | 确认后至结束前每次点击，时长从确认展示算起 |
| `ShowClosed` | 上述关联、`ShowDurationMs` | 已确认展示的首次正常关闭，时长可为 0 |
| `RevenuePaid` | 上述关联、`RevenueId`、`RevenueUsd`、`Network`、`Precision` | 确认展示和首笔可归属的实收均到达，允许真实零值与关闭后到账 |

`LoadId` 对应实际库存的 `ad_unique_id`。游戏可将点击和关闭映射到自己的 `ls_ad_click`、`ls_ad_hidden`，用 `RevenuePaid` 接渠道归因和业务收入累计。SDK 的 `ad_impression` 由七点位出口统一发送一次。插屏 `onClose` 和激励 `onResult` 独立于统计授权及订阅。[事件字段与归属](../Docs/Analyzes/广告埋点对接.md#游戏侧展示订阅)

### 七个自动上报点位

展示提交、提交后失败及已归属收益分别保留本次展示的 `decision_id` 和库存来源的 `load_decision_id`。异步预测期间 Base 可以先加载或展示，按当时已知的来源填写关联键。换轮或退出后丢弃旧预测。展示机会还记录本轮是否首次选库存、实际复核结果和基准兜底原因。

激励最终结果与实收分别结算。实收取原会话首笔有效金额，含真实零元。早到金额等平台确认展示后结算，未确认就关闭或失败时清除。确认后即使已经换轮，迟到收入仍归原机会。[双格式公开入口验收](../Docs/Analyzes/插屏主动上探V1任务表.md#138-离线验收结果)

`Tracking.LocalStatistics` 默认开启。SDK 在 `Application.persistentDataPath/AdsStatistics/` 下分别保存 `INTER.json` 和 `REWARDED.json`，本地统计存档首版为 `Version=1`。启动时按格式恢复，缺少有效存档的格式从空历史开始，收到新数据后写入首版结构。

`AdsManager.Statistics.Read(AdFormat.INTER)` 和 `Read(AdFormat.REWARDED)` 分别返回对应格式的快照。`RecentShows` 按确认展示倒序返回最近三笔，`IsSettled` 区分待结算和已收零元。`RecentEcpm` 取最近十笔已结算价格。切换国家时继续使用同格式历史。

激励展示时可直接传 `AdsManager.TryShowRewarded("Booster", onResult, rewardType: "magic")`。沿用当前对局，`rewardType` 仅覆盖本次展示的 `AdShowContext.RewardType`。插屏和未提供奖励类型的激励不发送 `reward_type`。`ad_platform` 固定为 `AppLovin`，格式读取 `ad_format`。

`AdsManager.Init(config)` 默认自动绑定七个广告点位。每轮正式选档发送 `ls_ad_decision` 和 `ls_ad_snapshot`，真实加载发送 `ls_ad_request` 和 `ls_ad_load`，每次业务展示请求及其状态变化发送 `ls_ad_opportunity`。`ls_fail_display` 记录无库存或提交后失败。可归属的 MAX 收益只发送一次 `ad_impression`，沿用原展示的 `show_id` 和真实库存的 `ad_unique_id`。

游戏决定是否采集 `ls_ad_show` 等业务事件。调用 `AdsManager.Init(config)` 后，游戏可在 Unity 主线程调用 `FirebaseReporter.LogEvent`；实际发送仍由 SDK 校验 Firebase 与宿主附加条件。默认 `FirebaseReady=true` 即允许采集，不新增分析同意开关。下例演示游戏只在 `GameWin` 插屏成功发起时记录一次业务事件。把上文的展示调用替换为以下代码，每次机会只调用一次展示接口。

```csharp
using System.Collections.Generic;
using LSFramework.Ads;
using LSFramework.Ads.Tracking.Firebase;

// 游戏决定本次是否展示插屏. 平台 Show 正常返回后, 按游戏的统计口径记录本次请求.
const string placement = "GameWin";
if (AdsManager.TryShowInterstitial(placement))
{
    FirebaseReporter.LogEvent("ls_ad_show", new Dictionary<string, object>
    {
        ["ad_format"] = AdFormat.INTER.ToString(),
        ["placement"] = placement,
        ["is_ready"] = true
    });
}
```

`TryShowInterstitial` 和 `TryShowRewarded` 返回 `false` 的原因包括无库存、全屏忙、格式停用、启动中或平台调用抛错。分析无库存时取 `ls_ad_opportunity` 的 `rejected` 且 `reject_reason=NoInventory`，确认展示时取 `displayed`。

公共入口由 `AdsManager` 绑定到 `UnityFirebaseReporter`，每次发送前检查 `FirebaseReady` 与 `Tracking.CanSend`。自定义 `Tracking.Sink` 接管七点位及补充收入，游戏主动调用 `FirebaseReporter.LogEvent` 和 `SetUserProperty` 仍使用公共入口。

**首轮决策与快照**由默认广告出口按格式处理。Firebase 已就绪时即时投递。若首次正式选档时依赖检查仍未成功且 `Tracking.CanSend` 允许，SDK 在内存中暂存该格式的一组 `ls_ad_decision` 与 `ls_ad_snapshot`，插屏和激励合计最多两组。首次就绪时逐条复查授权，沿用原 `decision_id`、`decision_time_ms` 和快照参数尝试一次。授权被拒或进程退出时丢弃对应记录。其他轮次、请求、加载、展示、收益和游戏事件按发生时的条件即时处理。[启动回归](../Test/AI.Test/Tracking/StartupDecisionTest.cs)

`ModelContext.Country` 可传二字码、三字码、英文名或简体中文名。模型与 `decision_country` 共用规范化地区代码，例如 `United States`、`USA` 和 `美国` 都转为 `US`。跳过推理或未知时填 `UNKNOWN`。策略与配置版本可通过 `Tracking.PolicyVersion`、`Tracking.ConfigVersion` 传入。

`Tracking.CanSend` 默认返回 `true`，仅是宿主附加过滤扩展点，不承担 Firebase 就绪判断。SDK 不新增分析同意弹层、持久化开关或停采调用，不修改 Firebase 全局自动采集配置；广告个性化同意由 MAX Consent Flow 与 CMP/ATT 处理。配置 `Tracking.Sink` 会替换整个默认广告出口，由自定义接收器负责发送条件与收益去重。本地历史与明细分别由 `LocalStatistics` 和 `LocalFiles` 控制。

如需自定义发送方法并使用 SDK 的七点位映射，在初始化前设置 `config.Tracking.Sink = new FirebaseEventSink(log)`。`log` 接收事件名和参数字典，包括已归属的 `ad_impression`。也可以直接实现 `IAdEventSink` 消费内部事件。自定义出口负责授权和收益去重。[事件分发流程](../Docs/Layers/Tracking.md)

### 收入与归因

- 默认出口仅对可归属的实收发送 `ad_impression`，真实零值有效。全屏通过 `LoadId` 关联原库存，提前收入按原回调毫秒入账，迟到或重复回调须通过单元、版位、素材和渠道核对。存在多个可能会话时只留未归属诊断。
- Banner 按本次已展示素材的首次有效收入发送 `ad_format=BANNER`，只含平台、单元、渠道、版位、金额和币种。自定义 `Tracking.Sink` 需要同时实现 `LSFramework.Ads.Tracking.IBannerRevenueSink` 才能接收 Banner 收益。
- Ant 设置 `AdsConfig.Revenue = new AdRevenueConfig()`，同一笔收入可派生逐笔的 `Ad_Impression_Revenue` 及 Adjust 正收入。前一补充点位调用获受理后，全屏与 Banner 正收入共用 `tmp_value` 余额，达到 0.01 USD 时用 `Total_Ads_Revenue_001` 交付本轮全额并清零内存和存档。配置留空只使用标准出口。
- 通关通过 `FirebaseReporter.TrackAttributionEvent(name, level)` 调用，游戏在 `AttributionConfig.ResolveEventToken` 中映射事件。SDK 沿用 `adjust_event_sent_` 存档前缀，成功投递后去重，失败可以重试。

## 决策快照与本地调试

`ls_ad_snapshot` 使用 `snapshot_version=1`，与 `ls_ad_decision` 在同一次选档生成。`model_version` 自动取已加载文件的版本，内置资源读取失败记 `UNKNOWN`。使用自定义 `config.Model` 时取选档开始时的 `Tracking.ModelVersion`，缺省为 `UNKNOWN`。

在 Firebase 项目中启用 Analytics 到 BigQuery 的导出。[训练端](../Training/README.md) 通过相同 `decision_id` 关联决策和快照，恢复当时的 19 项模型输入、同格式近期展示和两段库存。[七个点位的逐项参数](../Docs/Analyzes/广告埋点对接.md)

`Tracking.LocalFiles` 在编辑器和开发包默认开启，正式包默认关闭。开启后，`Application.persistentDataPath/AdsTracking/` 每次启动首次写入新建 JSONL v1 分卷。`DecisionSelected` 的 `PredictionInput` 和 `Adopted` 分别供核对预测前与采用时状态。完整候选中的 `FloorUsd` 由游戏按需提供。调试文件留在设备，关闭后快照仍自动上报。

本地明细开启时，默认出口在 Firebase 广告事件调用成功返回后，另以 `Firebase event=...` 记录事件名、可用格式和匿名关联键，供 [AdsMonitor](../Docs/Tools/AdsMonitor.md) 逐笔核对。自定义 `Tracking.Sink` 由接收方提供自己的调用日志。普通游戏事件、业务参数、请求响应和预测输入均排除在此日志之外。

[构建脚本](../Tool/AdsMonitor/build-release.ps1) 的 `-LocalFiles` 为本次 Player 编译传入 `ADS_MANAGER_LOCAL_FILES`，让独立的 `_Monitor_` 观测包默认开启明细。宿主显式设置 `Tracking.LocalFiles` 时以宿主为准。测试流量标记继续根据 `Tracking.IsTest`、编辑器与开发包状态判断。
