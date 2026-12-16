# AdsManager

面向 Unity 游戏的全屏广告管理器，基于 C# 和 AppLovin MAX，支持**激励视频**与**插屏广告**。

游戏只需告诉 AdsManager 在哪个版位展示广告，以及收到奖励、结束展示后要做什么。AdsManager 负责选择广告单元、预加载、检查库存、处理失败重试，并将一次展示与对应的加载和收益关联起来。

[效果展示](#效果展示) · [本地运行](#本地运行) · [部署到 Unity](#部署到-unity) · [选档与补货](#选档与补货) · [统计与排查](#统计与排查) · [源码导航](#源码导航)

| 使用场景 | 从这里开始 |
| --- | --- |
| 想先看看目标档缺货、重复点击时会发生什么 | 用 .NET 10 SDK 运行[离线回归](#本地运行)，无需 Unity、SDK Key 或广告账号 |
| 给现有 Unity 游戏接入 MAX | 导入运行时源码，配置 Ad Unit，绑定[场景示例](#场景示例)中的奖励与结束事件 |
| 想知道某个版位为什么没展示、用了哪一档、收入归给了谁 | 从[展示请求和收益记录](#统计与排查)追踪同一个 `ShowId` |

## 效果展示

### 玩家点击「看广告复活」

假设激励视频配置了两个 Ad Unit。`rewarded-target` 是本轮优先尝试的目标档，`rewarded-fallback` 是基准档。游戏始终使用业务版位 `level_revive`，无需根据库存切换版位名。

```text
玩家点击复活
 ├─ 另一条全屏广告正在展示 ────────── 本次点击结束，原广告继续播放
 └─ 全屏空闲
     ├─ 目标档就绪 ───────────────── 展示 rewarded-target
     ├─ 仅基准档就绪 ─────────────── 展示 rewarded-fallback
     └─ 两档均不可用 ─────────────── 立即结束本次点击，允许稍后重试
```

**只有 `onReward` 可以触发复活。** `onClose` 表示这次请求结束，适合恢复按钮、解除暂停或继续结算。无库存、展示失败和提前关闭也会触发结束通知。

| 模拟操作 | 可以观察到的结果 | 对应用例 |
| --- | --- | --- |
| 目标加载失败，基准还在加载，玩家连续尝试两次 | 第一次立即返回 `false`。基准就绪后第二次展示兜底广告，平台只收到一次 `Show` | [目标失败后兜底](Test/AI.Test/Flow/AdShowFlowTest.cs) |
| 激励正在播放，又触发插屏 | 插屏请求独立结束，激励继续播放，插屏库存保留 | [全屏互斥](Test/AI.Test/Flow/AdShowFlowTest.cs) |
| 同一次播放收到两次奖励，或广告关闭后才收到奖励 | 重复奖励只交付一次，关闭后到达的奖励不会触发复活 | [奖励与关闭顺序](Test/AI.Test/Flow/AdShowFlowTest.cs) |
| 广告关闭后，原展示的收益才返回 | 能确认归属时仍关联原展示。MAX 无法唯一匹配时单独记录 `RevenueUnmatched` | [收益关联测试](Test/AI.Test/Tracking/AdOpportunityTest.cs) · [MAX 匹配逻辑](Adapters/Ads/Unity/Max/MaxFullScreenPlatform.cs) |

### 一次离线运行的结果

[Unity 宿主模拟用例](Test/AI.Test/Unity/UnityAdsManagerTest.cs)按顺序模拟了加载中点击、就绪后播放、播放中重复点击、补货后再次播放。下面是该用例的统计结果，初始化前额外测试的一次点击没有进入统计。

| 进入统计的请求 | 确认展示 | 获得奖励 | 被拦截 | 机会展示率 |
| ---: | ---: | ---: | ---: | ---: |
| 4 | 2 | 2 | 2 | 2 / 4 = 50% |

两次拦截分别发生在库存尚未就绪和全屏已被占用时。这个比例用于验证统计分母，不能用来估算线上填充率或变现收益。

控制台输出节选，省略了时间、源码行号和中间日志。`target` 是计划档位，`tier` 是实际档位，`id` 是实际单元。

```text
模拟广告已就绪, format=REWARDED, adUnitId=test-fallback.
模拟广告已就绪, format=REWARDED, adUnitId=test-target.
展示反馈, format=REWARDED, target=Middle, tier=Middle, id=test-target, placement=revive.
模拟展示, format=REWARDED, adUnitId=test-target, placement=revive.
Unity 接入测试通过：ReviveOnMainThread
```

## 本地运行

运行时工程面向 `.NET Standard 2.1`，测试入口面向 `net10.0`。安装 [.NET 10 SDK](https://dotnet.microsoft.com/download/dotnet/10.0) 后，在终端执行以下命令。已有工作副本可从仓库根目录直接执行最后两条。

```shell
git clone https://gitee.com/BaiRong-NUC/AdsManager.git
cd AdsManager
dotnet build AdsManager.slnx -c Release
dotnet run --project Test/Ads.Tests.csproj -c Release --no-build
```

- [TestRunner.Main](Test/TestRunner.cs) 依次运行用例。成功时输出 `测试通过` 和方法名，断言失败会抛出异常并以非零状态退出。
- 部分用例故意模拟加载异常、存储不可写和事件投递失败。看到 `[WARN]` 或 `[ERROR]` 时，结合对应的测试结果和进程退出码判断。
- 回归使用模拟广告平台、本地文件和离线事件接收器，不请求真实广告，也不向 Firebase 或 BigQuery 上传数据。
- [构建配置](Directory.Build.props) 将输出放在 `TMP/.dotnet/`。独立 .NET 构建会选择模拟平台分支，Unity 接入时请使用源码。

## 部署到 Unity

AdsManager 随游戏客户端构建和发布，无需单独部署服务端。下面以 Unity `6000.6.11f1`、MAX Unity 插件 `8.7.1` 为例。这组版本用于 C# 编译验证，其他组合需核对插件回调签名和目标平台依赖。

### 准备 MAX 和项目依赖

1. 在 MAX 后台为目标应用和平台创建广告单元。最小配置只需一个激励或插屏 Ad Unit。两种格式都要用时，各准备一个基准单元即可。
2. 在 Unity 的 **Project Settings → Package Manager → Scoped Registries** 中按下表配置包源，再从 **My Registries** 安装 `com.applovin.mediation.ads`。示例版本依赖 External Dependency Manager `1.2.182`。如果项目已有可解析该依赖的包源，可跳过 OpenUPM 配置。
3. 打开 **AppLovin → Integration Manager**，填写项目的 **AppLovin SDK Key**，安装所需广告网络适配器并完成目标平台依赖解析。SDK Key 由 MAX 插件读取，`AdsConfig` 只接收各格式的 Ad Unit ID。
4. 确认项目支持 C# 9 和 .NET Standard 2.1。若游戏已有广告管理器，先明确由谁负责同一批单元的加载、展示和回调，避免两套逻辑同时操作同一库存。

| Name | URL | Scope |
| --- | --- | --- |
| AppLovin | `https://unity.packages.applovin.com` | `com.applovin.mediation` |
| OpenUPM | `https://package.openupm.com` | `com.google.external-dependency-manager` |

### 导入运行时源码

将以下四个目录中的 `.cs` 文件按原目录结构放入 Unity 工程。首次导入后由 Unity 生成 `.meta`，后续更新保留宿主项目已有的 `.meta`。

```text
Assets/
└── AdsManager/
    ├── Core/                  选档、路由、库存、展示、事件与统计
    ├── Adapters/
    │   ├── Ads/               MAX 与模拟广告平台
    │   └── Runtime/           设备信息、文件存储与事件映射
    ├── Host/Unity/            游戏调用入口与生命周期
    └── Utils/                 日志与调度器
```

`Test/` 依赖 .NET 10 测试环境，请留在仓库中。`Docs/`、`TMP/`、`.csproj`、`.slnx` 也无需导入。若项目使用自定义 `.asmdef`，确保包含 MAX 适配器的程序集能够引用 `MaxSdk.Scripts`，游戏脚本能够访问 `UnityAdsManager`。

### 配置广告单元

`rewardedIds` 与 `interstitialIds` 分别配置，数组按**基准档到高档**排列。数组下标从 `0` 开始，事件中的档位编号从 `1` 开始。

| Inspector 数组内容 | 启用效果 |
| --- | --- |
| 空数组或 `null` | 停用这一种格式。两种都为空时，初始化可成功，但管理器不会启动 MAX |
| `[base]` | 只加载基准档，适合先验证接入 |
| `[base, middle]` | 冷启动优先中档，同时准备基准兜底 |
| `[base, middle, high]` | 提供三档候选，默认规则仍从中档开始，不会同时请求全部三档 |

表中的名称仅表示顺序。请填入对应平台的真实 ID，同一格式内不能有空白或重复 ID。底价由 MAX 后台配置，数组顺序只决定客户端如何选择单元。

### 场景示例

在游戏工程中新建 `LevelAdsExample.cs`，挂到能持续接收本轮广告回调的对象上。示例通过 `UnityEvent` 连接游戏已有的复活、恢复界面和关卡结算方法。

```csharp
using LSFramework.Ads.Host.Unity;
using LSFramework.Ads.Utils.Logging;
using UnityEngine;
using UnityEngine.Events;

public sealed class LevelAdsExample : MonoBehaviour
{
    [SerializeField] private string[] _rewardedIds = new string[0]; // 激励单元, 基准档在前.
    [SerializeField] private string[] _interstitialIds = new string[0]; // 插屏单元, 基准档在前.
    [SerializeField] private UnityEvent _onRevive = new UnityEvent(); // 发放复活奖励.
    [SerializeField] private UnityEvent _onReviveFinished = new UnityEvent(); // 恢复复活界面.
    [SerializeField] private UnityEvent _onLevelEnd = new UnityEvent(); // 继续关卡结算.

    /// <summary>由游戏在完成隐私授权流程并允许启动广告后, 在主线程调用.</summary>
    public void InitializeAds()
    {
        // 在首轮选档前绑定两种格式的单元, 并单独开启本地统计.
        var config = new AdsConfig(
            rewardedIds: this._rewardedIds,
            interstitialIds: this._interstitialIds);
        config.Tracking.LocalStatistics = true;
        UnityAdsManager.Configure(config);

        // MAX 就绪后会自动预加载. 启动失败时仍让游戏继续运行.
        if (!UnityAdsManager.Init())
        {
            AdsLog.Warn("广告初始化未成功, 本次继续游戏流程.");
        }
    }

    /// <summary>玩家点击复活按钮时调用, 仅在平台确认奖励后复活.</summary>
    public void ShowRevive()
    {
        // 无库存也会结束本次请求, 界面恢复统一交给 onClose.
        UnityAdsManager.TryShowRewarded(
            "level_revive",
            onReward: this._onRevive.Invoke,
            onClose: this._onReviveFinished.Invoke);
    }

    /// <summary>游戏允许在关卡结束时展示插屏后调用.</summary>
    public void ShowLevelEnd()
    {
        // 广告关闭、被拦截或展示失败后均继续结算.
        UnityAdsManager.TryShowInterstitial(
            "level_end",
            onClose: this._onLevelEnd.Invoke);
    }
}
```

1. **启动时**在 Inspector 填好两个数组。由游戏在允许启动广告后调用一次 `InitializeAds()`。重复 `Init()` 会复用当前会话，启动后再次 `Configure()` 会被忽略。
2. **复活按钮**绑定 `ShowRevive()`。将 `On Revive` 绑定到发奖方法，`On Revive Finished` 绑定到界面恢复方法。若需要禁用按钮，在发起请求前禁用，因为无库存时 `onClose` 可能同步执行。
3. **关卡结束**时，游戏先判断去广告权益、展示间隔等业务条件。允许展示时调用 `ShowLevelEnd()`，将 `On Level End` 绑定到继续结算的方法。跳过广告时由游戏直接结算。

### 接口返回值

所有入口都通过 [UnityAdsManager](Host/Unity/UnityAdsManager.cs) 在 Unity 主线程调用。

| 调用 | 返回 `true` 的含义 | 使用建议 |
| --- | --- | --- |
| `Init()` | 初始化已受理或已经启动 | MAX 可能仍在初始化，首轮广告也可能仍在加载 |
| `TryPreloadRewarded()` / `TryPreloadInterstitial()` | 本次实际发出了新加载请求 | 可在进入关卡时调用。已就绪或在途时会复用库存，返回 `false` 并不代表加载失败 |
| `TryShowRewarded(...)` / `TryShowInterstitial(...)` | 平台 `Show` 调用正常返回 | 实际展示以 `ShowSucceeded` 为准。收到 `false` 时也不要再手动调用一次 `onClose` |

### 发版前检查

在 Unity 6 的 **File → Build Profiles** 中选择目标平台，确认包含初始化入口所在的场景，先构建 Development Build。通过 `[AdsManager]` 日志依次检查初始化、采用本轮决策、加载反馈和展示反馈，再按游戏原有的签名与发布流程构建正式包。

- [ ] 核对目标平台、应用标识、SDK Key、各格式 Ad Unit ID 和广告网络依赖。
- [ ] 先运行离线回归。Unity 编译会启用 MAX 适配器，在 Editor 中点击播放也不能等同于离线回归。
- [ ] 在获准的测试环境验证首轮加载、提前关闭、完整观看、连续点击、激励和插屏互斥，以及切回前台后的库存复核。
- [ ] 确认正式包的本地文件、统计和外部上报开关符合游戏的授权策略。测试流量与正式数据分开核对。

## 选档与补货

当前由 [AdTierModel](Core/Decision/AdTierModel.cs) 执行本地规则。无历史时选 `Middle`，只有一个单元时选 `Base`。上一轮目标可用则保持，不可用则降一档，最终结果限制在已配置范围内。**默认规则不会自动从中档升到高档，也没有运行训练好的模型。**

| 时机 | 管理器的处理 |
| --- | --- |
| MAX 就绪 | 激励和插屏各自选档。基准可先加载，目标确定后按需补齐。目标就是基准时只请求一次 |
| 玩家点击 | 先检查全屏占用，再向平台复核目标和基准。只占用一条可用广告，不等待正在加载的单元 |
| 加载失败 | 可重试的单元独立退避，首次等 2 秒，之后按倍数增加至 64 秒。非基准目标每轮最多自动重试两次，到期还会复核加载需求 |
| 正常关闭 | 释放本次库存与全屏占用，采用下一轮目标并补货。展示失败时只恢复本次实际占用的单元 |
| 库存长期闲置 | Unity 宿主每分钟复核就绪库存，回到前台时也会复核。平台确认失效后按当前需求补货 |

重试和复核间隔来自当前的 [AdLoadRetry](Core/Inventory/Maintenance/AdLoadRetry.cs) 与 [AdExpiration](Core/Inventory/Maintenance/AdExpiration.cs)。策略文档中的底价和试探倍率是实验示例。

## 统计与排查

### 数据保存在哪里

Unity 默认在 `Application.persistentDataPath` 下保存本地数据。以下开关在 `Init()` 前通过 [config.Tracking](Host/Unity/Tracking/AdTrackingOptions.cs) 设置。

| 数据 | 默认行为 | 位置或入口 |
| --- | --- | --- |
| 决策快照 | 按格式恢复最近的选档状态，独立于明细开关 | `AdsDecision/REWARDED.json`、`AdsDecision/INTER.json` |
| 事件明细 | `LocalFiles` 在 Editor 和 Development Build 默认开启，正式包默认关闭 | `AdsTracking/ads-yyyy-MM-dd-<ticks>.jsonl`，每行一条事件，按 UTC 日期分卷 |
| 本地统计 | `LocalStatistics` 默认关闭，场景示例显式开启 | `AdsStatistics/REWARDED.json`、`AdsStatistics/INTER.json`，也可提供 `StatisticsStore` |
| 外部分析 | `Sink` 默认未设置 | 可接入 [FirebaseEventSink](Adapters/Runtime/Tracking/Firebase/FirebaseEventSink.cs)。游戏负责初始化 Firebase、检查授权和实际投递 |

引入 `LSFramework.Ads.Contracts` 后，通过 `UnityAdsManager.Statistics?.Read(AdFormat.REWARDED)` 获取激励统计。`Session`、`Today`、`Lifetime` 分别对应本次运行、UTC 当天和历史累计。关闭统计时 `Statistics` 为空。

失去焦点时宿主自动请求保存，也可以调用 `UnityAdsManager.FlushTracking()`。JSONL 由后台线程写入，调用返回时文件可能仍在更新。

### 如何追踪一次复活请求

1. 在 JSONL 中筛选 `EventType = ShowRequested` 且 `Data.Placement = level_revive` 的记录，记下 `Data.ShowId`。在同一 `SessionId` 内按 `Sequence` 排序。
2. 查同一 `ShowId` 的结果。`ShowSubmitted` 表示准备调用平台，`ShowSucceeded` 才计入实际展示。`RewardReceived` 与 `ShowClosed` 分开记录。若看到 `ShowRejected`，本地 JSONL 的 `Data.RejectReason` 按[枚举值](Core/Tracking/Events/AdEventType.cs)记录，`0` 表示无库存，`1` 表示全屏被占用，`2` 表示该格式已停用。
3. 查看 `TargetTier`、`ActualTier`、`IsFallback` 和 `AdUnitId`，用 `LoadId` 回查真实加载。跨轮复用库存时，`LoadDecisionId` 与点击时的 `DecisionId` 可能不同。
4. 查找关联的 `RevenuePaid`，按 `RevenueId` 去重。未收到收益、无法归属的 `RevenueUnmatched`、已确认的 `RevenueUsd = 0` 应分开统计。

### 常见问题

在 Unity Console 或终端中筛选 `[AdsManager]`，结合格式、单元 ID 和业务版位定位问题。

| 现象 | 优先检查 |
| --- | --- |
| 编译时找不到 `MaxSdk` 或 `MaxSdkCallbacks` | 检查 MAX 插件是否安装成功，自定义程序集是否引用了 `MaxSdk.Scripts` |
| `Init()` 返回 `false` | 检查是否先 `Configure()`，是否在 Unity 主线程调用，以及日志中是否有 MAX 启动异常 |
| 初始化成功却没有加载 | 检查两个数组是否都为空，MAX 是否已就绪，是否错误导入了独立 .NET 构建的 DLL |
| 点击后立即收到 `onClose` | 检查初始化状态和版位名。进入核心后再看 `NoInventory`、`FullScreenBusy` 或 `FormatDisabled` |
| 有展示日志但没有本地明细 | 检查 `LocalFiles`、应用持久化目录与异步写入时机。单独开启 `LocalStatistics` 只生成统计摘要 |

## 源码导航

| 想了解的内容 | 阅读入口 |
| --- | --- |
| 游戏调用如何进入广告流程 | [UnityAdsManager](Host/Unity/UnityAdsManager.cs) → [AdFlow](Core/Flow/AdFlow.cs) |
| 谁决定选哪一档、加载哪些单元 | [AdDecision](Core/Decision/AdDecision.cs) → [AdTierModel](Core/Decision/AdTierModel.cs) → [AdPreloadRouter](Core/Routing/AdPreloadRouter.cs) |
| 谁占用库存、保证同一时间只展示一条广告 | [AdShowFlow](Core/Flow/Show/AdShowFlow.cs) → [AdShowReservation](Core/Inventory/Reservation/AdShowReservation.cs) → [AdShowSession](Core/Flow/Show/AdShowSession.cs) |
| MAX 回调如何转换为核心事件 | [MaxFullScreenPlatform](Adapters/Ads/Unity/Max/MaxFullScreenPlatform.cs) · [SimulatedAdPlatform](Adapters/Ads/Simulated/SimulatedAdPlatform.cs) |
| 如何增加接收器或核对统计口径 | [IAdEventSink](Core/Contracts/IAdEventSink.cs) · [事件定义](Core/Tracking/Events/AdEvent.cs) · [事件类型](Core/Tracking/Events/AdEventType.cs) · [统计快照](Core/Statistics/AdStatisticsSnapshot.cs) |

进一步阅读 [广告 SDK 代码分层与时序图](Docs/Analyzes/广告SDK代码分层.md)、[AppLovin MAX 广告变现策略总结](Docs/Analyzes/AppLovin-MAX-广告变现策略总结.md) 和 [插屏广告多档选档首发方案](Docs/Analyzes/插屏广告多档选档首发方案.md)。
