# Pixel Ants Colony · 固定数据与序列信息

**对齐目标：同一安装、同一时刻，数据组和客户端能否算出相同的值？** 下表左列是建议交付名，不是要求新增同名埋点。只分两类：固定数据取当时已知的单值，序列信息从此前事件按时间提取。

数据源：`pixel-ants-colony.analytics_547473200.events_intraday_20261214`。2026-12-15 只读核查。事件计数、关卡时间配对使用整张日表，字段与示例用 2%～5% 的独立存储块抽样。未按版本或测试设备过滤，用于核对结构，不作线上效果判断。样本为 Android，不推断 iOS。

## 一、固定数据：从 BigQuery 直接取值

“固定”指一条样本取一个值，不是永远不变。`UP` 表示 `user_properties`，`EP` 表示 `event_params`，按键读取 `value` 中相应类型。下列字段均在样本中见到，可能缺值。

| 建议字段 | 维度 | BigQuery 来源 | 类型、示例和取值约定 |
| --- | --- | --- | --- |
| `country`、`region`、`city` | 国家、地区、城市 | `geo.country`、`geo.region`、`geo.city` | 字符串；优先对齐国家。不是国籍，不用语言替代，城市默认不入模 |
| `platform`、`device_category` | 平台、设备类型 | `platform`、`device.category` | 字符串，如 `ANDROID` |
| `device_brand`、`device_model` | 品牌、型号 | `device.mobile_brand_name`、`device.mobile_model_name` | 字符串；不能直接等同设备性能等级 |
| `os_version`、`device_language` | 系统版本、系统语言 | `device.operating_system_version`、`device.language` | 字符串，不与游戏内语言合并 |
| `utc_offset_s` | 当地时区偏移 | `device.time_zone_offset_seconds` | 整数秒；不是小时 |
| `app_version`、`first_version` | 当前版本、首次版本 | `app_info.version`、`UP.first_version` | 字符串，如 `3.0.4`，不按小数解析 |
| `first_touch_us` | 首次触达时间 | `user_first_touch_timestamp` | UTC 微秒；不等于精确安装时间，不与 `UP.first_open_time` 混用 |
| `install_source` | 安装来源 | `app_info.install_source` | 字符串，和营销渠道分开 |
| `source`、`medium`、`campaign` | 首次获客归因 | `traffic_source.source`、`.medium`、`.name` | 字符串，有缺失；迟到归因不能回填早期决策 |
| `attribution_network`、`ad_group`、`creative` | 游戏归因 | `UP.network`、`UP.ad_group`、`UP.creative`、`UP.campaign` | `network` 样例 `Organic`、`APL_AntsColony`、字面量 `null`；不是联网方式。两套 campaign 分列 |
| `game_language` | 游戏语言 | `UP.language` | `English`、`Russian` 等 |
| `experiment_groups` | 分组快照 | `UP.test_group_1` 至 `UP.test_group_8` | 分列保留字符串，如 `16`。需数据组说明哪一列是广告实验 |
| `coins`、`slot`、`shuffle`、`pickup`、`magic` | 金币、道具状态 | `UP` 同名字段 | 数字字符串，安全转整数；只有历史记录时表示上次已知值 |
| `double_coin`、`fast_speed` | 游戏增益状态 | `UP.DoubleCoin`、`UP.fast_speed` | 前者 `True/False`；后者见 `600` 等数字字符串，计量单位待确认 |
| `sound`、`music`、`vibration`、`night_mode` | 游戏设置 | `UP` 同名字段 | 字符串开关，备选维度 |
| `session_number` | 会话序号 | `EP.ga_session_number` | 整数；不是当天启动次数 |
| `level_id`、`flag`、`entry_method` | 当前关卡、模式、进入方式 | `level_start` 的 `EP.level_id/flag/method` | 关卡按字符串保留，见 `500`、`12-14`；模式 `normal/daily`；进入方式见 `Normal/Restart_Active/Restart_Passive` |
| `ad_format`、`placement` | 广告类型和业务场景 | `ad_impression` 的 `EP.ad_format/placement` | `INTER/REWARDED`，版位见 `GameWin/Revive/Booster`。只有决策前已知才可用，预加载时未知不得从将来展示补齐 |

5% 抽样的 573,756 条事件中，国家有 573,756 个非空值，型号 569,776，`traffic_source.source` 513,046。非空不代表有效。`NULL`、空串、字面量 `null` 和占位值统一标记缺失；真实的 `0`、`False` 保留。

## 二、序列信息：按时间整理历史

建议保留**有序明细和汇总值**。例如最近三次 eCPM `[8, 5, 2]` 与 `[2, 5, 8]` 均值相同，趋势相反。下表窗口是对齐建议，不是已确定的模型配置。

