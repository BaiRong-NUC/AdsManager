# AdsManager 1.0.0

## 安装

1. 在游戏的 Package Manager 配置 AppLovin 注册表 `https://unity.packages.applovin.com`，范围 `com.applovin.mediation`。确保能解析 External Dependency Manager，例如通过 `https://package.openupm.com` 的 `com.google.external-dependency-manager` 范围。
2. 从 [Google 官方归档](https://developers.google.com/unity/archive)安装 Firebase App 与 Analytics 12.8.0 的 UPM `.tgz` 包，先装 App。已通过 Assets 导入的同名库须先处理重复依赖。按游戏的 Firebase 项目配置 Android 或 iOS 平台文件，并配置 MAX SDK Key 和广告网络。
3. 用 Package Manager 的 **Add package from disk** 选择本目录的 `package.json`，或在 Git 仓库地址末尾添加 `?path=/SDK`。包依赖 MAX 8.7.1 和 Firebase Analytics 12.8.0。使用自定义程序集的游戏需引用 `AdsManager`。

## 初始化与展示

在 Firebase 已就绪且允许采集后，从 Unity 主线程调用。上线前停用游戏里针对同一批广告的重复埋点，特别是 MAX 收益回调。

```csharp
using LSFramework.Ads;
using LSFramework.Ads.Flow.Show;

// 启动时替换为实际单元 ID. 未配置的格式停用.
var config = new AdsConfig { InterstitialIds = new[] { "base-id" } };
AdsManager.Init(config);

// 每局开始时更新, 展示请求会保留当时的快照.
AdsManager.UpdateGameContext(new AdShowContext { LevelId = "12", UnitId = "round-42", Flag = "normal" });
AdsManager.TryShowInterstitial("GameWin");
```

`Init` 返回成功表示已接受启动请求，库存还需等待 MAX 加载。激励使用 `RewardedIds` 和 `TryShowRewarded(placement, onReward, onClose)`，仅在 `onReward` 发奖。无模型只加载基准。默认启用本地统计和梯度加载失败退档。

## 接入预测

在 `Init` 前设置 `config.Model` 和价格分界。用 `config.ModelContext` 返回 `LSFramework.Ads.Decision.Data.AdModelContext`，每次推理只读一次。固定字段为 `Country`、`DeviceBrand`、`OsVersion`、`Language`，序列字段为 `InstallDays`、`ActiveDays7D`、`SessionSeconds`、`TodayPlayTime`。格式与同格式广告历史由 SDK 补齐。旧接口迁移见[更新记录](CHANGELOG.md)。

## 数据出口

激励展示时可直接传 `AdsManager.TryShowRewarded("Booster", onReward, onClose, rewardType: "magic")`。沿用当前对局，`rewardType` 仅覆盖本次展示的 `AdShowContext.RewardType`。插屏和未提供奖励类型的激励不发送 `reward_type`。`ad_platform` 固定为 `AppLovin`，格式读取 `ad_format`。

游戏自定义事件在 `AdsManager.Init(config)` 成功返回后，从 Unity 主线程调用，无需创建接收器：

```csharp
using System.Collections.Generic;
using LSFramework.Ads.Tracking.Firebase;

FirebaseReporter.LogEvent("ls_booster_click", new Dictionary<string, object>
{
    ["level_id"] = "12",
    ["booster_type"] = "magic"
});
```

公共入口复用 `Tracking.CanSend`，不自动附加对局参数。未初始化、退出后或未授权时丢弃事件。自定义 `Tracking.Sink` 只替换广告出口，不接收游戏主动调用的 `FirebaseReporter.LogEvent`。不要再次手动发送 SDK 已经上报的广告事件。

默认自动映射 `ls_ad_request`、`ls_ad_load`、`ls_ad_show`、`ls_fail_display` 和 `ad_impression`。仅在 MAX 回调收益可归属时计收，携带实际库存的 `ad_unique_id` 和可用的 `flag`。同名事件不会自动合并。

需要决策和展示机会时，在 `AdsManager.Init(config)` 之前开启扩展点位。`ls_ad_decision` 每轮正式选档时发送一次，`ls_ad_opportunity` 按 `show_id` 关联该次展示的各阶段。`decision_country` 取本轮推理已经读取的 `ModelContext.Country`，建议传 `US`、`JP` 等国家代码，未读取或未知时填 `UNKNOWN`。按格式共用单元表时无需逐国配置。

```csharp
// 使用本次实际发布的策略和单元配置版本.
config.Tracking.EnableStrategyEvents = true;
config.Tracking.PolicyVersion = "v1";
config.Tracking.ConfigVersion = "units-1";
```

使用自定义 `Tracking.Sink` 时，游戏负责将需要的事件交给 `FirebaseEventSink` 和 `FirebaseStrategyEventSink`。后者仅投递两个扩展事件，构造时传入授权后的发送方法，例如 `FirebaseReporter.LogEvent`。扩展开关只控制点位和标量摘要，选档策略单独接入。

动态授权可在初始化前设置 `config.Tracking.CanSend = () => firebaseReady && consentGranted`，拒绝时丢弃当前事件。SDK 不修改 Firebase 全局采集配置。配置 `Tracking.Sink` 会替换整个默认远程出口，授权检查由自定义接收器负责。本地历史与明细分别由 `LocalStatistics` 和 `LocalFiles` 控制。
