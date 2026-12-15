# Adapters/Runtime · 设备、文件与远程输出

[架构总览](../Analyzes/广告SDK代码分层.md) · [宿主配置](../../Host/Unity/Tracking/AdTrackingOptions.cs)

**输入**：决策状态、统计摘要、跟踪事件和宿主提供的环境。**输出**：设备描述、本地文件或交给游戏转发的参数字典。三份文件用途不同，不互相覆盖。

| 数据 | Unity 持久化根目录下的相对路径 | 默认行为 |
| --- | --- | --- |
| [决策状态](../../Adapters/Runtime/Decision/AdDecisionRuntime.cs) | `AdsDecision/<格式>.json` | 独立于采集开关，恢复选档状态 |
| [统计摘要](../../Adapters/Runtime/Statistics/AdStatisticsFileStore.cs) | `AdsStatistics/<格式>.json` | `LocalStatistics` 默认关闭，可替换 `StatisticsStore` |
| [事件明细](../../Adapters/Runtime/Tracking/Local/AdJsonLinesSink.cs) | `AdsTracking/ads-yyyy-MM-dd-<ticks>.jsonl` | `LocalFiles` 在编辑器和开发包默认开启，正式包默认关闭 |
| [外部分析](../../Adapters/Runtime/Tracking/Firebase/FirebaseEventSink.cs) | 无自动上传目录 | `Sink` 默认未设置，游戏负责授权、初始化和投递 |

根目录是 `Application.persistentDataPath`。摘要恢复失败时可从空统计继续；JSONL 后台队列容量 512 条，达到 20 条可提前刷新，自有分卷合计上限 5 MiB。排查缺失时核对 `Dropped`。本地明细不会自动补传到 Firebase。

## 远程输出的真实边界

```mermaid
flowchart TD
    Tracker[AdTracker] --> Local[本地明细]
    Tracker --> Stats[本地统计]
    Tracker --> Sink[已配置的外部接收器]
    Sink --> Host[游戏检查授权并转发]
    Host --> Firebase[Firebase Analytics]
    Firebase -->|已关联导出时| BQ[BigQuery]
```

现有 `FirebaseEventSink` 把内部事件映射成 `ls_ad_event`，并按需拆成 `ls_ad_sample`、`ls_ad_environment`、`ls_ad_player`、`ls_ad_candidate`。这是**旧协议的现存代码**，不是数据组的新事件表。它没有自动接管游戏原有的 `ad_impression`。

新接入以[数据组埋点协议](../Analyzes/广告埋点对接.md)为准。只切换远程映射，不把 JSONL、决策文件或统计文件整包上传。即便有 `Sink`，没有游戏转发、授权或导出配置，也不能据此认定 BigQuery 已收到数据。
