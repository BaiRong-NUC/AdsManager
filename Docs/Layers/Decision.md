# Decision · 选哪一档

[架构总览](../Analyzes/广告SDK代码分层.md) · [AdDecision](../../Core/Decision/AdDecision.cs) · [AdTierModel](../../Core/Decision/AdTierModel.cs)

**输入**：两路历史，加上当次配置和设备信息。**输出**：当前格式的一个 `AdTier`。正式采用时生成决策标识并通知 [Routing](Routing.md)。决策不直接请求 MAX。

```mermaid
flowchart TD
    State[AdDecisionStateHistory] -->|上次目标、可用性、实际档| Input[AdTierModelInput]
    Stats[IAdStatisticsReader] -->|同格式统计与基准收益| Input
    Env[配置与运行环境] -->|格式、档数、设备| Input
    Input --> Model[AdTierModel.PredictAsync]
    Model --> Adopt[AdDecision 校验并采用]
    Adopt -->|目标档| Router[Routing]
    Adopt -.选档事件.-> Track[Tracking]
```

## 决策能看到什么

| 来源 | [输入字段](../../Core/Decision/Data/AdTierModelInput.cs) | 用途 |
| --- | --- | --- |
| [决策状态](../../Core/Decision/History/AdDecisionStateHistory.cs) | `PreviousTarget`、`TargetAvailable`、`PreviousActualTier` | 恢复上轮状态，区分目标与实际展示。不保存第二份收益窗口 |
| [本地统计](Statistics.md) | `Statistics`、`Baseline`、`LastEcpm`、`SecondsSinceLast` | 按当前格式和基准单元读取；停用统计或缺少样本时允许为空 |
| 配置与环境 | `Format`、`TierCount`、`Device` | 确定候选范围和设备上下文 |

**默认模型只用** `PreviousTarget`、`TargetAvailable` 和 `TierCount`。首次从 `Middle`（第 2 档）开始，目标可用则保持，不可用则降一档，结果限制在 1 到配置档数之间。只有一个单元时返回 `Base`。配 20 个 ID 不会让默认规则自动探索 20 档。

## 为什么提前算两次

选定当前目标后，分别假设它可用、不可用，提前计算下一轮候选。这是同一规则的两个假设，不是两个已执行的决策。实际结果确定后只保留命中的后继。正常关闭请求换轮；若目标结果仍未知，先等真实结果，期间允许准备基准。目标重新发单会撤销未消费的旧失败结论。

`DecisionSelected` 表示采用目标，`DecisionResolved` 表示确认目标可用性。两者都不等于已展示或已获收益。预测时只能使用当时可见的输入。

## 后续输入对齐

按[固定数据和序列信息](../Analyzes/PixelAntsColony-数据维度对齐.md)核对可用维度。BigQuery 能读取或计算的字段不代表端侧已提供，也不代表当前规则已经使用。
