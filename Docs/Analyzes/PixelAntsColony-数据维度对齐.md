# Pixel Ants Colony 训练与推理特征对照

**SDK 提供 19 项候选输入。** 游戏通过 `AdsConfig.ModelContext` 提供 8 项，Flow 提供格式，SDK 从同格式历史计算 10 项。训练端从 BigQuery 按 `decision_id` 关联两个点位，`ls_ad_decision` 提供 `decision_country` 和 `ad_format`，`ls_ad_snapshot` 提供其余 17 个同名字段。调试时用本地 `DecisionSelected.Data.PredictionInput.ModelInput` 核对。[上报点位与本地存档](广告埋点对接.md) · [训练字段配置](../../Training/Config/features.yaml)

[首版离线模型](../../Training/README.md#本次结果) 选用其中 9 项，包含国家、广告格式、最近三次价格、近 3 次均价、近 10 次均价及总体标准差、已结算笔数。所有地区共同拟合，同格式历史分别计算。[SDK 特征绑定](../../SDK/Runtime/Decision/Model/EcpmPredictor.cs) 按文件列序读取，类别分别使用地区代码和 `INTER` / `REWARDED`，数值缺失保留独立方向。

**Ant 已接入 8 项宿主输入。** `AntAdConfigSource.ReadModelContext` 读取 MAX 国家码，`AntAdFeatures` 提供设备品牌、系统主版本、系统语言和四项游戏统计。设备信息缺失时用 `UNKNOWN`，数值尚无可靠历史时用 `null`。老玩家首次建档后，游玩秒数从下一个 UTC 日开始提供，七日活跃天数从第 7 个 UTC 日开始提供。[采集和迁移规则](Ant接入新广告SDK第二阶段方案.md#6-13911-对局上下文与特征)

## 固定数据（5 项）

| 训练字段 | SDK 输入 | 取值及 BigQuery 对照 |
| --- | --- | --- |
| `country` | `Country` | 宿主提供地区，`United States`、`美国`、`USA` 统一为 `US`。远程为 `decision_country`，`geo.country` 单列核对 |
| `device_brand` | `DeviceBrand` | Android 厂商名去首尾空格转小写，iOS 为 `apple`。对照 `device.mobile_brand_name` |
| `os_version` | `OsVersion` | 系统主版本，如 `14.2` 取 `14`，对照 `device.operating_system_version` |
| `language` | `Language` | 系统语言代码，如 `en`，对照 `device.language` |
| `ad_format` | `Format` | Flow 传入。JSONL 顶层为 `INTER` / `REWARDED`，模型快照中分别为 `0` / `1` |

## 序列信息（14 项）

前四项由游戏提供，跨启动数据由游戏保存。其余十项由 SDK 从内存快照计算，插屏和激励独立，同格式合并不同广告单元。

| 训练字段 | SDK 输入 | 计算方法或本地来源 |
| --- | --- | --- |
| `install_days` | `InstallDays` | 当前 UTC 日期减去首次打开日期，首日 0。历史表取 `user_first_touch_timestamp` |
| `active_days_7d` | `ActiveDays7D` | 今天和前 6 天有前台参与或关卡活动的天数，范围 0–7 |
| `session_duration` | `SessionSeconds` | 当前进程的前台累计秒数，失焦、系统暂停期间暂停计时。历史表按 `ga_session_id` 找 `session_start` |
| `play_time_today` | `TodayPlayTime` | 当天按 `unit_id` 保留最近一次有效的 `level_end.play_time`，累加毫秒再向下取整为秒 |
| `ecpm_lag_1` | `LastEcpm` | `Prices` 中最近一笔已结算的美元 eCPM |
| `ecpm_lag_2` | `SecondEcpm` | 倒数第二笔已结算价格 |
| `ecpm_lag_3` | `ThirdEcpm` | 倒数第三笔已结算价格 |
| `ecpm_mean_3` | `MeanLast3Ecpm` | 最近最多 3 笔已结算价格的均值 |
| `ecpm_mean_10` | `MeanLast10Ecpm` | 最近最多 10 笔已结算价格的均值 |
| `ecpm_std_10` | `StdLast10Ecpm` | 同一窗口的总体标准差，分母为实际笔数，只有一笔时为 0 |
| `seconds_since_last_ad` | `SecondsSinceLast` | 快照时间减 `LastShowUtcMs`，毫秒转秒。无展示或时钟倒退时为空 |
| `session_ad_count` | `SessionAdCount` | `SessionDisplayed`，本次 SDK 运行确认展示数，重启清零 |
| `today_ad_count` | `TodayAdCount` | `TodayDisplayed`，按 UTC 日累计确认展示 |
| `history_ad_count` | `HistoryAdCount` | `Paid`，该格式累计有效结算笔数，含零收入 |

`RecentShows` 保留最近三次确认展示，包括待结算记录。价格特征只用当时已结算的 `Prices`。例如按时间先后为 `8 → 待结算 → 5.6`，中间一笔到账前，这三次展示还无法用于连续降价判断。

## 样本核对

`snapshot.features` 保留模型实际读取的输入。`selection_reason=PriceDecay` 时，`summary.reference_ecpm` 和两笔梯度请求的 `predicted_value` 都是预测价 P。`summary.ecpm_lag_1` 是最新确认展示自身的实收 C，`summary.probe_ecpm` 是判定价 `C × 1.25`。上探以 `normal_tier = Tier(P)` 为起点，最多升一档。H 失败后 `ProbeNormal` 沿用冻结的 `normal_tier`，两笔加载分别归因，首次机会窗口从 H 发单时起算。

最新展示待结算时，`summary.ecpm_lag_1` 留空，`snapshot.features.ecpm_lag_1` 仍可为更早的有效实收。缺少有效预测时按上一笔已结算价或 Base 常规备货，梯度请求省略 `predicted_value`。训练端按事件来源读取两组历史，避免用策略字段填补输入缺失。

- **时点**　预测前读取一次宿主。`through_sequence` 对应本地 `PredictionInput.ThroughSequence`。训练读取 `snapshot.features`，`inventory_before` 记录当时库存，`inventory_adopted` 只用于核对采用时的变化。历史 SQL 用展示时间近似，排除同微秒及以后记录。
- **匹配**　快照缺失时 `snapshot` 为空。只有 `input_status` 为 `ready` 或 `no_statistics` 时才恢复输入。快照和摘要同名的历史价格取快照值。`recent_shows` 中保留的待结算位置与价格序列分别解析。
- **缺失**　未知数值留空，未知地区为 `UNKNOWN`，真实零值保留。关闭本地统计时十项广告特征为空。`platform`、`traffic_source`、安装标识、版本和时间用于核对。
- **标签**　历史价格模型的 `target_ecpm` 为当次有效美元收入 × 1000。主动上探拟训练的 `revenue_per_decision_usd` 为一次决策的美元实收，含基准兜底。[策略和观察窗口](AppLovin-MAX-广告变现策略总结.md#训练与发布)

<details>
<summary>历史 BigQuery 数据核对（2026-12-14，Android）</summary>

原表为 `pixel-ants-colony.analytics_547473200.events_intraday_20261214`。按 `stream_id + user_pseudo_id` 近似一次安装。GA 属性日和会话与 SDK 的 UTC 日及运行周期分别核对。历史查询的 `history_ad_count` 受回溯窗口限制。

| 核对项 | 结果 |
| --- | --- |
| 游玩时长 | 123,599 局有唯一且有序的开始和结束，123,402 局有有效终值。`play_time` 中位数 164,861，配对经过时间中位数 172.925 秒，支持按毫秒换算。暂停和后台规则仍需游戏确认 |
| 收益 | `ad_impression` 392,517 条，`Ad_Impression_Revenue` 392,505 条。只取一套收益。2% 抽样中 `value` 为双精度，未见 `flag`、`ad_unique_id` |
| 历史缺口 | 当日缺少加载请求、结果和失败事件，填充率与完整机会收益留空。按安装排除可识别的测试流量 |
| 额外分析维度 | 渠道与版本、对局结果、复活、道具、金币、前台参与秒数和激励用途可独立分析。`engagement_time_msec` 和已结算对局时长分别统计 |

</details>

[SDK 输入定义](../../SDK/Runtime/Decision/Data/AdTierModelInput.cs) · [BigQuery 入口](../../Training/Dataset/Decisions/decisions.py) · [快照解码](../../Training/Dataset/Decisions/decision_snapshot.py) · [历史推理表](../Old/PixelAntsColony-推理特征值.docx) · [历史训练表](../Old/PixelAntsColony-训练特征值.docx)
