# 更新记录

## 未发布

- 展示和库存分别冻结决策、地区和版本。展示机会记录首次选择、就绪状态及兜底原因，已占用后的失败与收益附带 `load_decision_id`。MAX 已确认展示后再报失败时继续匹配迟到收益。
- `AdTierModelInput.Country` 统一为大写地区代码或 `UNKNOWN`。使用地区名称训练的模型需对齐类别。决策明细增加 `PredictionInput.ModelInput`、`RecentShows` 和候选可请求状态。
- 本地统计存档升级到 v3，`RecentShows` 保存最近三次确认展示及结算情况。升级时保留 v1 计数和 v2 价格、早到收益与去重关联。
- 默认自动上报六个广告点位，新增 `ls_ad_decision` 和 `ls_ad_opportunity`，四个广告事件补充决策、加载、展示与收益关联。`FirebaseEventSink` 已内置策略事件映射，原先额外注册 `FirebaseStrategyEventSink` 的宿主应移除重复注册。MAX 初始化期间的有效展示请求会记录 `SdkNotReady` 拦截。
- 移除 `FirebaseEventSink` 对 `ls_ad_show` 的自动上报。需要延续这项业务统计的游戏可按自己的触发条件调用 `FirebaseReporter.LogEvent`。[接入示例](README.md#数据出口)
- 游戏环境与玩家输入从 `Tracking.Samples` 迁到 `AdsConfig.ModelContext`。仅保留推理所需的 8 项宿主字段，底价、版本和测试标记移至 `Tracking`。
- JSONL v3 和新增的 `Tracking.TrainingSink` 共用明细协议。训练接收器实现 `IAdDecisionSnapshotSink`，后台按授权交付。`AdJsonLinesSink.Serialize` 可在接收端编码相同记录。v2 起仅在 `DecisionSelected` 保留 `PredictionInput` 和 `Adopted`。`InventoryReserved` 合并到 `ShowSubmitted`，其余事件编号不变。
- `AdTier.Base` 仍为 1。原 `Middle`、`High` 改用 `(AdTier)2`、`(AdTier)3`，更多梯度依次递增。

## 1.0.0

- 统一 Unity 入口为 `LSFramework.Ads.AdsManager.Init(config)`，替代 `UnityAdsManager.Configure` 和无参初始化。对局通过 `UpdateGameContext` 更新。
- 合并运行时程序集，按职责迁移接口。保留按格式存档和日志，默认启用本地统计及失败退档。
- Firebase 默认上报三项新增事件、原展示请求和更新后的展示收益。移除训练快照远程映射和单参数接收器，内部事件继续驱动本地历史。
