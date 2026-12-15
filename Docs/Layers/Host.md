# Host · Unity 接入与生命周期

[架构总览](../Analyzes/广告SDK代码分层.md) → [UnityAdsManager](../../Host/Unity/UnityAdsManager.cs) → [Flow](Flow.md)

**输入**：`AdsConfig`、游戏调用、Unity 焦点与退出事件。**输出**：装配好的广告流程，以及转交给游戏的回调。Host 持有平台、调度器和本地接收器，不决定档位。

## 接入顺序

1. 安装 MAX Unity 插件 `com.applovin.mediation.ads`，在 Integration Manager 配置 SDK Key 和所需网络。`AdsConfig` 接收的是广告单元 ID，不是 SDK Key。
2. 将 `Core/`、`Host/Unity/`、`Adapters/`、`Utils/` 的运行时源码按原结构导入，保留已有 `.meta`。使用自定义程序集时让 MAX 适配器引用 `MaxSdk.Scripts`。不要将独立 .NET 测试构建当作 Unity 插件。
3. 游戏完成授权判断后，在 Unity 主线程先 `Configure`，再 `Init`。同一批单元只交给一个管理器负责。MAX 就绪后自动启动备货。

以下调用放在游戏初始化方法内，`rewardedBase` 等变量是已配置的 ID，需引入 `LSFramework.Ads.Host.Unity`。

```csharp
var config = new AdsConfig(
    rewardedIds: new[] { rewardedBase, rewardedTarget },
    interstitialIds: new[] { interstitialBase });
config.Tracking.LocalStatistics = true;
UnityAdsManager.Configure(config);
bool accepted = UnityAdsManager.Init();
```

示例未注入模型，只加载基准。启用预测时在 `Configure` 前设置 `config.Model`，通过 `config.Tracking.Samples` 提供环境和玩家数据。数组从基准到高档排列，多个梯度需在构造时传入 `rewardedBoundaries` 或 `interstitialBoundaries`，见[价格分界](Decision.md)。省略或传空数组停用对应格式。`LocalStatistics` 与远程上报相互独立，详见 [Runtime](Runtime.md)。

需要梯度加载失败逐档回退时，在 `Configure` 前设置 `config.LowerOnLoadFailure = true`。此开关对所有已启用格式生效，默认关闭。仅插屏实验时，激励可只配基准。

## 返回值与回调

| 方法 | 返回 `true` 表示 | 仍需注意 |
| --- | --- | --- |
| `Init()` | 已启动或受理启动 | 不代表已有库存 |
| `TryPreloadRewarded()` / `TryPreloadInterstitial()` | 实际发出新请求 | 复用在途或就绪库存也可能返回 `false` |
| `TryShowRewarded(placement, onReward, onClose)` | 平台 `Show` 调用正常返回 | 仅 `onReward` 发奖 |
| `TryShowInterstitial(placement, onClose)` | 同上 | `onClose` 可在请求被拒时同步发生 |

流程尚未开放时，宿主可直接结束展示请求，不一定产生 Core 事件。回到前台复核库存；失焦时 `FlushTracking()` 请求保存。退出时取消任务、释放流程与平台订阅并关闭本地接收器。外部 `Sink` 的生命周期由游戏管理。
