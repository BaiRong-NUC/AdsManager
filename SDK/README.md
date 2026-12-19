# AdsManager

本文按当前源码说明游戏接口。激励单回调处于未发布状态，安装示例中的 `v1.0.0` 是此前的测试快照。[变更记录](CHANGELOG.md)

## 安装

### Ant 本地联调

Ant 已在 `Assets` 安装 MAX、Firebase 和 EDM4U。联调当前源码时，在 Unity 的 **Window → Package Manager → + → Install package from disk** 选择 [SDK/Runtime/package.json](Runtime/package.json)。这个入口直接编译本地源码，复用游戏的插件。修改 SDK 后回到 Unity 刷新即可。

Ant 测试分支的 `Packages/manifest.json` 在 `dependencies` 中使用以下条目。路径从游戏的 `Packages/` 目录算起，两个仓库位置变化时重新选择本地清单。

```text
"com.lsframework.ads": "file:../../../../../C#/AdsManager/SDK/Runtime"
```

在 `Packages/packages-lock.json` 中核对 `com.lsframework.ads` 的 `source` 为 `local`、`depth` 为 `0`、`dependencies` 为空对象。联调时 Unity 编译本地工作区中的文件，包括未提交的修改。

### Git 安装

打开 Unity 的 **Window → Package Manager → + → Install package from git URL**。根据项目的插件位置选择下方一个地址。两种入口均使用 `com.lsframework.ads`，包含同一份运行时代码、程序集和内置模型。Gitee 使用 HTTPS，阿里云 Codeup 使用已配置仓库读取权限的 SSH 密钥。

#### 项目已通过 Assets 安装插件

Ant 在 `Assets/MaxSdk`、`Assets/Firebase` 和 `Assets/ExternalDependencyManager` 中已有下表所列插件。`?path=/Runtime` 直接复用游戏的 `MaxSdk.Scripts` 和 `Firebase.Analytics.dll`，无需重复安装。

```text
https://gitee.com/BaiRong-NUC/AdsManager.git?path=/Runtime#v1.0.0
ssh://git@codeup.aliyun.com/67ce6fd9e77e9167fa2fc500/admanager/AdsManager.git?path=/Runtime#v1.0.0
```

#### 新项目或使用 UPM 管理插件的项目

[包清单](package.json)声明 MAX 和 Firebase Analytics 两项直接依赖。首次接入时，按下表顺序下载缺少的官方 `.tgz`，用 **Install package from tarball** 逐项安装。Unity 通过项目清单引用本地包，安装后保留这些文件。团队成员和构建机应使用项目约定的相对路径。

