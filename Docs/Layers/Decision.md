# Decision · 从价格选择一个目标档

[架构总览](../Analyzes/广告SDK代码分层.md) · [输入类](../../SDK/Runtime/Decision/Data/AdTierModelInput.cs) · [选档实现](../../SDK/Runtime/Decision/AdDecision.cs)

```mermaid
flowchart TD
    Host[AdsConfig.ModelContext · 推理前只读一次] -->|地区名称或代码| Country[AdCountry · 统一地区代码]
    Country --> Fixed[固定数据]
    Host -->|品牌、系统版本、语言| Fixed
    Request[Flow] -->|广告格式| Fixed
    Host -->|4 项游戏历史| Series[序列信息]
    Tracking[Tracking 展示和收益事件] --> Stats[Features 同格式历史]
    Stats -->|历史快照| Build[计算 10 项广告特征]
    Build --> Series
    Fixed --> Input[AdTierModelInput]
    Series --> Input
    Input -->|每轮最多一次| Model{模型预测 P 有效？}
    Input -->|快照复用同一对象| Before[PredictionInput · 预测前截止序号和候选]
    Stats -->|同一时点的最近三次展示| Before
    Model -->|有效，查当前格式分界| Freeze[冻结常规档 N = Tier P]
    Model -->|不可用、待结算或无效| Last{是否有同格式已结算价格？}
    Last -->|有，按末价常规选档| Select[AdDecision 采用目标]
    Last -->|无，使用 Base| Select
    Bands[当前格式的价格分界] --> Freeze
    Freeze --> Eligibility
    Country --> Eligibility{该格式开启且该地区梯度递增？}
    Eligibility -->|确认展示自然关闭且已授权| Probe{三笔普通展示均已结算且满足连跌？}
    Eligibility -->|其他情况| Normal[常规请求 N]
    Stats -->|冻结的 A、B、C| Probe
    Probe -->|否| Normal
    Probe -->|是| Higher[按 C × 1.25 查档，最多比 N 高一档]
    Higher --> CanProbe{H 高于 N 且频控允许？}
    CanProbe -->|否| Normal
    CanProbe -->|是| Check{Flow 核对 Base 与 N、H}
    Check -->|通过，采用 H| Select
    Check -->|跳过上探| Normal
    Normal --> Select
    Select -->|冻结常规相邻低档或上探前的 N| Backup[本轮唯一后备档]
    Select -->|初始目标| Units[AdUnitConfig 映射单元]
    Flow -->|当前档明确失败与剩余额度| Lower{TryLower 仍有后备和额度？}
    Backup --> Lower
    Lower -->|是，取出后清空| Units
    Lower -->|否，使用 Base| Units
    Units -->|当前单元 ID| Flow[Flow 备货]
    Select -->|预测价与档位| Flow
    Select -.-> Event[Tracking 记录预测价和目标档]
    Before --> Event
    Select -->|采用时重新观察候选| Adopted[Adopted · 采用时截止序号和库存]
    Adopted --> Event
    Event -->|选档摘要| Summary[ls_ad_decision]
    Event -->|同键的实际输入和两段库存| Snapshot[ls_ad_snapshot]
    Event -->|LocalFiles| Local[本地调试 JSONL]
```

## 本地价格模型

```mermaid
flowchart LR
    Init[AdsManager.Init] -->|有效梯度且未注入 Model| Asset[Resources/AdsManager/model.bytes]
    Init -->|显式注入| Custom[宿主 AdTierModel]
    Asset -->|TextAsset.bytes| Reader[EcpmModelReader]
    Reader -->|GZip 解压| Check{ECPM v1 和结构有效？}
    Check -->|是| Local[EcpmModel · 只读参数]
    Check -->|否| Failed[模型不可用]
    Local -->|输入名称和列序| Bind[EcpmPredictor · 初始化绑定]
    Frozen[同格式 19 项冻结输入] -->|每轮检查| Ready{有末价且最新展示已结算？}
    Ready -->|否| Fallback[已结算末价或 Base]
    Ready -->|是| Project[投影 9 项入选特征]
    Bind -->|按模型列序读取| Project
    Project -->|类别原文和单精度数值| Score[逐树取叶、双精度累加、缩放和偏置]
    Score -->|原始分数| Restore[按训练目标还原美元 eCPM]
    Frozen -->|双精度最近实收价| Restore
    Restore -->|有效预测| Choose[AdDecision 冻结常规档]
    Restore -->|输出异常| Fallback
    Failed --> Fallback
    Fallback --> Choose
    Custom -->|可异步返回| Choose
```

