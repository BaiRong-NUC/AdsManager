# Storage · 设备存档与调试文件

[架构总览](../Analyzes/广告SDK代码分层.md) · [文件字段](../Analyzes/广告埋点对接.md#本地保存什么) · [上报与授权](Tracking.md#firebase-出口)

| 数据 | Unity 持久化根目录下的相对路径 | 默认行为 |
| --- | --- | --- |
| [历史特征摘要](../../SDK/Runtime/Storage/Statistics/AdStatisticsFileStore.cs) | `AdsStatistics/<格式>.json` | `LocalStatistics` 默认开启，首版存档 `Version=1` 保存三次确认展示、十笔已结算价格和回调关联。可替换 `StatisticsStore`，字段见 [Decision](Decision.md) |
| [事件明细](../../SDK/Runtime/Storage/Tracking/AdJsonLinesSink.cs) | `AdsTracking/ads-yyyy-MM-dd-<ticks>.jsonl` | `SchemaVersion=1`。`LocalFiles` 优先采用游戏显式设置，默认按 `Application.isEditor` 和 `Debug.isDebugBuild` 判断，编辑器或开发包开启，正式包关闭 |

```mermaid
flowchart LR
    Tracking[Tracking] -->|确认展示和结算| Stats[Decision/Features]
    Load[取得上探高档 H 加载权] -->|登记一次 UTC 时间与决策键| Stats
    Stats -->|发单前保存成功| Request[请求高档 H]
    Request -->|明确失败且本轮仍可退档| Recover[同轮请求 N，沿用原上探记录]
    Stats -->|发单前保存失败| Cancel[撤销登记并释放加载权]
    Stats -->|分格式保存| Storage[IAdStatisticsStore]
    Storage -->|启动恢复| Stats
    Stats -->|读取历史| Decision[Decision]
    Tracking -->|LocalFiles 开启| File[AdJsonLinesSink]
    File --> Log[本机 JSONL 调试分卷]
```

`Application.persistentDataPath` 是默认根目录。游戏可以提供 [IAdStatisticsStore](../../SDK/Runtime/Storage/Statistics/IAdStatisticsStore.cs) 按格式加载和保存统计摘要。恢复失败时从空历史开始。`FlushTracking()` 刷新本地统计与调试文件。

JSONL 每次启动首次写入新建分卷，按 UTC 日期和容量轮转。单写线程的队列容量为 512 条，达到 20 条提前刷新，保留最近 3 个 UTC 日、自有分卷合计上限 5 MiB。用 `Dropped` 核对丢弃数。

## 上探频控

首版统计 JSON 中 `Probe` 跟随同格式历史保存。H 发单前登记一次 `Starts`，回到 N 沿用原时间和决策键，N 确认展示并正常关闭时记 `NormalFallback`。其余变更合并写入。重启遇到 `Pending` 时，保留已用次数，将结果记为 `Interrupted`，从恢复时的展示序号重新积累。损坏的频控记录单独隔离 24 小时，覆盖完整的滚动限次窗口。首次安装没有文件时可正常积累历史。
