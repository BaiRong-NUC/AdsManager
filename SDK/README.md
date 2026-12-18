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

展示提交、提交后失败及已归属收益分别保留本次展示的 `decision_id` 和库存来源的 `load_decision_id`。发单时还在等待模型返回的基准没有来源决策 ID。展示机会还记录本轮是否首次选库存、实际复核结果和基准兜底原因。奖励、关闭和收益各按自己的回调记录。

`Tracking.LocalStatistics` 默认开启。SDK 在 `Application.persistentDataPath/AdsStatistics/` 下分别保存 `INTER.json` 和 `REWARDED.json`，本地统计存档首版为 `Version=1`。启动时按格式恢复，缺少有效存档的格式从空历史开始，收到新数据后写入首版结构。

`AdsManager.Statistics.Read(AdFormat.INTER)` 和 `Read(AdFormat.REWARDED)` 分别返回对应格式的快照。`RecentShows` 按确认展示倒序返回最近三笔，`IsSettled` 区分待结算和已收零元。`RecentEcpm` 取最近十笔已结算价格。切换国家时继续使用同格式历史。

激励展示时可直接传 `AdsManager.TryShowRewarded("Booster", onReward, onClose, rewardType: "magic")`。沿用当前对局，`rewardType` 仅覆盖本次展示的 `AdShowContext.RewardType`。插屏和未提供奖励类型的激励不发送 `reward_type`。`ad_platform` 固定为 `AppLovin`，格式读取 `ad_format`。

`AdsManager.Init(config)` 默认自动绑定六个广告点位。每轮正式选档发送 `ls_ad_decision`，真实加载发送 `ls_ad_request` 和 `ls_ad_load`，每次业务展示请求及其状态变化发送 `ls_ad_opportunity`。`ls_fail_display` 记录无库存或提交后失败。可归属的 MAX 收益只发送一次 `ad_impression`，沿用原展示的 `show_id` 和真实库存的 `ad_unique_id`。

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

`ModelContext.Country` 可传二字码、三字码、英文名或简体中文名。模型与 `decision_country` 共用规范化地区代码，例如 `United States`、`USA` 和 `美国` 都转为 `US`。跳过推理或未知时填 `UNKNOWN`。策略与配置版本可通过 `Tracking.PolicyVersion`、`Tracking.ConfigVersion` 传入。默认接入只需正常初始化和调用展示接口。已有独立策略上报的项目可以在初始化前设置 `Tracking.EnableStrategyEvents = false` 避免重复投递。

动态授权可在初始化前设置 `config.Tracking.CanSend = () => firebaseReady && consentGranted`，拒绝时丢弃当前事件。SDK 不修改 Firebase 全局采集配置。配置 `Tracking.Sink` 会替换整个默认远程出口，授权检查由自定义接收器负责。本地历史与明细分别由 `LocalStatistics` 和 `LocalFiles` 控制。

## 训练明细

如需同步收集训练数据，在初始化前将宿主实现的 `IAdDecisionSnapshotSink` 赋给 `config.Tracking.TrainingSink`，六个默认广告点位继续自动发送。下例中的 `saveLine` 由游戏提供，用于将每条 JSON 交给自己的存储或传输服务。

```csharp
using System;
using LSFramework.Ads.Storage.Tracking;
using LSFramework.Ads.Tracking;
using LSFramework.Ads.Tracking.Events;

public sealed class GameTrainingSink : IAdDecisionSnapshotSink
{
    private readonly Action<string> _saveLine; // 游戏的训练明细写入方法.

    /// <summary>绑定游戏在后台使用的写入方法.</summary>
    /// <param name="saveLine">接收单条 JSON 的方法, 每次写入时自行添加换行符.</param>
    public GameTrainingSink(Action<string> saveLine)
    {
        this._saveLine = saveLine ?? throw new ArgumentNullException(nameof(saveLine));
    }

    /// <summary>由 SDK 在后台交付已授权的事件.</summary>
    /// <param name="adEvent">与本地文件共享 EventId 的只读快照.</param>
    public void Track(AdEvent adEvent)
    {
        this._saveLine(AdJsonLinesSink.Serialize(adEvent));
    }
}
```

在 `AdsManager.Init(config)` 前设置 `config.Tracking.TrainingSink = new GameTrainingSink(saveLine)`。`CanSend` 会在广告线程和训练工作线程上调用，使用可跨线程读取的授权状态。`Track` 在后台按序执行，接收器由游戏管理。队列最多积压 512 条，满时丢弃新条目并告警。发现授权关闭时跳过未交付的旧记录。训练接收器写入失败时继续交付后续事件。

本地 JSONL 和训练接收器共用首版协议 `AdEvent.SchemaVersion = 1`。开启 `LocalFiles` 后，每次启动首次写入新建分卷，同次运行按 UTC 日期和容量轮转。两个出口共用 `EventId`，重传按此键去重。

`DecisionSelected` 通过 `Data.DecisionId` 关联 `ls_ad_decision.decision_id`。`Data.PredictionInput` 保存预测前快照，`Data.Adopted` 保存采用时快照。两个字段均写入，未采样时值为 `null`。实际 19 项模型输入取 `Data.PredictionInput.ModelInput`，跳过推理时留空。
