# Contracts · 核心与外部如何交接

[架构总览](../Analyzes/广告SDK代码分层.md) · [接口目录](../../Core/Contracts/)

[AdShowContext](../../Core/Contracts/AdShowContext.cs) 保存游戏传入的关卡、对局和类型。[AdPlatformInfo](../../Core/Contracts/Loading/AdPlatformInfo.cs) 传递渠道、单次美元估值、精度和可选响应数组。两者都不依赖 MAX 或 Firebase 类型。

**输入**：核心发出的操作或读取请求。**输出**：约定的回调、快照或事件接收能力。这里只定义边界，不持有 Unity 对象，不直接调用 MAX 或存储服务。

| 接口 | 调用方 → 实现方 | 输入 → 结果 |
| --- | --- | --- |
| [IAdLoader](../../Core/Contracts/IAdLoader.cs) | Inventory → 广告平台 | 格式、单元 → 经 `AdFlow` 回传加载成败 |
| [IAdRequestLoader](../../Core/Contracts/Loading/IAdRequestLoader.cs) | Inventory → 支持原请求 ID 的平台 | 额外传 `loadId`，成功和失败均须原样回传 |
| [IAdPresenter](../../Core/Contracts/IAdPresenter.cs) | Flow → 广告平台 | 已绑定的 `AdShowSession` → 原会话接收展示、奖励、关闭、失败和收益 |
| [IAdEventSink](../../Core/Contracts/IAdEventSink.cs) | Tracking → 各接收器 | `Track(AdEvent)`，不改变广告处理结果 |
| [IAdStatisticsReader](../../Core/Contracts/Statistics/IAdStatisticsReader.cs) | Decision 或游戏 → Decision/Features | 格式 → 统计快照 |
| [IAdStatisticsStore](../../Core/Contracts/Statistics/IAdStatisticsStore.cs) | Decision/Features → Runtime | 按格式恢复和保存统计摘要 |

## 一次加载的交接

1. [AdLoadPlan 和 AdLoadContext](../../Core/Contracts/Loading/AdLoadContext.cs) 区分“想加载什么”和“实际发了哪次请求”。后者固定来源、发单时间和重试关系。
2. 平台通过 `OnAdLoaded` 或 `OnAdLoadFailed` 回传。库存先检查单元与在途状态；实现 `IAdRequestLoader` 时还检查请求 ID。
3. [AdLoadResult](../../Core/Contracts/Loading/AdLoadResult.cs) 表示一次终态，包含来源、耗时、错误码和重试许可。当前不包含完整网络瀑布流。

更换广告平台看 [Ads](Ads.md)，更换持久化或埋点看 [Runtime](Runtime.md)。`AdFormat` 的 `INTER`、`REWARDED`、`APPOPEN` 保持已有拼写和数值；枚举中存在不等于当前宿主开放了对应入口。
