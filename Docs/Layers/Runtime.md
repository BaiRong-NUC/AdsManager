# Storage 与 Tracking/Firebase · 设备、文件与远程输出

[架构总览](../Analyzes/广告SDK代码分层.md) · [宿主配置](../../SDK/Runtime/Tracking/AdTrackingOptions.cs)

Storage 写本地文件，Tracking/Firebase 将协议事件交给 Unity Firebase。

| 数据 | Unity 持久化根目录下的相对路径 | 默认行为 |
| --- | --- | --- |
| [历史特征摘要](../../SDK/Runtime/Storage/Statistics/AdStatisticsFileStore.cs) | `AdsStatistics/<格式>.json` | `LocalStatistics` 默认开启，v3 保存三次确认展示、十笔已结算价格和回调关联，兼容 v1/v2。可替换 `StatisticsStore`，字段见 [Decision](Decision.md) |
| [事件明细](../../SDK/Runtime/Storage/Tracking/AdJsonLinesSink.cs) | `AdsTracking/ads-yyyy-MM-dd-<ticks>.jsonl` | `LocalFiles` 在编辑器和开发包默认开启，正式包默认关闭 |
| [外部分析](../../SDK/Runtime/Tracking/Firebase/FirebaseEventSink.cs) | 无自动上传目录 | 默认自动投递，游戏负责授权与 Firebase 初始化 |

根目录是 `Application.persistentDataPath`。摘要恢复失败时可从空统计继续；JSONL 后台队列容量 512 条，达到 20 条可提前刷新，自有分卷合计上限 5 MiB。排查缺失时核对 `Dropped`。本地明细不会自动补传到 Firebase。

## 远程输出的真实边界

```mermaid
flowchart TD
    Tracker[AdTracker] -->|LocalFiles| Local[本地 JSONL v2]
    Tracker -->|LocalStatistics| Stats[本地统计]
    Stats -->|历史快照| Decision[Decision]
    Tracker --> Sink{设置了自定义 Sink？}
    Sink -->|是| Host[自定义接收器]
    Sink -->|否| Map[FirebaseEventSink]
    Map -->|加载请求、加载结果、展示失败与收益| Shared[FirebaseReporter.LogEvent]
    Map -->|自动映射| Strategy[FirebaseStrategyEventSink]
    Strategy -->|ls_ad_decision 与 ls_ad_opportunity| Shared
    Game[游戏业务层] -->|按需发送 ls_ad_show 等业务点位| Shared
    Shared --> Reporter[UnityFirebaseReporter 检查授权并直报]
    Host -.可选转发.-> Firebase[Firebase Analytics]
    Reporter --> Firebase
    Firebase -->|已关联导出时| BQ[BigQuery]
```

默认使用 [FirebaseEventSink](../../SDK/Runtime/Tracking/Firebase/FirebaseEventSink.cs) 和[响应编码器](../../SDK/Runtime/Tracking/Firebase/NetworkResponseEncoder.cs)。自定义 `FirebaseEventSink(log, impression)` 时，`log` 自动接收决策、加载请求、加载结果、展示机会和展示失败五类事件，`impression` 接收收益事实及待合并字段。

`FirebaseEventSink.CreateMax(log)` 将已归属的 MAX 收益也交给 `log`。同一笔收益只选一个出口，见 [Host 配置](Host.md)。

[UnityFirebaseReporter.LogEvent](../../SDK/Runtime/Tracking/Firebase/UnityFirebaseReporter.cs) 是可复用的 Unity 发送方法。在 Unity 主线程调用，每次发送前检查游戏提供的就绪和授权条件。条件不满足时丢弃，不缓存补传。`null` 参数值省略，布尔值转 1/0，整数转 `long`，浮点转 `double`。参数超过 25 个、名称超长、字符串超过 100 字符、类型不支持或数值非有限时跳过整条事件并告警。此出口只控制经它发送的事件，不控制 Firebase 自动采集。

JSONL 和统计文件不整包上传。BigQuery 到达情况取决于游戏配置、授权、Firebase 投递与导出设置。