| 顺序 | 依赖 | 官方安装包 |
| --- | --- | --- |
| 1 | External Dependency Manager for Unity | [1.2.190](https://dl.google.com/games/registry/unity/com.google.external-dependency-manager/com.google.external-dependency-manager-1.2.190.tgz) |
| 2 | Firebase App | [13.4.0](https://dl.google.com/games/registry/unity/com.google.firebase.app/com.google.firebase.app-13.4.0.tgz) |
| 3 | Firebase Analytics | [13.4.0](https://dl.google.com/games/registry/unity/com.google.firebase.analytics/com.google.firebase.analytics-13.4.0.tgz) |
| 4 | AppLovin MAX | [9.7.1](https://unity.packages.applovin.com/com.applovin.mediation.ads/-/com.applovin.mediation.ads-9.7.1.tgz) |

也可以用 PowerShell 7.2 或更高版本运行[依赖下载脚本](../Tool/AI.Scripts/Get-AdsDependencies.ps1)，一次下载并校验全部四个包。已安装这些 UPM 包的项目直接添加下列任一 Git 地址。

```text
https://gitee.com/BaiRong-NUC/AdsManager.git#v1.0.0
ssh://git@codeup.aliyun.com/67ce6fd9e77e9167fa2fc500/admanager/AdsManager.git#v1.0.0
```

`#v1.0.0` 固定版本。跟随发布分支时将后缀改为 `#upm`，在 Package Manager 中更新 Git 依赖后核对 `Packages/packages-lock.json` 中的 `hash`。

### 完整 SDK 包

需要离线导入时，将 `AdsManager-1.0.0.zip` 解压到包含 `Assets`、`Packages` 和 `ProjectSettings` 的项目根目录。Unity 从 `Packages/` 识别 AdsManager 和四个内嵌依赖包。每个插件只保留一份。

### 项目配置

游戏使用自定义程序集时添加 `AdsManager` 引用。配置 MAX SDK Key、广告网络、Firebase 平台配置文件及用户授权。移动端原生依赖由 EDM4U 和平台构建工具解析。若游戏已启动 MAX，在其初始化成功后调用 `AdsManager.Init(config)` 即可直接开始备货。

## 初始化与展示

在 Firebase 已就绪且允许采集后，从 Unity 主线程调用。上线前停用游戏里针对同一批广告的重复埋点，特别是 MAX 收益回调。

```csharp
using LSFramework.Ads;
using LSFramework.Ads.Flow.Show;

// 在同一份配置中填入插屏和激励各自的基准单元 ID. 未配置的格式停用.
var config = new AdsConfig(
    rewardedIds: new[] { "rewarded-base-id" },
    interstitialIds: new[] { "interstitial-base-id" });
AdsManager.Init(config);

// 每局开始时更新, 展示请求会保留当时的快照.
AdsManager.UpdateGameContext(new AdShowContext { LevelId = "12", UnitId = "round-42", Flag = "normal" });
AdsManager.TryShowInterstitial("GameWin");
```

`Init` 返回成功表示已接受启动请求，库存还需等待 MAX 加载。激励使用 `RewardedIds`，通过 `TryShowRewarded(placement, onResult)` 接收一次最终结果。默认启用本地统计和梯度加载失败退档。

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
| 在 Unity 主线程调用 `Init(config)` | 启动期间重复调用复用原配置。单元列表为空的格式停用 |
| 进入关卡调用 `UpdateGameContext` | 每次进入生成新的 `UnitId`，同一关卡可沿用 `LevelId` 和 `Flag`。离开传 `null` 清空。单次展示传 `context` 可覆盖本次对局 |
| `IsInterstitialReady()` 或 `IsRewardedReady()` | 从主线程预览全屏权和实际库存，任一可用的梯度或 Base 都能返回 `true`。查询只读，允许重复调用 |
| `TryPreloadInterstitial()` 或 `TryPreloadRewarded()` | 发出新请求时返回 `true`，命中库存或复用在途请求时返回 `false` |
| 游戏按进度决定版位并调用 `TryShow` 系列方法 | 插屏通过 `onClose` 恢复操作。激励通过 `onResult` 区分获奖、提前关闭和失败，只有 `Rewarded` 才发奖 |
| 切换前后台或退出 | 回到前台复核库存。失焦时 `FlushTracking()` 保存本地数据，退出时取消任务、解除平台绑定、关闭本地接收器。自定义 `Sink` 由游戏管理 |

### 展示提示与全屏互斥

插屏和激励都通过 `AdsManager` 展示。激励展示和等待补奖期间，`IsInterstitialReady()` 返回 `false`，实际调用 `TryShowInterstitial` 会记录 `FullScreenBusy` 并通知本次 `onClose`。插屏展示期间请求激励会收到 `Failed`。

1. 游戏根据关卡、购买状态和间隔确定一次有效的展示机会。用 `IsInterstitialReady()` 决定是否播放提示动画。启动中、格式停用、全屏忙或没有可用库存时返回 `false`。
2. 有提示时在动画结束后提交，无提示时立即提交。每次业务机会调用一次 `TryShowInterstitial(placement, onClose)`，SDK 在提交时重新选库存。无库存会记录 `NoInventory`，只查询后直接跳过会漏记这次机会。
3. 在 `onClose` 里恢复游戏。被拦截也会收到一次结束通知，可能在 `TryShowInterstitial` 返回前同步到达。返回值供记录是否已发起展示。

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

重启恢复历史后可以直接预测。初始化、正常关闭和上探结束后的常规恢复分别开启新一轮。每轮最多预测一次，预测价 P 查出的常规档 N 在本轮固定，重试和退档沿用同一个决策。迟到收益只供后续读取。[上探规则](../Docs/Analyzes/AppLovin-MAX-广告变现策略总结.md#美国插屏主动上探)

### 更新内置模型

1. 按[训练指南](../Training/README.md#8-导出和反读验证)完成最终测试和反读。核对交付清单中的版本、特征、格式、目标、大小和 SHA-256。
2. 替换 [model.bytes](Runtime/Decision/Model/Resources/AdsManager/model.bytes) 的文件内容，保留 `.meta` 和 GUID。资源路径为 `AdsManager/model`，同一个游戏中的该路径需唯一。下一次 SDK 初始化时加载新版本。
3. 用本次导出的 `examples.json` 更新[测试对照样本](../Test/AI.Test/Decision/EcpmExamples.json)，同步核对[资源摘要和结构](../Test/AI.Test/Decision/EcpmModelReaderTest.cs)及依赖首版价格的用例。对照样本只在测试工程使用。重新运行[离线回归](../README.md)和 Unity 接入验证。

## 美国插屏实验

在参与首测的游戏版本中，给 `config.ModelContext` 绑定游戏现有的输入读取方法，初始化前调用 `config.UseUsInterstitialExperiment()`。该方法在 Android 装入 [Base 和十档插屏 ID、九个分界](../Docs/Analyzes/AppLovin-MAX-广告变现策略总结.md#美国插屏单元表)，并按已提供的档位顺序为 `US` 开启插屏上探。价格 `7` 落在 `[6.856, 10.1298)`，对应 P15 单元 `7d4c0e226ab22057`。

```csharp
// 在首测版本的现有初始化代码中加入预设调用. ReadAdModelContext 由游戏提供, 返回本轮真实国家等特征.
config.ModelContext = ReadAdModelContext;
config.UseUsInterstitialExperiment();
AdsManager.Init(config);
```

预设按提供的 P5 至 P95 顺序确认美国梯度递增。启用前请核对 MAX 后台这十个 ID 的实际底价次序。其他地区沿用常规选档。运行中设置 `config.InterstitialProbe.Enabled = false` 后，下一次备货、回前台或展示时结束未消费的上探，已提交的会话继续结算。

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

游戏决定是否采集 `ls_ad_show` 等业务事件。初始化成功后，游戏可在 Unity 主线程调用 `FirebaseReporter.LogEvent`。下例演示游戏只在 `GameWin` 插屏成功发起时记录一次业务事件。把上文的展示调用替换为以下代码，每次机会只调用一次展示接口。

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

公共入口复用 `Tracking.CanSend`，业务参数由游戏传入。未初始化、退出后或未授权时丢弃事件。自定义 `Tracking.Sink` 只替换广告出口，游戏主动调用的 `FirebaseReporter.LogEvent` 仍直接走公共入口。

`ModelContext.Country` 可传二字码、三字码、英文名或简体中文名。模型与 `decision_country` 共用规范化地区代码，例如 `United States`、`USA` 和 `美国` 都转为 `US`。跳过推理或未知时填 `UNKNOWN`。策略与配置版本可通过 `Tracking.PolicyVersion`、`Tracking.ConfigVersion` 传入。

动态授权可在初始化前设置 `config.Tracking.CanSend = () => firebaseReady && consentGranted`，拒绝时丢弃当前事件。SDK 不修改 Firebase 全局采集配置。配置 `Tracking.Sink` 会替换整个默认远程出口，授权检查由自定义接收器负责。本地历史与明细分别由 `LocalStatistics` 和 `LocalFiles` 控制。

如需自定义发送方法并使用 SDK 的七点位映射，在初始化前设置 `config.Tracking.Sink = new FirebaseEventSink(log)`。`log` 接收事件名和参数字典，包括已归属的 `ad_impression`。也可以直接实现 `IAdEventSink` 消费内部事件。自定义出口负责授权和收益去重。[事件分发流程](../Docs/Layers/Tracking.md)

## 决策快照与本地调试

`ls_ad_snapshot` 使用 `snapshot_version=1`，与 `ls_ad_decision` 在同一次选档生成。`model_version` 自动取已加载文件的版本，内置资源读取失败记 `UNKNOWN`。使用自定义 `config.Model` 时取选档开始时的 `Tracking.ModelVersion`，缺省为 `UNKNOWN`。

在 Firebase 项目中启用 Analytics 到 BigQuery 的导出。[训练端](../Training/README.md) 通过相同 `decision_id` 关联决策和快照，恢复当时的 19 项模型输入、同格式近期展示和两段库存。[七个点位的逐项参数](../Docs/Analyzes/广告埋点对接.md)

`Tracking.LocalFiles` 在编辑器和开发包默认开启，正式包默认关闭。开启后，`Application.persistentDataPath/AdsTracking/` 每次启动首次写入新建 JSONL v1 分卷。`DecisionSelected` 的 `PredictionInput` 和 `Adopted` 分别供核对预测前与采用时状态。完整候选中的 `FloorUsd` 由游戏按需提供。调试文件留在设备，关闭后快照仍自动上报。