| 建议字段 | 维度 | 已有事件或参数 | 建议计算口径 |
| --- | --- | --- | --- |
| `age_days` | 首次触达距今 | `user_first_touch_timestamp` | 向下取整 `(T_us - first_touch_us) / 86400000000`，首日为 0 |
| `active_days_7d`、`sessions_7d` | 活跃天数、会话频次 | `event_date`、`EP.ga_session_id` | 当天截至 T 加前 6 个属性日，按有前台参与或关卡行为的日期、会话分别去重 |
| `session_elapsed_s` | 本次会话已过时间 | `session_start` 和会话 ID | T 减本会话开始时间，含可能的后台间隔，不当有效游玩时间 |
| `engaged_s_session`、`engaged_s_today`、`engaged_s_7d` | 前台参与时长 | **全部事件**的 `EP.engagement_time_msec` | 去重后求和 ÷ 1000，按会话、当天、近 7 个属性日分别算。`screen_view` 也会携带，不能只筛 `user_engagement` |
| `play_s_today`、`play_s_7d` | 已结算对局游玩时长 | `level_end.play_time`、`unit_id` | 同一局只取一个有效终值，按结束日求和；暂按毫秒 ÷ 1000，不含尚未结束的局 |
| `current_round_s` | 本局已玩时间 | `ls_box_start/end`、`ls_background` 等的 `play_time` | 仅用本局 T 前最近有效读数；未确认字段语义前不要跨事件累加或替代终值 |
| `recent_rounds` | 最近 10 局明细 | `level_start`、`level_end` | 每局保留开始时间、模式、关卡、进入方式、结束时间、结果、时长、复活次数；无结束记录不是失败 |
| `win_rate_10`、`loss_streak` | 近期胜率、连续失败 | `level_end.success` 字符串 `True/False` | 按模式分组，最近最多 10 个有效终局算胜率并保留样本数；从最近结果向前数连续失败，退出是否算输需确认 |
| `restart_count`、`revive_count` | 重玩、复活 | `level_start.method`、`level_end.revive_times` | 按会话统计主动和被动重玩；每局仅纳入一次复活终值，不与 `level_up` 重复累加 |
| `booster_uses`、`coin_in_out` | 道具与经济行为 | `ls_take_booster.type`、`ls_add_coin.num`、`ls_spend_coin.num` | 当天分类型计次，金币获得和消耗分别汇总，核对支出正负号；不代替付费金额 |
| `recent_ads` | 最近 10 次同格式展示 | `ad_impression` | 每条保留时间、距 T 秒数、版位、单元、来源、币种、金额、关卡。插屏与激励分开，不混横幅 |
| `last_ecpm`、`mean_ecpm_3` | 上次价格、近三次均价 | `ad_impression.value/currency` | 单次美元金额 × 1000，按最近最多 3 条有效价格求均值，返回实际条数。零收入有效，未知不补零 |
| `since_last_ad_s`、`ad_gaps_s` | 广告新鲜度与节奏 | `ad_impression.event_timestamp` | T 减上次展示时间、相邻展示时间差，单位秒；首次无间隔 |
| `ad_count_session`、`ad_count_today`、`revenue_usd_7d` | 广告频次与收入 | `ad_impression` | 按格式分别计数、累计有效美元收益；不叠加 `Ad_Impression_Revenue` 或累计收益事件 |
| `reward_actions` | 激励行为偏好 | `ls_reward_ad.type/num` | 按 `revive/coin/extraslot/magic` 等类型统计频次。没有逐条关联前，不等于激励完成率 |

### 游玩时长怎么定

建议数据组分别交付 **前台参与秒数** 和 **已结算对局秒数**，不要相加。比如本局有三条 `play_time` 读数 `10000 → 25000 → 40000`，末条为结算值，按毫秒口径本局计 40 秒，不是 75 秒。

当日原表有 152,765 条 `level_start`、181,221 条 `level_end`。按安装和非空对局 ID 配对，仅取日内一开始、一结束、顺序正确的 123,599 局，其中 123,402 局有可解析的终值。终值中位数 164,861，配对经过时间中位数 172.925 秒；逐局计算 `play_time × 1000 / 经过微秒数`，中位数约 1.00，106,279 局落在 0.9～1.1。**支持毫秒解释，但不能证明是否扣除了广告、暂停或后台时间。** 跨日局、重复终局、未完成局需单列。

## 两类数据共用的对齐规则

- **样本时间 T**：正式以本次选档开始为准。历史日表没有对应请求时刻时，只能用展示前作为离线回放代理，不能称作真实发单输入。当前展示的 `value`、`ad_source`、实际单元和后续结果不能回填为输入。
- **关联与顺序**：按 `stream_id + user_pseudo_id` 近似一次安装，再加 `ga_session_id` 区分会话、`unit_id` 区分对局。ID 只做关联。按 `event_timestamp`、`event_bundle_sequence_id`、`batch_event_index` 排序；同时间无法判先后的事件不作先验。序列输出最新在前，保留时间和样本数。
- **窗口与缺失**：`event_date` 按 GA4 属性日，不是玩家本地日。查询需向前补足窗口；历史不足标明覆盖天数。没有历史的均价是 NULL，不是 0。仅在窗口覆盖完整且确实没有事件时次数才记 0。
- **验收范围**：正式对齐按应用版本、格式拆分，剔除可识别的测试安装并记录筛选前后数量。原表当日有 8 条 `ls_test_device`，不等于只需删除这 8 行。抽样只能验证字段，不可直接生成完整玩家序列。

**现有缺口**：当日原表有 392,517 条 `ad_impression` 和 392,505 条 `Ad_Impression_Revenue`，不能当成两笔收入。未见 `ls_ad_request`、`ls_ad_load`、`ls_fail_display`、`ls_ad`、`purchase`、`in_app_purchase`。不能据此给出真实加载成功率、加载耗时、失败重试、完整机会收益或付费历史，也不能把它们一律置零。后续事件见[埋点协议](广告埋点对接.md)。

**请数据组先确认**：① `play_time` 的单位、暂停规则及重复终局取值；② `level_end.method` 中重开、返回主页是否计失败；③ `UP.network` 与 `traffic_source` 的归因优先级、广告实验组键；④ 日界线和序列长度。建议双方先选同一批脱敏样本、同一个 T，对照固定值、最近三次广告明细和两种时长，再扩大字段范围。
