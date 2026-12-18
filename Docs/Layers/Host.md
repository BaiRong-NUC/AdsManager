# AdsManager · Unity 接入与生命周期

[安装依赖与最小示例](../../SDK/README.md) · [AdsManager](../../SDK/Runtime/AdsManager.cs) · [AdsConfig](../../SDK/Runtime/AdsConfig.cs) · [架构总览](../Analyzes/广告SDK代码分层.md)

## 启动与展示

游戏完成 Firebase 初始化和授权，在 Unity 主线程调用一次 `AdsManager.Init(config)`。启动期间重复调用复用原配置。`RewardedIds` 和 `InterstitialIds` 分别配置激励与插屏，空数组停用该格式。首项是基准，后续梯度和价格分界见 [Decision](Decision.md)。默认启用本地统计与失败退档，关闭分别设置 `config.Tracking.LocalStatistics = false` 和 `config.LowerOnLoadFailure = false`。

每局开始用 `AdsManager.UpdateGameContext(new AdShowContext { LevelId = "12", UnitId = "G7", Flag = "daily" })` 更新信息，离开时传 `null` 清空。两种展示方法均可用 `context` 覆盖本次请求。回调使用展示请求时的快照。

| 方法 | 返回 true 的含义 | 注意事项 |
| --- | --- | --- |
| `Init(config)` | 已启动或受理启动 | MAX 就绪后开始加载 |
| `TryPreloadRewarded()` / `TryPreloadInterstitial()` | 实际发出新请求 | 复用在途或就绪库存时可返回 false |
| `TryShowRewarded(placement, onReward, onClose)` | 平台 Show 调用正常返回 | 仅在 onReward 发奖 |
| `TryShowInterstitial(placement, onClose)` | 同上 | 请求被拒时可同步调用 onClose |

回到前台复核库存，失焦时 `FlushTracking()` 请求保存。退出时取消任务、释放平台订阅、关闭本地接收器。外部 `Sink` 实例由游戏管理。

## 选档快照

默认出口在首轮选档前绑定。每次正式采用目标时，SDK 用同一个 `decision_id` 发送 `ls_ad_decision` 与 `ls_ad_snapshot`。`Tracking.EnableStrategyEvents=false` 会同时关闭这两项和 `ls_ad_opportunity`。`LocalFiles` 单独控制 JSONL 调试文件，训练端直接读取 Firebase 的 BigQuery 导出。[接入说明](../../SDK/README.md#决策快照与本地调试) · [交付流程](Runtime.md)

## 只保留一个收入入口

激励调用示例：`AdsManager.TryShowRewarded("Booster", onReward, onClose, rewardType: "magic")`。单次 `rewardType` 优先于 `AdShowContext.RewardType`，不会改变默认对局。游戏新增业务点位直接使用 [FirebaseReporter.LogEvent](../../SDK/README.md#数据出口)，无需自行创建实例或重复上报广告收益。

默认由 [AdTrackingOptions](../../SDK/Runtime/Tracking/AdTrackingOptions.cs) 自动绑定 `FirebaseEventSink.CreateMax`，无需宏或手动注册。游戏仍须检查第三方自动采集和旧游戏回调是否覆盖同一笔收益。使用 SDK 直报时移除重复来源，不能依赖同名事件自动合并。

如需动态授权，在初始化前设置 `config.Tracking.CanSend = () => firebaseReady && consentGranted`，未放行的事件不补发。默认七个广告点位由 SDK 触发。若保留原游戏收入入口，则设置 `config.Tracking.Sink = new FirebaseEventSink(log, impression)` 替换默认出口。`log` 自动接收其余六个事件，`impression` 在原收益事件发送前合并字段。自定义出口自行检查授权。详见[埋点协议](../Analyzes/广告埋点对接.md)。