[内置资源](../../SDK/Runtime/Decision/Model/Resources/AdsManager/model.bytes) 来自 `ecpm-v1`。Unity 由 `Resources.Load<TextAsset>("AdsManager/model")` 读取，离线构建嵌入同一份文件。读取器检查压缩长度、文件头、版本、数值、索引、树深和尾部。移动端单次解压上限为 16 MiB，用于限制损坏长度造成的内存分配。[二进制格式](../../Training/README.md#8-导出和反读验证)

[对称树计算](../../SDK/Runtime/Decision/Model/EcpmModel.cs) 逐层比较类别或单精度数值。数值严格大于阈值走右支，缺失走文件记录的方向。每棵树的第一层对应叶下标最低位。所有树按训练顺序累加，最后乘以缩放并加偏置。

[EcpmPredictor](../../SDK/Runtime/Decision/Model/EcpmPredictor.cs) 在初始化时按文件列名绑定读取方法。`ecpm-v1` 使用国家、格式、最近三次实收价、近 3 次和近 10 次均价、近 10 次总体标准差、已结算笔数。每次计算使用独立的栈内数值区，缺失价格按 NaN 进入对应分支。19 项候选输入仍完整保留在预测前快照。

`ecpm-v1` 预测变化量，最终价格为 `max(0, LastEcpm + raw)`。例如美国插屏只有一笔已结算价格 8 时，模型输出约 −1.340，还原后约 6.660。`direct` 直接使用原始值，`log` 使用 `exp(raw) - 1`。三者均先还原再取非负下限，非有限结果视为无有效预测。[训练侧还原](../../Training/Ecpm/Train/targets.py)

### 模型验证与开销

[模型回归](../../Test/AI.Test/Decision/EcpmParityTest.cs) 读取[同批 32 条对照输入](../../Test/AI.Test/Decision/EcpmExamples.json)。这些输入保留已计算的近十笔均值和标准差，价格与原始 CatBoost 完全一致。测试还覆盖全部九个等值分界。测试数据仅编入离线测试工程。

本机 i5-13600KF 使用 .NET 10 Release，预热后交替执行插屏和激励共 10,000 次。内置资源读取、解压和绑定一次约 0.34 ms，累计托管分配 225,384 字节，含临时缓冲。纯推理每次分配 0 字节，`AdTierModel` 委托每次约 6.7 μs、分配 80 字节，包含 `Task` 返回值。输入已冻结，计时范围从调用模型开始。不同运行的 JIT 和调度会影响耗时。

Unity 6000.6.11f1 的独立工程通过 `Resources.Load<TextAsset>` 读取包内文件，正式 SDK 委托复算 4,534 条 Python 样本，最大绝对价差小于 `1e-15`，参考档位一致。编辑器内预热后 10,000 次平均约 5.9 μs。通过 `AdsManager.Init` 配合本地模拟平台确认双格式冷启动、关闭后选档和版本上报。以上为桌面测量，真机 IL2CPP 开销留待游戏构建验收。

## 固定数据 · 5 项

| 训练字段 | 推理时从哪里读 |
| --- | --- |
| `country`、`device_brand`、`language` | [AdModelContext](../../SDK/Runtime/Decision/Data/AdModelContext.cs) 的 `Country`、`DeviceBrand`、`Language`。`Country` 统一为大写地区代码 |
| `os_version` | 环境的系统版本，取第一个点号之前的部分。建议宿主提供规范化版本号 |
| `ad_format` | Flow 当前处理的 `INTER` 或 `REWARDED` |

宿主可传二字码、三字码、英文或简体中文地区名。` us `、`USA`、`United States` 和 `美国` 均得到 `US`。匹配时去除首尾空白并忽略大小写，未知值为 `UNKNOWN`。词表含 ISO 3166-1 和 CLDR 的 `XK`。语言单独使用，`fr-CA` 等语言标签无法作为国家输入。[地区映射](../../SDK/Runtime/Decision/Data/AdCountry.cs)

## 序列信息 · 14 项

| 训练字段 | 推理时从哪里读 |
| --- | --- |
| `install_days` | `InstallDays`，宿主提供首次触达至今天数 |
| `active_days_7d`、`session_duration`、`play_time_today` | `ActiveDays7D`、`SessionSeconds`、`TodayPlayTime`，近七天活跃天数、本次游戏会话秒数和当日已结算游戏秒数 |
| `ecpm_lag_1`、`ecpm_lag_2`、`ecpm_lag_3` | [Features](../../SDK/Runtime/Decision/Features/AdStatisticsSnapshot.cs) 同格式最近三笔已结算价格，最新在前 |
| `ecpm_mean_3`、`ecpm_mean_10`、`ecpm_std_10` | 最近最多 3、10 笔的均值和最近最多 10 笔的总体标准差，分母为实际笔数 |
| `seconds_since_last_ad` | 快照时间减最近确认展示时间，毫秒转秒。无展示或时钟倒退时为空 |
| `session_ad_count`、`today_ad_count`、`history_ad_count` | 本次 SDK 运行展示数、UTC 当日展示数、历史已结算收益笔数 |

宿主字段从内存读取，跨启动所需的游戏数据由游戏维护。缺失数值留空，缺失字符串用 `UNKNOWN`。关闭本地统计时 10 项广告特征为空。训练端需对齐 UTC 日界和 SDK 会话口径。

`PredictionInput.ModelInput` 保存本次规则或模型实际使用的只读输入。预测失败时，如已调用模型仍可核对输入。仅基准、分界无效或两条选档路径均关闭时跳过宿主读取，`ModelInput` 为空，决策地区记 `UNKNOWN`。`PredictionInput.RecentShows` 提供当时可见的三笔确认展示，统计关闭时为空值，启用且无历史时为空数组。[采集时点](Tracking.md)

## Features · 广告历史

`AdStatisticsSink` 订阅 [Tracking.Events](../../SDK/Runtime/Tracking/Events/IAdEventSink.cs) 中的展示和收益事件。选档通过 `IAdStatisticsReader.Read(format)` 取得快照，模型输入只接触 [IAdModelHistory](../../SDK/Runtime/Decision/Data/AdTierModelInput.cs) 的只读历史。上探历史和写入契约由 [Features](../../SDK/Runtime/Decision/Features/AdProbeHistory.cs) 管理。激励与插屏分别统计，同格式的基准和梯度共享历史。[统计更新](../../SDK/Runtime/Decision/Features/AdStatistics.cs)按 `ShowSubmitted` 建立关联，`ShowSucceeded` 计展示。原展示机会暂存提前到账的收入，确认后结算，迟到收入按原展示顺序插入。`ShowClosed` 和 `ShowFailed` 清除未确认关联，已确认的展示仍可接收迟到收入。

```mermaid
flowchart TD
    Submitted[ShowSubmitted · 固定 ShowId 和动作] --> Link[同格式展示关联]
    Confirm[ShowSucceeded · 首次确认] --> Link
    Pay[RevenuePaid · 有效且去重] --> Link
    Link -->|确认时分配序号| Recent[RecentShows · 最新三次确认展示]
    Link -->|确认与收益均到达| Paid[按原 ShowId 和展示序号结算]
    Paid -->|仍在窗口才补值| Recent
    Paid --> Prices[RecentEcpm · 最近十笔已结算价格]
    Recent --> Persist[分格式统计存档 v1]
    Prices --> Persist
    Link -->|展示待结算或已持有去重键| Persist
    End[ShowFailed 或 ShowClosed] -->|未确认时清除对应关联| Link
    Probe[实际发单及首个机会结束] -->|时间、结束序号和结果| Persist
    Persist -->|下次启动按格式读取| Check{版本、格式与窗口有效？}
    Check -->|是| Restored[恢复历史并重置本次运行展示数]
    Check -->|缺失或无效| Empty[该格式从空历史开始]
```

| 数据 | 保存到手机 | 用途 |
| --- | --- | --- |
| `SessionDisplayed`、`CapturedUtcMs` | 否 | 本次运行展示数、快照读取时间 |
| `TodayDisplayed`、UTC 日期 | 是 | 跨日清零，读取时也检查日期 |
| `LastShowUtcMs`、累计展示序号 | 是 | 计算展示间隔、排列迟到收益 |
| `RecentShows` | 是 | 最近三笔确认展示，最新在前。每笔记录 `ShowId`、`Order`、`DisplayedUtcMs`、`Source`、`RevenueUsd`、`RevenueUtcMs`。`IsSettled` 由金额是否已知确定，真实零收入也已结算 |
| `Paid`、`RecentEcpm` | 是 | 成功展示且收到有效收益才计入，保留最近十笔美元收益 × 1000，包含真实零值 |
| 最近最多 128 条展示关联 | 是 | 按 `ShowId` 关联，按 `RevenueId` 去重，优先淘汰已结算记录 |
| `Probe` | 是 | 最近三笔真实发单时间、最近一次决策与结果、结束序号、之后新增的普通展示次数及时间校验信息 |

`LocalStatistics` 默认开启。首版统计存档写入 `AdsStatistics/<格式>.json`，约一秒合并写入，失焦或退出时刷新。启动时校验 `Version=1`、`Format` 以及 `Prices`、`Shows`、`RecentShows` 三个必需集合。最近展示条数应等于累计确认展示数与 3 的较小值，待结算的展示也占一个位置。文件缺失或校验失败时，该格式从空历史开始，下一次统计变化后保存新文件。

国家切换沿用同格式历史。`Source` 区分普通基准 `Base`、常规梯度 `Normal`、上探高档 `Probe`、上探失败后原常规档 `ProbeNormal`、上探轮基准 `ProbeFallback`、跨轮复用上探梯度 `ReusedProbe` 和来源未知 `Unknown`。只有 `Base`、`Normal` 计入连跌判定和恢复次数。[记录定义](../../SDK/Runtime/Decision/Data/AdShowRecord.cs)

## 输出与回退

[AdDecision](../../SDK/Runtime/Decision/AdDecision.cs) 先按有效预测 P 冻结 `N = Tier(P)`。[AdProbePolicy](../../SDK/Runtime/Decision/Probing/AdProbePolicy.cs) 使用读取输入时的最近三笔同格式确认展示，按时间从早到晚为 A、B、C。三笔均须为已结算的普通展示，C 对应刚关闭的展示。模型返回及实际发单时，A 距当前时间最多 30 分钟。满足 `A > B > C > 0` 和 `C ≤ 0.8 × A` 时，计算 `S = C × 1.25`，`H = min(Tier(S), N + 1)`。候选低于或等于 N、N 已到最高档时均保留 N 和上探额度。

仅在 `H > N` 且频控通过时复核 Base、N 和 H。实际高档请求间隔至少 30 分钟，上轮结束后须有三次新的普通展示，每个安装每格式滚动 24 小时最多三次。高档取得加载权时登记，`ProbeNormal` 与 H 共用一次额度和原预测价。参数来自[历史回放](../Analyzes/AppLovin-MAX-广告变现策略总结.md#参数依据)。

`AdsConfig.InterstitialProbe` 与 `RewardedProbe` 分别经 `AdFlowConfig` 进入对应的 `AdUnitConfig`。同时满足开关开启、至少两个有效梯度、地区已知、游戏确认梯度实际底价严格递增时，`CanProbe` 才放行。底价确认使用当前地区的本地配置，`Tracking.FloorUsd` 仍仅用于调试。[首测接入](../../SDK/README.md#美国插屏实验)

每种格式在启动和正常关闭后选档。上探未发出、机会无库存、提交后失败、未消费到期或配置失效时恢复一轮常规选档。预测期间基准可先加载和展示。换轮使旧预测失效，原在途梯度继续等待平台终态，成功后仍可按原加载来源复用。

[AdUnitConfig](../../SDK/Runtime/Decision/Configuration/AdUnitConfig.cs) 按格式复制并校验单元表。Base 缺失时只停用该格式，后续单元空白、重复或分界无效时只使用有效 Base。`AdUnitIds[档位编号 - 1]` 从基准开始，后续梯度按价格升序排列。采用目标时冻结唯一后备档，常规为相邻低档，上探为 `NormalTier`。`TryLower` 仅在当前档明确加载失败时取一次后备档，后备失败、没有相邻低档或额度耗尽时直接切到 Base，沿用原目标与参考价。[发单时机](Flow.md)

`AdTierModel` 返回可空美元 eCPM。基准单独保留，N 个梯度需要 N−1 个正数、有限、严格递增的分界。价格等于分界时进入较高档。例如梯度从 P5、P15、P25 开始，前两个分界为 6.856 和 10.1298，预测 7 落在 `[6.856, 10.1298)`，选择 P15。分界是配置，不能作为预测结果上报。

内置模型遇到最新展示待结算时跳过计算。缺模型、推理失败或返回无效价格时，同样回退到冻结输入的最近已结算价格，零价有效。这类回退只走常规路径。无可用价格或分界无效时用 Base。回退参考价只记入 `reference_ecpm`，常规请求的 `predicted_value` 留空。迟到实收只进入下一次读取的历史。

## 宿主输入与档号

Ant 使用 `AntAdUnits` 维护 Android 插屏的 Base、十档单元和九个分界。iOS 插屏和双端激励各用单 Base。`AntAdConfigSource.ReadModelContext` 在预测前取得本轮 MAX 国家码，合并 `AntAdFeatures` 的品牌、系统主版本、系统语言、安装天数、七日活跃天数、前台会话秒数和当日已结算秒数。`ecpm-v1` 从 19 项候选中读取国家、广告格式和 7 项同格式广告历史。[宿主输入和升级窗口](../Analyzes/Ant接入新广告SDK第二阶段方案.md#6-13911-对局上下文与特征)

宿主通过 `config.ModelContext` 返回 `LSFramework.Ads.Decision.Data.AdModelContext`。每次推理调用一次，读取抛错时本轮回退基准。关卡、对局和奖励类型通过 `UpdateGameContext` 或展示请求传入。

`AdTier.Base` 为 1。业务按 `(int)tier` 读取编号，首个价格梯度为 2，十个梯度对应 2 至 11。价格分界用于查档，`Tracking.FloorUsd` 提供本地诊断信息。
