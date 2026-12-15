# Decision · 从价格选择一个目标档

[架构总览](../Analyzes/广告SDK代码分层.md) · [输入类](../../Core/Decision/Data/AdTierModelInput.cs) · [选档实现](../../Core/Decision/AdDecision.cs)

```mermaid
flowchart TD
    Host[宿主与请求格式] -->|5 项| Fixed[固定数据]
    Host -->|4 项游戏历史| Series[序列信息]
    Stats[Statistics 同格式历史] -->|10 项广告特征| Series
    Fixed --> Input[AdTierModelInput]
    Series --> Input
    Input --> Model[AdTierModel 预测下一次同格式展示的 eCPM]
    Model -->|美元每千次展示| Select[AdDecision 选档]
    Bands[当前格式的价格分界] --> Select
    Select -->|目标档| Routing[Routing 映射单元]
    Select -.-> Event[Tracking 记录预测价和目标档]
```

## 固定数据 · 5 项

| 训练字段 | 推理时从哪里读 |
| --- | --- |
| `country`、`device_brand`、`language` | `Samples.Environment` 返回的国家、品牌和语言代码。国家不从语言推断 |
| `os_version` | 环境的系统版本，取第一个点号之前的部分。建议宿主提供规范化版本号 |
| `ad_format` | 当前路由的 `INTER` 或 `REWARDED` |

## 序列信息 · 14 项

| 训练字段 | 推理时从哪里读 |
| --- | --- |
| `install_days` | `Environment.InstallDays`，宿主提供首次触达至今天数 |
| `active_days_7d`、`session_duration`、`play_time_today` | `Samples.Player` 返回近七天活跃天数、本次游戏会话秒数和当日已结算游戏秒数 |
| `ecpm_lag_1`、`ecpm_lag_2`、`ecpm_lag_3` | [Statistics](Statistics.md) 同格式最近三笔已结算价格，最新在前 |
| `ecpm_mean_3`、`ecpm_mean_10`、`ecpm_std_10` | 最近最多 3、10 笔的均值和最近最多 10 笔的总体标准差，分母为实际笔数 |
| `seconds_since_last_ad` | 快照时间减最近确认展示时间，毫秒转秒。无展示或时钟倒退时为空 |
| `session_ad_count`、`today_ad_count`、`history_ad_count` | 本次 SDK 运行展示数、UTC 当日展示数、历史已结算收益笔数 |

宿主字段从内存读取，跨启动所需的游戏数据由游戏维护。缺失数值留空，缺失字符串用 `UNKNOWN`。关闭本地统计时 10 项广告特征为空。训练端需对齐 UTC 日界和 SDK 会话口径。

## 输出与回退

每种格式在路由创建和正常关闭后各预测一次。预测期间基准可先加载和展示。加载结果、重试、迟到收益及展示失败都不会单独触发预测。换轮或退出后旧结果失效。

`AdTierModel` 返回可空美元 eCPM。基准单独保留，N 个梯度需要 N−1 个正数、有限、严格递增的分界。价格等于分界时进入较高档。例如梯度从 P5、P15、P25 开始，前两个分界为 6.856 和 10.1298，预测 7 落在 `[6.856, 10.1298)`，选择 P15。分界是配置，不能作为预测结果上报。

只配置基准、缺模型或分界无效时跳过推理。模型抛错、返回空、负数或非有限值时只用基准。零是有效预测。当前提供委托入口，尚未内置 CatBoost 模型。

## 旧版迁移

将旧 `AdTierModel` 子类改成 `AdTierModelInput → Task<double?>` 函数，交给 `AdsConfig.Model` 或 `AdFlow` 的 `model`。移除 `runtime` 参数，改用 `Samples` 和 `Statistics`。已移除 `IAdDecisionRuntime`、`AdDecisionRuntime`、`AdDecisionHistory` 和双分支预推。旧 `AdsDecision` 文件不再读写，升级时保留原文件。
