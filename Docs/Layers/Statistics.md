# Statistics · 仅保存推理需要的广告历史

[架构总览](../Analyzes/广告SDK代码分层.md) · [统计更新](../../Core/Statistics/AdStatistics.cs) · [只读快照](../../Core/Statistics/AdStatisticsSnapshot.cs) · [特征计算](Decision.md)

`Tracking → AdStatisticsSink → IAdStatisticsReader.Read(format) → Decision`。激励与插屏各维护一份历史，同一格式的基准和梯度合并，推理时直接读内存。

| 数据 | 手机本地保存 | 用途 |
| --- | --- | --- |
| `SessionDisplayed`、`CapturedUtcMs` | 否 | 本次运行展示数、快照读取时间 |
| `TodayDisplayed`、UTC 日期 | 是 | 跨日清零，读取时也检查日期 |
| `LastShowUtcMs`、累计展示序号 | 是 | 计算展示间隔、排列迟到收益 |
| `Paid`、`RecentEcpm` | 是 | 历史有效笔数、最近十笔 eCPM。单次美元收益 × 1000 |
| 最近最多 128 条展示关联 | 是，读取接口不暴露 | 用 `ShowId` 关联展示和收益，按 `RevenueId` 去重，优先淘汰已结算记录 |

`ShowSubmitted` 建立关联，`ShowSucceeded` 计展示。收益早到先暂存，迟到按原展示顺序插入。只有成功展示且收到有效 `RevenuePaid` 才计价格，真实零值保留。展示前失败丢弃关联，关闭保留迟到收益入口。

启用 `LocalStatistics` 后默认写 `AdsStatistics/<格式>.json`，约一秒合并写入，失焦或退出时刷新。旧版恢复展示计数、收益笔数和最近展示时间。旧收益笔数按回调累计，旧单元窗口无法可靠合并，新价格窗口从空开始。

已移除 `Tiers`、`Opportunities`、`Revenues`、`Baseline()` 和旧行为汇总。需要加载率、版位兜底率或奖励率时，用 [Tracking](Tracking.md) 的原始事件按相应口径分析。统计文件不会上传到 BigQuery。
