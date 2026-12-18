# 更新记录

## 未发布

- 从两种 `TryShow` 入口验证单格式与双格式实验。手动关闭上探后预加载会返回实际发单结果，未正常关闭的恢复请求用 `load_reason=ProbeRecovery`，保留上一轮真实发单的结果。

- 插屏、激励按格式串行加载梯度，每轮最多两笔，Base 独立维护。常规首档明确失败只退相邻一档，上探高档明确失败只回原常规档，再失败用 Base。`AdFlowConfig` 与 `AdsConfig` 默认开启常规退档，显式关闭后最多同档重试一次。
- 在途梯度跨轮保留，先用 Base，迟到成功后复用原库存。两份有效加载估值取较高者，缺失或同价优先梯度。新增 `HigherBaseValue` 选择原因、`ProbeNormal` 发单原因和展示来源、`NormalFallback` 上探结果。
- 启用范围内常规轮缺少模型时可用刚关闭的已结算价格备货。有效期内绑定的首个机会按原会话结算。

- 统计 v1 增加分格式上探发单、冷却、结束序号与普通展示计数。发单前先登记，恢复时保留真实额度。连续降价、最多升一档及滚动窗口由 `Decision/Probing` 统一判断。

- 插屏与激励新增独立 `AdProbeConfig`。`AdsConfig.UseUsInterstitialExperiment()` 提供美国 Android 插屏的基准、十个梯度及九个分界。常规预测与上探共用 `AdUnitConfig` 查档。

- 展示和库存分别冻结决策、地区和版本。展示机会记录首次选择、就绪状态及兜底原因，已占用后的失败与收益附带 `load_decision_id`。MAX 已确认展示后再报失败时继续匹配迟到收益。
- `AdTierModelInput.Country` 统一为大写地区代码或 `UNKNOWN`。使用地区名称训练的模型需对齐类别。决策明细增加 `PredictionInput.ModelInput`、`RecentShows` 和候选可请求状态。
- 本地统计存档首版为 v1。插屏和激励分别保存最近三次确认展示、最近十笔已结算价格、累计计数与收益关联，启动时按格式校验和恢复。
- 默认自动上报七个广告点位，新增 `ls_ad_decision`、`ls_ad_snapshot` 和 `ls_ad_opportunity`，四个广告事件补充决策、加载、展示与收益关联。`FirebaseEventSink` 已内置策略事件映射，原先额外注册 `FirebaseStrategyEventSink` 的宿主应移除重复注册。MAX 初始化期间的有效展示请求会记录 `SdkNotReady` 拦截。
- 移除 `FirebaseEventSink` 对 `ls_ad_show` 的自动上报。需要延续这项业务统计的游戏可按自己的触发条件调用 `FirebaseReporter.LogEvent`。[接入示例](README.md#数据出口)
- 游戏环境与玩家输入从 `Tracking.Samples` 迁到 `AdsConfig.ModelContext`。仅保留推理所需的 8 项宿主字段，底价、版本和测试标记移至 `Tracking`。
- 训练取数改为 Firebase 导出到 BigQuery。移除未发布的 `Tracking.TrainingSink`、专用派发队列和 `AdJsonLinesSink.Serialize`，接入时删除相应赋值和转发逻辑。`ls_ad_snapshot` 按 `decision_id` 关联预测输入、两段库存和近期展示。[接入说明](README.md#决策快照与本地调试)
- 本地调试 JSONL 使用 `SchemaVersion=1`，每次启动首次写入新建分卷。`DecisionSelected` 分别保存 `PredictionInput` 和 `Adopted`，`ShowSubmitted` 记录已占用的库存。
- `AdTier.Base` 仍为 1。原 `Middle`、`High` 改用 `(AdTier)2`、`(AdTier)3`，更多梯度依次递增。

## 1.0.0

- 统一 Unity 入口为 `LSFramework.Ads.AdsManager.Init(config)`，替代 `UnityAdsManager.Configure` 和无参初始化。对局通过 `UpdateGameContext` 更新。
- 合并运行时程序集，按职责迁移接口。保留按格式存档和日志，默认启用本地统计及失败退档。
- Firebase 默认上报三项新增事件、原展示请求和更新后的展示收益。移除训练快照远程映射和单参数接收器，内部事件继续驱动本地历史。
