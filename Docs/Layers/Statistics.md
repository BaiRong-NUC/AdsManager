# Statistics · 本地统计与持久化

[架构总览](../Analyzes/广告SDK代码分层.md) · [AdStatisticsSink](../../Core/Statistics/AdStatisticsSink.cs) · [统计逻辑](../../Core/Statistics/AdStatistics.cs) · [快照结构](../../Core/Statistics/AdStatisticsSnapshot.cs)

**输入**：`AdTracker` 分发的事件和上次保存的摘要。**输出**：按广告格式隔离的统计副本，供决策或游戏读取。不开启远程上报也可以独立工作。

```mermaid
flowchart LR
    Events[广告事件] --> Sink[AdStatisticsSink]
    Sink <-->|恢复与保存| Store[IAdStatisticsStore]
    Sink -->|只读副本| Reader[IAdStatisticsReader]
    Reader --> Decision[Decision]
```

在 `Init()` 之前设置 `config.Tracking.LocalStatistics = true`。通过 `UnityAdsManager.Statistics?.Read(AdFormat.INTER)` 读取插屏快照。关闭统计时读取入口为空，不应解释为零收益。

| 快照成员 | 分组 | 解决的问题 |
| --- | --- | --- |
| `Revenues` | 实际单元 | `Baseline(baseId)` 查当前基准的 `LastEcpm`、`MeanLast3Ecpm`、`Count` 和 `LastUtcMs` |
| `Tiers` | 实际档位 | 哪档能加载、能展示、耗时多少、收益多少 |
| `Opportunities` | 请求时目标档与版位 | 目标没准备好时，兜底挽回了多少收入 |
| `Session`、`Today`、`Lifetime` | 本次运行、UTC 当天、累计 | 本次运行不落盘，其他摘要可跨启动恢复 |

## 六个关键指标

| 指标 | 计算方式 | 容易误读的地方 |
| --- | --- | --- |
| 加载成功率 | 成功 ÷（成功 + 失败） | 排除在途；重试是独立请求 |
| 展示成功率 | 平台确认展示 ÷ 已提交展示 | 无库存不在这个分母内 |
| 平均加载耗时 | 有效加载耗时总和 ÷ 有耗时的完成数 | 不含退避等待，可分成功与失败 |
| 过期率 | 确认失效数 ÷ 成功加载数 | 尚未使用的库存不直接算过期 |
| 实际 eCPM | 已归属美元收益 × 1000 ÷ 确认展示数 | 同看 `RevenueCoverage`；没有收益回调时指标为空 |
| 每次机会收益 | 已归属美元收益 ÷ 业务请求数 | 包括被拒、失败和兜底；尚未全部结算时返回空 |

例如目标为第 3 档，实际展示基准且获得 0.01 美元：实际收入属于基准单元，原目标的机会统计也记录这笔兜底收入。两张表是同一笔钱的不同分组，不能相加。

[持久化](../../Core/Statistics/Persistence/AdStatisticsPersistence.cs)合并短时间内的更新，最近的加载与展示关联各有 128 条容量限制。摘要用于端侧决策，不替代完整流水。文件位置与故障处理见 [Runtime](Runtime.md)。
