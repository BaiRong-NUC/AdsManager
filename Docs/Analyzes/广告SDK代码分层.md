# 广告 SDK 代码分层

## 模型输入总览

**V1 估价格 → V2 估各档能否填充、值多少钱 → V3 比较每次展示机会的预期收益。** 三个阶段逐步扩展输入和预测目标，不要求手机依次运行三个模型。当前 SDK 仍用 [C# 规则](../../Core/Decision/AdTierModel.cs) 选档，只有 V1 已有[离线训练脚本](../../Core/Decision/Model/Training/TrainModel.py)。

```mermaid
flowchart TD
    Root[广告训练样本] --> Game[游戏业务数据] & Runtime[设备环境数据] & Core[广告行为数据] & Config[策略配置数据]
    Game --> G["游戏提供<br/>关卡、活跃天数<br/>付费情况、游戏时长"]
    Runtime --> R["Runtime 自动获取<br/>型号、系统、网络<br/>品牌与性能由宿主补充"]
    Core --> C["Core 自动采集<br/>加载、库存、展示<br/>奖励、收益、兜底"]
    Config --> P["Configuration 提供<br/>底价、配置版本<br/>策略版本、实验组"]
    G & R & C & P --> Tracker[AdTracker]
    Tracker --> File[本地 JSONL]
    Tracker --> Firebase[Firebase Analytics] --> BQ[BigQuery]
    BQ --> V1["V1 基础模型<br/>基准展示 eCPM"]
    V1 -->|增加候选档位、底价与加载结果| V2["V2 档位模型<br/>各档填充概率、展示 eCPM"]
    V2 -->|增加玩家、库存与兜底结果| V3["V3 综合决策<br/>每次机会预期收益、推荐档位"]
    classDef game fill:#e3f2fd,stroke:#4285f4,color:#17324d
    classDef core fill:#e8f5e9,stroke:#43a047,color:#17324d
    classDef config fill:#fff3e0,stroke:#fb8c00,color:#604020
    classDef model fill:#f3e5f5,stroke:#9575cd,color:#493669
    class Game,G game
    class Runtime,R,Core,C,Tracker core
    class Config,P config
    class V1,V2,V3 model
```

### 三个阶段的输入与输出

| 阶段 | 预测时输入 | 输出 | 验证依据 |
| --- | --- | --- | --- |
| V1 基础模型 | 格式、平台、系统主版本、品牌、型号，同安装同格式基准广告的最近 eCPM、近三次均值、历史次数、距上次收益秒数 | 下一次有收益回调的基准展示 eCPM（美元/千次），不直接输出档位 | 单次美元收益 × 1000，与直接用上次 eCPM 的误差比较 |
| V2 档位模型（规划） | V1 特征，加候选档位、生效底价、上轮结果及各档历史表现 | 每档两个值：加载成功概率、成功展示时的预期 eCPM | 实际加载成败与已归属的展示收益，未请求档没有标签 |
| V3 综合决策（规划） | V2 各档估计，加当时已知的玩家行为、场景、库存、缓存年龄、等待与兜底历史 | 每个目标档的预期美元收益/业务机会。决策层在满足展示率与等待限制的候选中推荐目标档 | 按 `ShowId` 归属实际收益，含基准兜底。确认未展示计零，收益未到不能当零。用对照实验比较策略 |

V3 比较 **目标档展示概率 × 目标档单次收益 + 基准兜底展示概率 × 基准单次收益**。两种结果互斥，单次收益为 eCPM ÷ 1000。目标就是基准档时只算一次。加载成功率不能直接当成展示概率。

### BigQuery 已有数据对照

**2026-12-14 实查 PDF Viewer，不是目标游戏。** 数据集 `pdf-app-b39bb.analytics_553074468`，应用 `com.octopus.pdf.viewer`。最新日表为 12 月 12 日，取 2026-12-06 至 12-12 七张日表，不含日内表，近期数据可能回补。原始 11,181 条，按流和安装排除窗口内出现 `SM-S9010` 或 `debug_event=1` 的测试流量及缺安装键记录（本次均为 0），保留 11,181 条、1,110 个安装。

| Android 版本 | 全部事件 | `ls_ad_impression` 收益记录 | 符合 V1 基准单元的插屏 |
| --- | ---: | ---: | ---: |
| 1.5.7 | 9,208 | 334 | 62 |
| 1.5.5 | 1,191 | 11 | 2 |
| 1.5.4 | 147 | 2 | 0 |
| 1.4.3 | 167 | 8 | 3 |
| 其余 10 个版本 | 468 | 0 | 0 |
| **合计** | **11,181** | **355** | **67** |

**V1 可复用 67 条基准插屏收益，涉及 28 个安装，没有激励收益样本。** 其余为开屏 172 条、横幅 93 条、原生 23 条。355 条都有唯一收益 ID、有效美元金额、单元和来源。此处按[训练 SQL](../../Core/Decision/Model/Training/ExtractSamples.sql)的单元口径核对，不与旧训练窗口合并。

| 数据来源 | BigQuery 实测可复用 | 缺口与限制 |
| --- | --- | --- |
| 游戏业务 | `user_first_touch_timestamp`、`traffic_source.source` 各 11,181/11,181。`ga_session_id` 4,925 条，`engagement_time_msec` 1,246 条 | 首次触达不等于安装，会话不等于启动，参与时长不等于有效游戏时长。未见关卡、付费、玩家分层字段 |
| 设备环境 | 国家 `geo.country`、平台、系统、版本各 11,181/11,181。品牌 10,948、型号 10,946 条。基准插屏国家 67/67，品牌与型号各 66/67 | 分析可复用，端侧需同口径输入。未见网络类型、性能等级参数 |
| 广告行为 | 按 `opportunity_id` 匹配，开屏 240/240、插屏 209/224 有对应结果。另 15 次插屏未配对，不计为失败 | **0/355 条收益有 `opportunity_id` 或 `show_id`**。无法把收入归给某次机会或兜底，不按时间猜测 |
| 策略配置 | `ad_unit_name` 可定位已展示单元 | 未见完整候选集、底价、配置版本与实验组。新版 `ls_ad_event`、`ls_ad_sample`、`ls_ad_environment`、`ls_ad_candidate`、`ls_ad_player` 均为 0 条 |

下面四张表说明 **新版 SDK** 的采集能力，不代表旧导出已经包含这些字段。「已采集」包括原始数据齐全、可直接推导的指标。「V1 已用」指离线脚本已使用。正式包默认关闭本地文件，游戏侧远程上报仍需验收。

### 1. 游戏业务数据

**V3 计划使用，当前需游戏接入。** 在 `Init` 前绑定 `Samples.Player` 返回 [AdPlayerSnapshot](../../Core/Tracking/Samples/AdPlayerSnapshot.cs)，安装天数和分层沿用 `Samples.Environment`。未授权时留空，保留真实的 `0` 和 `false`。

| 数据 | SDK 字段 | Firebase 参数 | 首用阶段 | 当前采集 |
| --- | --- | --- | --- | --- |
| 当前关卡 | `CurrentLevel` | `current_level` | V3 | 缺游戏关卡序号 |
| 累计游戏秒数 | `TotalPlayTime` | `total_play_time_sec` | V3 | 缺累计有效游戏时长 |
| 今日游戏秒数 | `TodayPlayTime` | `today_play_time_sec` | V3 | 缺当日有效游戏时长 |
| 累计活跃天数 | `ActiveDays` | `active_days` | V3 | 缺游戏活跃天数 |
| 累计启动次数 | `SessionCount` | `session_count` | V3 | 缺游戏启动计数 |
| 是否曾付费 | `IsPayer` | `is_payer` | V3 | 缺付费标记或完整付费次数 |
| 累计付费美元 | `TotalPurchaseUsd` | `total_purchase_usd` | V3 | 缺内购金额 |
| 付费次数 | `PurchaseCount` | `purchase_count` | V3 | 缺成功付费次数 |
| 距上次付费天数，未付费留空 | `DaysSinceLastPurchase` | `days_since_last_purchase` | V3 | 缺上次付费日期或间隔天数 |
| 获客渠道分类 | `AcquisitionChannel` | `acquisition_channel` | V3 | 云端已采集首次来源，游戏自定义分类需映射 |
| 安装天数 | `InstallDays` | `install_days` | V3 | 云端可算首次触达天数，精确安装天数缺安装日期 |
| 玩家分层 | `PlayerSegment` | `player_segment` | V3 | 缺游戏分层结果 |

### 2. 设备环境数据

**云端训练和手机选档分开看。** [训练 SQL](../../Core/Decision/Model/Training/ExtractSamples.sql) 可直接读取 GA4 导出字段，无需重复埋点。[Unity 宿主](../../Host/Unity/Tracking/AdTrackingOptions.cs) 只能使用选档当时能取得的信息。

| 数据 | SDK 字段 | 首用阶段 | 当前采集 |
| --- | --- | --- | --- |
| 平台、系统、型号 | `Platform`、`OsVersion`、`DeviceModel` | V1 已用 `platform`、`os_major`、`model` | 已采集，系统版本可提取主版本 |
| 品牌 | `DeviceBrand` | V1 已用 `brand` | 云端已采集 `device.mobile_brand_name`，训练 SQL 已读取。端侧尚未自动读取 |
| 国家或地区 | `Country` | V1 扩展 | 云端已采集 `geo.country`，训练 SQL 尚未读取。端侧尚未接入同口径来源 |
| 性能等级 | `DevicePerformance` | V3 | 缺设备性能分级 |
| 网络可达类型 | `NetworkType` | V3 | 已采集 |
| 当地小时、星期、时区偏移分钟 | `LocalHour`、`DayOfWeek`、`OffsetMinutes` | V3 | 已采集 |
| 管理器运行毫秒数 | `SessionDurationMs` | V3 | 已采集 |
| 应用版本 | `AppVersion` | 全阶段分组 | 已采集 |

`geo.country` 是 GA4 根据事件发生时的 IP 推断的国家或地区，不是安装国家，也不等同于手机系统地区。按国家分析可直接使用该字段。若用于端侧预测，需先核对取值来源、编码及缺失处理。

### 3. 广告行为数据

**Core 自动记录事件与库存快照，统计特征按历史计算。**

| 数据 | 字段或指标 | 首用阶段 | 当前采集 |
| --- | --- | --- | --- |
| 广告格式 | `Format` → `ad_format` | V1 已用 | 已采集 |
| 展示收益、渠道、精度 | `RevenueUsd`、`Network`、`Precision` | V1 标签与历史 | 已采集平台返回值，回调缺失时金额未知 |
| 最近 eCPM、近三次均值、次数、间隔秒数 | `last_ecpm`、`mean_last_3_ecpm`、`prior_count`、`seconds_since_last` | V1 已用 | 已采集，按格式、基准单元、收益与时间排序 |
| 历史均值与波动 | `MeanLast5Ecpm`、`MeanLast10Ecpm`、`EcpmStdDev`、`EcpmTrend` | V1 扩展 | 已采集，使用按时间排列的收益序列 |
| 近期极值、上次渠道、累计收益 | `MaxLast10Ecpm`、`MinLast10Ecpm`、`LastNetwork`、`HistoricalRevenue` | V1 扩展 | 已采集，使用收益金额、时间及渠道 |
| 上次目标、实际档、可用结果、预推假设 | `PreviousTier`、`PreviousActualTier`、`PreviousAvailable`、`AssumedAvailable` | V2，目标与可用性已用于规则 | 已采集 |
| 加载、重试、耗时与失败原因 | `LoadId`、`RetryCount`、`LoadDurationMs`、`ActualTier`、`ErrorCode` | V2 标签与历史 | 已采集，平台未返回错误码时保留失败分类 |
| 加载量、成功率、耗时、过期率 | `LoadCount`、`LoadSuccessRate`、`AverageLoadTime`、`ExpirationRate` | V2 | 已采集，按 `LoadId` 关联请求、结果、耗时与过期事件 |
| 展示量、展示成功率 | `ShowCount`、`DisplaySuccessRate` | V2 | 已采集，按 `ShowId` 关联平台提交和展示确认 |
| 档位和机会收益 | `AverageEcpm`、`RevenuePerOpportunity` | V2 | 已采集，按 `ShowId` 关联业务请求、实际展示和收益，含兜底 |
| 连续失败与最近结果 | `ConsecutiveLoadFailures`、`ConsecutiveDisplayFailures`、`SecondsSinceTierSuccess`、`LastLoadError`、`LastDisplayError` | V2 | 已采集，按实际档、时间、结果与错误分类还原 |
| 各档库存、退避与缓存年龄 | `State`、`IsRetrying`、`CacheAgeMs` | V3 | 已采集 |
| 库存汇总 | `BaseReady`、`TargetReady`、`ReadyUnitCount`、`LoadingUnitCount`、`BaseCacheAge` | V3 | 已采集，使用候选档、状态和缓存年龄。目标未确定时 `TargetReady` 缺目标档 |
| 展示机会、拒绝、等待、兜底、奖励 | `ShowId`、`RejectReason`、`ShowWaitMs`、`IsFallback`、`RewardReceived` | V3 标签与历史 | 已采集，含被拦截请求 |
| 业务版位 | `Placement` | V3 | 展示时已采集，提前选档时缺未来版位 |
| 本次展示量与奖励达成率 | `SessionShowCount`、`RewardCompletionRate` | V3 | 已采集，使用运行 ID、展示确认和首次有效奖励 |
| 今日和历史展示量、距上次展示秒数 | `TodayShowCount`、`HistoricalShowCount`、`SecondsSinceLastShow` | V3 | 已采集展示确认与时间，跨运行条件见下方 |

**跨运行历史**。PDF Viewer 云端可用 `stream_id` 和 `user_pseudo_id` 串联同一安装，七天窗口不能代表全部历史。SDK 本地文件缺稳定安装标识，轮转后还可能缺早期事件。`SessionId` 只能标识一次运行。

预推仅使用 `prediction` 快照截止 `CapturedUtcMs` 时已知的数据，同次运行只取 `Sequence <= ThroughSequence`。采用时的 `current` 和事后收益不能倒填。未尝试的档位没有真实标签，确认未展示的机会收益为零，展示成功但收益未到时保留待结算状态。

### 4. 策略配置数据

**V2 开始需要真实档位与底价。** SDK 从路由配置读取候选单元，实际底价和版本由宿主提供。版本、实验组与测试标记用于分组和追溯，不直接作为模型特征。

| 数据 | 字段 | 首用阶段 | 当前采集 |
| --- | --- | --- | --- |
| 档位总数、候选档、单元 | `TierCount`、`Tier`、`AdUnitId` | V2，档数已用于规则 | 已采集，档数取候选数量 |
| 有效美元 eCPM 底价 | `FloorUsd` | V2 | 缺各单元生效底价，不能用档位序号推算 |
| 策略版本 | `StrategyVersion` | 全阶段追溯 | 已采集，默认 `rule-v1`，切换策略时需更新 |
| 配置版本 | `ConfigVersion` | 全阶段追溯 | 缺生效配置版本号 |
| 模型版本 | `ModelVersion` | 模型启用后追溯 | 当前规则阶段不适用，启用后需传模型版本 |
| 实验组 | `ExperimentGroup` | 全阶段对照实验 | 缺实验分组结果 |
| 测试流量 | `IsTest` | 全阶段过滤 | 开发包已采集，正式包缺测试流量标记 |
| 选档原因 | `SelectionReason` | 全阶段追溯 | 已采集，区分规则、模型或回退 |

[线上规则输入](../../Core/Decision/Data/AdTierModelInput.cs) 中的 `PreviousTarget`、`TargetAvailable` 与 `TierCount` 参与当前选档。接口另带 `Format`、`Device` 和 `LastEcpm`。快照里的 `LastEcpm` 是当时可见的同格式收益，训练时仍需按基准单元筛选历史。

## 旧版实际结构

旧版的组织单位是广告格式。同一格式只配置一个 Ad Unit，所以 `AdRewarded` 的就绪状态、待发奖励和当前版位都可以挂在一个组件上。图中的实线标出调用和持有关系，虚线标出继承、回调和反向依赖。

```mermaid
flowchart TD
    Game["游戏侧 · 启动、关卡、购买、埋点"]
    Manager["AdsManager · 静态 API + Unity 场景组件<br/>AdsConfig、初始化、去广告、全屏互斥、冷却、格式选择"]
    Full["AdInterstitial / AdRewarded / AdOpenAd<br/>每种格式一个 ID，处理加载、展示及各自回调"]
    Banner["AdmobBanner<br/>创建、展示、销毁横幅"]
    Base["AdBase : MonoBehaviour<br/>订阅生命周期、在途和展示状态、看门狗、重试计时"]
    MAX["AppLovin MAX Unity SDK<br/>MaxSdk / MaxSdkCallbacks"]
    Game -->|Configure、Init、请求展示| Manager
    Manager -->|Inspector 引用、预加载和展示| Full
    Manager -->|Inspector 引用、购买去广告时隐藏| Banner
    Manager -->|InitializeSdk| MAX
    Full -.->|继承| Base
    Banner -.->|继承| Base
    Full -->|Load、IsReady、Show| MAX
    Banner -->|CreateBanner、ShowBanner、DestroyBanner| MAX
    MAX -.->|格式事件| Full
    MAX -.->|横幅事件| Banner
    Base -.->|通知会话开始、点击和关闭| Manager
    Full -.->|读取配置、转发收益| Manager
    Banner -.->|读取配置、转发收益| Manager
    Manager -.->|展示尝试、收益、业务结果| Game
```

| 从游戏入口看 | 旧版实际行为 |
| --- | --- |
| 初始化 | `Init` 区分游戏启动放行和 MAX 就绪。超时可以先放行，MAX 晚到后仍启动预加载。已启用时，激励独立预加载，插屏和开屏还要检查去广告状态。 |
| 插屏 | `ShowInterstitial` 先检查去广告、冷却和全屏占用。开屏首次就绪时优先展示，之后优先插屏，插屏无货时仍可用开屏。旧版在 iOS 禁用开屏。任一全屏广告关闭都会重置插屏冷却。 |
| 激励 | `TryShowRewarded` 区分“发起展示”“收到奖励”“关闭”。奖励由 `OnAdReceivedRewardEvent` 触发，一次展示最多交付一次。购买去广告后，玩家仍可主动看激励。 |
| 横幅 | 类名为 `AdmobBanner`，实际调用 `MaxSdk`。备份中的管理器只在去广告时调用 `Hide`，没有调用横幅的 `Load`；该组件的 `Load` 会直接进入展示流程。 |
| 数据 | `AdPlacement` 表示业务触发位置，`AdFormat` 保留已上线的全屏格式名。`OnAdShow` 在发起尝试时触发；并非每个被拦截的入口都会触发。各组件把展示收益经 `ReportAdRevenue` 转给游戏侧。 |

源码入口见 [AdsManager.cs](../../Backups/Ads/AdsManager.cs)、[AdBase.cs](../../Backups/Ads/AdBase.cs) 和 [AdRewarded.cs](../../Backups/Ads/AdRewarded.cs)。`Backups/` 由 Git 忽略，源码链接用于本地对照。

## 新版结构定义

展示请求从游戏业务进入**宿主接入层 → C# 核心 → 广告平台适配层 → 广告 SDK**。环境适配层提供设备信息和存储，`Utils/Scheduling/` 提供公共计时与调度。层名与目录按职责命名，当前宿主是 Unity，当前广告平台是 AppLovin MAX。`Ads.Core` 可以在普通 .NET 进程运行，业务版位 `Revive`、`GameWin` 等由游戏提供。[需求背景](AppLovin-MAX-广告变现策略总结.md)

### 项目分层速览

从上往下读，游戏提出一次广告需求，流程层决定能否展示，策略层决定提前加载哪个单元，库存层记录哪些单元真正可用。**预加载经过策略层；玩家点击后，流程层直接向库存层取已就绪的广告。**

```mermaid
flowchart TB
    Game["游戏业务层<br/>关卡预加载 · 复活入口 · 奖励交付"]
    Host["宿主接入层 · Host/<br/>AdsManager 接收请求，转交游戏回调"]
    subgraph Core["纯 C# 核心 · Ads.Core"]
        Flow["流程层 · Core/Flow/<br/>展示资格、全屏互斥、奖励与关闭"]
        Route["策略层 · Core/Routing/<br/>将档位映射为 Ad Unit<br/>分别检查目标档与基准档"]
        Stock["库存层 · Core/Inventory/<br/>复用缓存与在途请求，按单元补货"]
        Data["决策层 · Core/Decision/<br/>根目录：输出档位 ID，预推成败分支<br/>Data/ · 档位与历史数据格式<br/>Revenue/ · 记录反馈与展示收益<br/>Configuration/ · 远程配置（预留）"]
        Port["平台接口层 · Core/Contracts/<br/>广告操作与事件、设备信息与历史存取"]
        Flow -->|初始化、展示后补货| Route
        Data -->|本轮目标档位| Route
        Route -->|目标档与基准档各补所缺| Stock
        Flow -->|优先占用目标档，其次基准档| Stock
        Stock -->|加载、查询| Port
        Flow -->|提交已绑定的展示会话| Port
        Data <-->|读取设备与历史<br/>接收加载结果与展示收益| Port
    end
    AdAdapter["广告平台适配层 · Adapters/Ads/<br/>执行加载与展示，转交加载结果、展示与收益回调"]
    Env["环境适配层 · Adapters/Runtime/<br/>设备信息与本地历史存取"]
    Host -->|创建与释放| Scheduler["公共工具 · Utils/Scheduling/<br/>计时、延迟投递与取消"]
    Max["AppLovin MAX Unity SDK"]
    Engine["Unity 引擎与设备存储"]
    Game --> Host --> Flow
    Port -.->|环境接口的运行时实现| Env
    Port -.->|广告接口的运行时实现| AdAdapter
    AdAdapter --> Max
    Env --> Engine
    classDef outer fill:#eaf2fa,stroke:#6987a1,color:#183349
    classDef inner fill:#f2fbf8,stroke:#50867a,color:#163c35
    classDef bridge fill:#fff4e6,stroke:#af8040,color:#48341a
    class Game,Host,Engine,Max outer
    class Flow,Route,Stock,Data,Port inner
    class AdAdapter,Env,Scheduler bridge
    style Core fill:#f8fbfa,stroke:#74a298
```

**编译边界在 `Core/Contracts/`。** 接口由核心定义，`Host/` 在启动时将广告平台适配器和环境适配器注入核心。图下方的虚线表示运行时选用的实现。`Core/` 可以单独编译，`MonoBehaviour`、协程和 `MaxSdkBase.AdInfo` 等类型只出现在外层。

### 模块与职责

下表描述设计分工。当前新版全屏入口仅接入插屏和激励。库存管理的后续计划见文末。

| 建议目录 | 职责与迁移方式 |
| --- | --- |
| `Core/Flow/` | 根目录保留 `AdFlow` 入口及配置。`Show/` 管理全屏互斥、展示会话、奖励和关闭。 |
| `Core/Routing/` | `AdUnitRoute` 提供档位映射。`AdPreloadRouter` 选择基准和目标，提交加载计划，复核延迟请求是否仍有需求，转交实际结果。 |
| `Core/Inventory/` | `AdInventory` 按格式和单元查找库存，`AdUnitInventory` 维护状态和来源。 |
| `Core/Inventory/Loading/` | `AdPreloader` 合并在途请求、调用平台、校验回调并统一结算成功、失败和异常。 |
| `Core/Inventory/Maintenance/` | `AdInventoryMaintenance` 协调复核和异步补货，`AdLoadRetry` 维护单元退避，`AdExpiration` 检查有效性。通过 `IAdInventoryPolicy` 向路由复核需求。 |
| `Core/Inventory/Reservation/` | `AdShowReservation` 先尝试目标，再尝试基准。仅占用平台确认可用的库存。 |
| `Core/Decision/` | 根目录按设备与同格式历史输出档位 ID，预推目标加载成功和失败后的下一档。`Data/` 定义档位枚举和历史快照。`Revenue/` 记录加载、展示与收益，计算 eCPM，并通过运行环境读写历史。`Configuration/` 预留给远程配置。 |
| `Core/Contracts/` | 根目录保留通用格式和平台、运行环境、事件输出接口。`Loading/` 放加载计划、来源、结果及支持请求 ID 的扩展接口。 |
| `Core/Tracking/` | `AdLifecycleEvents` 将业务结果转换成事件，`AdTracker` 排序与分发。`Events/` 定义事件快照、类型和原因枚举。 |
| `Utils/Scheduling/` | `IScheduler.Elapsed` 提供本次运行内的单调时间。`Schedule` 返回单项取消句柄，零延迟也经宿主队列执行。Unity 宿主创建并释放 `Scheduler`，业务模块后续按需接入。 |
| `Host/` | 宿主接入层。组装核心及其依赖，转交业务请求、应用生命周期事件和业务回调。当前 Unity 游戏可沿用静态 `AdsManager` 入口。 |
| `Adapters/Ads/` | 广告平台适配层。实现加载、就绪查询、展示与事件转换。当前实现调用 MAX、订阅与解绑 `MaxSdkCallbacks`、转换 `MaxSdkBase.AdInfo`，并处理横幅创建和销毁。 |
| `Adapters/Runtime/` | 环境适配层。提供设备信息和各格式决策历史的本地读写。 |

**接入迁移**。项目内引用已同步调整。外部项目直接使用下列公开类型时，需要更新 `using` 并重新编译。只调用 `AdFlow` 的代码可以继续使用 `LSFramework.Ads.Flow`。

| 公开类型 | 新命名空间 |
| --- | --- |
| `AdShowFlow`、`AdShowSession` | `LSFramework.Ads.Flow.Show` |
| `AdPreloader` | `LSFramework.Ads.Inventory.Loading` |
| `AdShowReservation` | `LSFramework.Ads.Inventory.Reservation` |
| `AdEvent`、`AdEventData`、`AdEventType`、`AdLoadReason`、`AdRejectReason` | `LSFramework.Ads.Tracking.Events` |

### 更换宿主时如何复用核心

以同一款 Android 游戏从 Unity 迁到其他宿主、继续使用 AppLovin MAX 为例。新版设计将选档、兜底、库存、冷却和展示会话都放在 `Core/`。核心只接收业务请求和普通 C# 事件，例如“激励单元加载成功”。谁把这条事件交给核心，由启动时注入的实现决定。

| 模块 | 迁移到新宿主时的处理 |
| --- | --- |
| `Core/` | 新宿主支持核心所需的 .NET 目标框架时，可以复用同一套 C# 源码。核心能否复用同一个已编译程序集，取决于新宿主的运行时和打包方式。 |
| `Host/` | 将新宿主的启动、前后台和业务入口接到核心，把奖励和关闭结果送回对应调用方。原 Unity 场景组件由新宿主的生命周期入口接替。 |
| `Utils/Scheduling/` | 新宿主传入能将 `Post` 排队到主线程的 `SynchronizationContext`。其他线程模型可自行实现 `IScheduler`。 |
| `Adapters/Runtime/` | 用新宿主的设备信息和本地存储实现相同的接口。若需保留用户的历史 eCPM，还要能读到原存储或迁移对应数据。 |
| `Adapters/Ads/` | 当前设计通过 MAX Unity 插件调用广告。离开 Unity 后，即使仍用 MAX，也要对接目标宿主可用的 SDK 或绑定。例如对接 MAX Android SDK，再将加载、奖励、收益和关闭回调转换为同一组核心事件。 |

**新宿主的运行时决定复用方式。** 支持兼容 .NET 的宿主可以直接接入 `Ads.Core`。若改为纯 Kotlin 的 Android 应用，直接使用这套 C# 实现需要随应用集成兼容的 .NET 运行时，并提供 Kotlin 与 C# 的互调入口；若应用要求完全原生，则需用 Kotlin 实现核心规则，可沿用相同的状态定义和测试场景验证行为。

### 流程层、策略层与库存层如何分工

| 层 | 接收什么 | 自己管理什么 | 交给下一层或游戏什么 |
| --- | --- | --- | --- |
| **流程层** | 预加载时机、展示请求、业务版位，以及展示、奖励、关闭事件 | 一次业务机会与当前全屏展示会话。展示前检查去广告规则、冷却和占用；发起展示前绑定版位、实际单元和回调 | 预加载时向策略层请求计划；展示时向库存层申请占用。向游戏分别交付未就绪、奖励或关闭结果 |
| **决策与收益模块** | 设备、同格式上次目标和加载结果、最近一次有效展示 eCPM | 首轮推理、成败分支预推及真实结果反馈 | 本轮目标档位枚举 |
| **策略层** | 本轮目标档位、该格式按档排列的单元 ID、库存状态 | 分别检查目标与基准，目标等于基准时合并请求 | 需要补货的具体单元 |
| **库存层** | 加载计划、展示占用请求，以及按格式和 `adUnitId` 分发的加载结果 | 每个单元各自的空闲、加载中、就绪、已占用状态。合并重复请求，占用时复核就绪，防止连续点击取走同一条广告 | 向适配器发出具体单元的加载或展示指令；向流程层返回实际占用的单元，或本次无可用库存 |

目标档返回 No Fill 时，库存层释放该单元，决策层确认失败分支。玩家点击时，已就绪的基准可以立即展示。目标和基准都不可用时，本次展示立即返回 `false`。

**SDK 回调按状态归属分发。** `OnAdLoadedEvent` 更新对应单元的库存；`OnAdDisplayedEvent`、`OnAdReceivedRewardEvent` 和 `OnAdHiddenEvent` 推进对应展示会话；`OnAdRevenuePaidEvent` 由收益模块关联到实际展示的单元和业务版位。收益和关闭独立处理。横幅由适配器执行创建、显示和销毁，沿用其视图生命周期；图中的库存占用流程适用于全屏广告。

### 新版代码命名

以 `Core/Inventory/` 中表示单个广告单元库存的类为例，建议按以下方式命名。[项目命名规范](../../AGENTS.md#命名规范)

| 对象 | 命名方式 | 示例 |
| --- | --- | --- |
| 类 | 大驼峰 | `AdUnitInventory` |
| 方法（含私有方法） | 大驼峰 | `LoadAd()`、`RetryLoad()` |
| 属性 | 大驼峰 | `IsReady` |
| 私有字段 | 下划线加小驼峰 | `_retryCount` |
| 局部变量与参数 | 小驼峰 | `retryCount`、`adUnitId` |
| 新版源码模块目录 | 大驼峰 | `Core/Inventory/` |

Unity 生命周期方法沿用引擎规定的名称，例如 `Awake()`。实现接口成员或重写基类成员时沿用原声明的名称。旧版结构图和 MAX 回调使用源码中的实际标识符，便于检索。

### 用一次复活检验分层

本例中 SDK 同时准备本轮目标和基准。玩家点击时，目标档仍在加载，无底价单元已经就绪。广告平台适配层将 MAX 回调转换为核心事件，游戏通过宿主接入层的 `AdsManager` 收到业务结果。

```mermaid
sequenceDiagram
    participant G as 游戏 / AdsManager
    participant F as 流程层
    participant R as 策略层
    participant I as 库存层
    participant M as 广告平台适配层
    G->>F: 进入关卡，预加载激励
    F->>R: 请求激励加载计划
    R->>I: 检查本轮目标与基准，各补所缺
    I->>M: 分别请求两个 Ad Unit
    M-->>I: 兜底单元加载成功
    G->>F: 点击 Revive
    F->>I: 检查全屏占用后申请就绪单元
    I-->>F: 占用兜底单元，返回其 ID
    F->>M: 绑定 Revive 会话，通过 IAdPresenter 展示兜底单元
    M-->>I: 目标档迟到成功，更新库存并确认成功分支
    M-->>F: 兜底单元收到奖励事件
    F-->>G: 交付一次复活奖励
    M-->>F: 兜底单元关闭
    F->>I: 释放已消耗的单元
    F->>R: 正常关闭后安排补货
    F-->>G: 结束本次展示
```

1. **初始化**时，`AdsConfig` 传入各格式按档排列的 ID。Unity 环境适配器从 `Application.persistentDataPath/AdsDecision/<格式>.json` 读取最近一次真实反馈。首版本地规则在无历史时选择中档（单档时选择基准），成功沿用该档，失败降低一档。SDK 就绪即可备基准，推理完成后补齐目标。进入关卡时重复预加载会复用库存。
2. **点击 `Revive`** 时，流程层取得全屏展示权，库存层复核目标，其次复核基准。两者都不可用时立即结束请求。玩家用掉中档且基准仍在时，只需按下一轮决策检查目标库存。
3. **兜底已被选中后，高档加载成功**，记录高档就绪，并为命中的成功分支继续预推。展示会话仍绑定兜底单元，收益和奖励都关联原来的 `Revive`。同一单元的旧加载仍在途时，库存层需等它结束再重发，避免仅凭相同的 `adUnitId` 错认请求。
4. **奖励、收益和关闭各自处理**。奖励事件触发一次业务奖励；收益事件将本次美元收入乘以 1000，更新激励格式的 eCPM；关闭事件释放全屏占用并安排补货。迟到的收益仍需按原展示归属，不能读取下一次展示的版位。

旧版在每个格式组件里保存一份 `_placement`，同格式多个单元又共享 MAX 的静态事件。引入多档时，首先要把**按单元维护的库存**与**按一次展示保存的业务上下文**拆开。底价、倍率和等待时长均作为配置项，具体取值由项目数据与实验决定。

在普通 .NET 测试中，可以用模拟广告接口依次交付“兜底就绪、玩家点击、目标档迟到成功”。预期只对兜底单元发出一次展示指令，目标档随后进入就绪状态。调度测试通过 `ManualScheduler.AdvanceBy` 推进模拟时间。Unity 主线程和真实 MAX 回调另在 Unity 环境验证。

## 广告库存生命周期（目标流程）

每个广告单元独立维护库存。已有请求和已占用的库存都要等原操作结束。退避到期或库存释放后，由策略层重新检查当前需求，避免给已换掉的目标档继续发单。

```mermaid
flowchart TD
    A[需要广告库存] --> B{库存状态}
    B -->|Idle| C[发起加载]
    B -->|Loading| D[复用在途请求]
    B -->|Ready| E[保留可用库存]
    B -->|Reserved| F[等待展示结束]

    C --> G{加载结果}
    G -->|成功| E
    G -->|失败| H[退避等待]
    H --> I{当前仍需要该单元？}
    I -->|是| A
    I -->|否| J[停止重试]

    E --> K{库存事件}
    K -->|平台确认失效| L[释放库存]
    K -->|申请展示| M[占用库存]
    M --> N{展示结果}
    N -->|正常关闭| L
    N -->|展示失败| L
    L --> I

    classDef normal fill:#e8f5e9,stroke:#66a879,color:#183349
    classDef retry fill:#fff3e0,stroke:#db9b44,color:#48341a
    classDef stop fill:#fce8e6,stroke:#cf7777,color:#48341a
    class A,C,D,E,F,M normal
    class H,I,L retry
    class J stop
```

### 第二步 · 广告加载失败自动重试

Unity 宿主将 `IScheduler` 注入 `AdFlow`。单元的 `AdLoadRetry` 管理退避，`AdPreloadRouter` 在到期后复核需求。直接创建 `AdFlow` 时若省略调度器，仍由调用方手动预加载。业务等待超时后，仍在途的请求保持 `Loading`，只有确认加载失败或请求未能发出才进入失败分支。

```mermaid
flowchart TD
    A[需要加载广告] --> B{库存状态是否为 Idle}
    B -->|否| C[复用已有库存或在途请求]
    B -->|是| D{退避中、额度用尽或单元已禁用？}
    D -->|是| E[不重复发单，保留已有等待]
    D -->|否| F[发起广告加载]
    F --> G{加载结果}
    G -->|成功| H[库存标记 Ready]
    H --> I[清除重试任务及失败次数]
    G -->|失败| J[库存恢复 Idle]
    J --> K{允许重试且仍有额度？}
    K -->|否| P[取消重试]
    K -->|是| L[增加连续失败次数]
    L --> M[计算下一次重试间隔]
    M --> N[Scheduler 延迟等待]
    N --> O{管理器仍在运行？}
    O -->|否| P
    O -->|是| Q{当前仍需要该单元？}
    Q -->|否| P
    Q -->|是| A

    classDef normal fill:#e8f5e9,stroke:#66a879,color:#183349
    classDef retry fill:#fff3e0,stroke:#db9b44,color:#48341a
    classDef stop fill:#fce8e6,stroke:#cf7777,color:#48341a
    class A,C,F,H,I normal
    class D,E,J,K,L,M,N,O,Q retry
    class P stop
```

#### 重试策略与指数退避

按 `AdFormat + adUnitId` 分别记录连续失败次数。首次失败记为 `n = 1`，每次失败后从收到失败结果的时刻开始计时。等待时间为 `min(2^n, 64)` 秒，计算时先把指数限制在 6 以内，避免长期失败导致溢出。路由先登记退避再反馈决策层，防止同步切换档位时重复请求。

| 连续失败次数 | 距下次自动重试 | 累计等待时间 | 适用单元 |
| ---: | ---: | ---: | --- |
| 1 | 2 秒 | 2 秒 | 基准档、目标档 |
| 2 | 4 秒 | 6 秒 | 基准档、目标档 |
| 3 | 8 秒 | 14 秒 | 基准档 |
| 4 | 16 秒 | 30 秒 | 基准档 |
| 5 | 32 秒 | 62 秒 | 基准档 |
| 6 | 64 秒 | 126 秒 | 基准档 |
| 7 及以后 | 每次 64 秒 | 每次增加 64 秒 | 基准档 |

累计等待时间不含 SDK 加载耗时。建议从 2 秒起步，让短暂网络波动后能较快恢复；连续失败时逐次翻倍，达到 64 秒后保持该间隔，控制长期无填充时的请求频率。上线前需结合实际填充率、等待时间和请求成本验证。

- **基准档**只要仍需库存且失败可恢复，就按表持续重试。目标档与基准档相同时只保留一份任务，沿用基准档规则。
- **非基准目标档**每轮最多自动重试 2 次，首次请求不计入重试。若初次请求和两次重试均失败，本轮停止自动重试，等待下一轮决策，避免反复请求难以填充的高价档。
- **退避期间**重复预加载不跳过等待，也不重新计时。到期后由 `Routing` 确认该单元仍有需求且库存为 `Idle`，再走原加载入口。
- **加载成功**后清除该单元的重试任务，连续失败次数归零。下一次失败重新从 2 秒开始，其他单元的计数保持不变。
- **换轮**时，若仍选择同一目标，保留原等待截止时间，下一轮重新计算重试额度。换档或退出会取消不再需要的任务，基准档不因目标变化重置退避。
- **配置错误**由 MAX 适配器按 `InvalidAdUnitId`（`-5603`）识别，本次运行禁用该单元。其他加载失败按可恢复处理。新建单元尚未生效也可能返回这一错误，重新初始化后可再尝试。

### 过期检测与主动补货

每个广告单元通过 `AdUnitInventory.LoadContext` 保留库存来源和加载成功时间 `LoadedAt`。`AdExpiration` **每 1 分钟（60 秒）复核一次**，缓存能否继续使用由平台的 `IsReady` 决定。即使缓存超过 30 分钟，只要平台仍确认可用就继续保留。

- **定时复核**从加载成功开始，每隔 1 分钟查询一次。恢复前台时额外复核，保留原定时任务。全屏展示期间忽略焦点恢复通知。
- **展示前复核**先查目标，再查基准。平台查询异常时保留库存，本次跳过该单元。明确失效时将 `Ready` 退回 `Idle`，排队补货，当前展示不等加载结果。
- **补货**由 `AdPreloadRouter` 再次确认单元仍是基准或当前目标，并且仍为空闲。过期不计加载失败。补货失败才进入指数退避，成功后重新计时。
- **取消任务**发生在占用、换出目标或退出时。重新启用旧目标时先复核缓存。查询期间若库存已替换，丢弃旧查询结果。

### 第四步 · 展示失败恢复

展示失败后结束本次请求，不在同一次点击中再次展示。补货由调度器异步执行，游戏无需等待补货结果。

- **会话结束**由 `AdShowSession` 处理。正常关闭推进下一轮决策。平台报告展示失败或 `Show` 抛出异常时，释放实际占用的库存和全屏展示权，保留其他就绪库存。每个会话只处理首次结束事件，已发奖励保留，结束后不再发奖。
- **恢复库存**与过期检测共用 `AdInventoryMaintenance.ScheduleRefill`。仅当失败单元是当前目标时清除其旧可用结果，不直接降档。零延迟任务执行前重新检查需求和库存，补货加载失败才进入指数退避。未注入调度器时仍由调用方手动预加载。
- **回调归属**由 MAX 适配器按格式、单元 ID 和平台提供的版位匹配。连续两次展示的标识完全相同时，仅凭这些字段无法区分跨会话的迟到回调。

```mermaid
flowchart TD
    A[游戏请求展示广告] --> B{全屏广告是否忙碌}
    B -->|是| C[结束本次请求]
    B -->|否| D{是否取得可用库存}
    D -->|否| C
    D -->|是| E[占用库存 Reserved]
    E --> F[调用平台 Show]
    F --> G{展示结果}

    G -->|正常关闭| H[正常结束展示会话]
    G -->|展示失败| I[记录展示失败信息]
    G -->|调用抛出异常| I
    I --> J{会话是否已结束}
    J -->|是| K[忽略重复回调]
    J -->|否| L[结束失败会话]
    L --> M[释放库存 Reserved → Idle]
    M --> N[释放全屏展示权]
    N --> O[安排异步补货]
    O --> P[通知游戏展示结束]

    H --> Q[推进下一轮决策]
    Q --> R[正常补货]

    O --> S{当前仍需要该单元?}
    S -->|否| T[停止补货]
    S -->|是| U{库存是否为 Idle}
    U -->|否| V[复用已有库存或在途请求]
    U -->|是| W[发起广告加载]
    W --> X{加载结果}
    X -->|成功| Y[恢复 Ready 库存]
    X -->|失败| Z[进入指数退避重试]
    Y --> AA[启动1分钟过期检查]

    classDef normal fill:#e8f5e9,stroke:#43a047,color:#17324d
    classDef recover fill:#fff3e0,stroke:#fb8c00,color:#604020
    classDef stop fill:#ffebee,stroke:#e57373,color:#702020

    class A,E,F,H,Q,R,W,Y,AA normal
    class I,L,M,N,O,P,S,U,Z recover
    class C,K,T stop
```

### 分步完善清单

以下四步已通过 .NET 测试，Unity 与 MAX 的实际回调顺序仍需真机验证。

- [x] **第一步 · 计时与调度**。`Utils/Scheduling` 提供接口及实现，宿主统一管理生命周期。.NET 测试已验证到期只执行一次，取消或释放后未开始的任务不再执行。
- [x] **第二步 · 加载失败重试**。`Inventory` 在平台确认加载失败后安排退避，`Routing` 到期复核需求。模拟时钟测试覆盖独立退避、次数上限、换档取消和在途请求保护。
- [x] **第三步 · 过期检测与主动补货**。模拟时钟测试覆盖 1 分钟边界、前台复核、展示兜底、补货退避、库存替换和退出取消。
- [x] **第四步 · 展示失败恢复**。模拟测试覆盖目标与基准展示失败、调用异常、重复回调、手动补货去重、退避与退出取消。

## 广告请求关联与事件采集（设计方案）

**模型先验证 V1，原始数据从 V1 起覆盖三个阶段。** SDK 已关联决策、加载、库存、展示和收益，支持本地 JSONL 与 Firebase 事件映射。正式游戏还需提供真实配置、接通 Analytics 并验证 BigQuery 导出。未启用输出时不会积累训练历史。

### 当前推荐版本 · 从决策到展示收益

推荐由宿主每次运行创建一个 `AdTracker`，通过 `AdFlow` 的可选 `tracker` 参数注入，激励和插屏共享事件序号，各自独立选档。**业务层决定发生了什么，`AdLifecycleEvents` 统一填写事件字段，`AdTracker` 负责编号和分发。** 关闭采集时不产生分析事件。支持回传 ID 的平台仍会得到独立的请求标识，用于隔离迟到回调。

```mermaid
flowchart TD
    Host["宿主接入层 Host<br/>创建共享 AdTracker"]
    subgraph Core["纯 C# 核心 Ads.Core"]
        Flow["流程层 Flow<br/>初始化、预加载、展示入口"]
        Decision["决策层 Decision<br/>选择目标档位、确认决策结果"]
        History["AdRevenueHistory<br/>维护决策历史快照"]
        Routing["策略层 Routing<br/>决定加载哪个单元及加载原因"]

        subgraph Inventory["库存层 Inventory"]
            Preloader["AdPreloader<br/>真实加载与结果处理"]
            Context["AdLoadContext<br/>一次加载的关联信息"]
            Unit["AdUnitInventory<br/>维护库存状态与来源"]
            Maintenance["AdInventoryMaintenance<br/>复核与补货调度"]
            Retry["AdLoadRetry<br/>重试调度"]
            Expiration["AdExpiration<br/>过期复核"]
        end

        subgraph Tracking["事件采集层 Tracking"]
            Events["AdLifecycleEvents<br/>决策与库存事件"]
            Show["AdShowOpportunity<br/>业务展示机会与收益"] --> Tracker
            Tracker["AdTracker<br/>生成 ID、事件排序、分发"]
            Events --> Tracker
        end

        Contracts["Contracts<br/>IAdLoader / IAdEventSink"]
        Flow --> Routing
        Flow -.展示与收益.-> Show
        Decision -->|目标档位| Routing
        Decision --> History
        Routing -->|加载计划| Preloader
        Preloader --> Context
        Preloader --> Unit
        Preloader --> Maintenance
        Maintenance --> Retry
        Maintenance --> Expiration
        Preloader -->|AdLoadResult| Routing
        Routing -->|实际结果反馈| Decision
        Decision -.决策事件.-> Events
        Preloader -.加载事件.-> Events
        Retry -.重试事件.-> Events
        Maintenance -.过期事件.-> Events
        Tracker --> Contracts
        Preloader --> Contracts
    end
    Host --> Flow
    Contracts --> MAX["广告平台适配层<br/>AppLovin MAX"]
    Contracts --> Local["本地事件记录<br/>JSONL"]
    Contracts --> Firebase["Firebase Analytics<br/>BigQuery"]

    classDef normal fill:#e8f5e9,stroke:#43a047,color:#17324d
    classDef context fill:#e3f2fd,stroke:#4285f4,color:#17324d
    classDef tracking fill:#fff3e0,stroke:#fb8c00,color:#604020
    classDef external fill:#f3e5f5,stroke:#9575cd,color:#493669
    class Flow,Decision,Routing,Preloader,Unit,Maintenance,Retry,Expiration,Contracts normal
    class Context,History,Host context
    class Events,Show,Tracker tracking
    class MAX,Local,Firebase external
```

实线表示业务调用与数据传递，虚线表示采集来源。Unity 宿主装配共享采集器，文件和远程输出可独立启用。Firebase 分支需要游戏提供转发方法。

1. **发单前**，路由给出 `AdLoadPlan`。库存取得加载权后，才创建 [AdLoadContext](../../Core/Contracts/Loading/AdLoadContext.cs)，固定目标档、实际档、加载原因及重试来源。
2. **收到结果**，加载器统一生成 [AdLoadResult](../../Core/Contracts/Loading/AdLoadResult.cs)，保存来源、耗时、是否成功、失败详情、错误码、能否重试和调用异常标志。库存先结算并发送终态事件，再登记维护任务，最后由路由将结果转交决策层。这样即使决策同步换档，也能取消刚登记的旧任务。
3. **任务到期**，库存通过 [IAdInventoryPolicy](../../Core/Inventory/Maintenance/IAdInventoryPolicy.cs) 重新申请加载。路由复核当前目标，库存再次检查空闲状态和退避限制。复用缓存只反馈可用性，不增加加载次数。

| 业务触发点 | 这一步已接入的事件 | 关联与去重规则 |
| --- | --- | --- |
| `AdDecision` 采用目标、确认结果 | `DecisionSelected`、`DecisionResolved` | 候选预推不编号。实际采用才创建 `DecisionId`，同轮失败后重试成功可再次确认结果，分别关联实际 `LoadId` |
| `AdPreloader` 取得加载权、收到结果 | `LoadRequested`、`LoadSucceeded`、`LoadFailed` | 计划被库存或退避拦截时不编号。先绑定 `LoadId` 再调用平台。首次有效回调结束请求，同步回调后抛错不重复结算 |
| `AdLoadRetry` 登记或撤销等待 | `LoadRetryScheduled`、`LoadRetryCancelled` | 等待事件引用失败的 `LoadId`，自然到期不算取消。真正重试时创建新 ID，`ParentLoadId` 指向上次失败。等待上限为 64 秒，`RetryCount` 继续递增 |
| `AdExpiration` 确认原库存失效 | `InventoryExpired` | 使用原库存的 `LoadId` 和 `LoadDecisionId`，同时记录失效时的 `DecisionId`。从加载成功起计算缓存时长，每分钟正常复核不产生事件 |

例如 `D001` 同时发出基准 `L001` 和目标 `L002`。目标失败后，重试 `L003` 指向 `L002`，成功仍归 `D001`。换到 `D002` 后，若原基准过期，事件保留 `LoadDecisionId=D001`、`LoadId=L001` 和 `DecisionId=D002`。过期补货开启新加载链，重试次数从 0 开始。首轮预测期间先发出的基准请求允许没有决策 ID，后续不回填。

**回调匹配**。能原样传回请求 ID 的适配器实现 [IAdRequestLoader](../../Core/Contracts/Loading/IAdRequestLoader.cs)。成功和失败均须回传本次 `loadId`，缺失或不一致的结果直接忽略。现有 MAX 适配器继续使用 `IAdLoader`，按格式、单元和 `Loading` 状态核对。MAX 当前回调没有提供原请求 ID，同单元重试开始后无法可靠区分上一请求的迟到结果。不能用最近一次发单的 ID 给旧回调补标。

**两类历史**。同一次失败分别产生以下两种数据，任一输出异常都不应阻断另一条路径。

| 数据 | 写入路径 | 保存内容与用途 |
| --- | --- | --- |
| 决策快照 | `AdDecision → AdRevenueHistory → IAdDecisionRuntime` | 按格式保存选档所需的最近结果及业务失败说明。读取、推理、保存均使用副本，关闭采集仍更新。 |
| 事件明细 | `AdLifecycleEvents` 和 `AdShowOpportunity` → `AdTracker` → `IAdEventSink` | 按次记录关联 ID、耗时、数值错误码和固定分类，不发送原始失败文本。长期存储由接收器负责。 |

[AdShowOpportunity](../../Core/Tracking/AdShowOpportunity.cs) 在业务请求进入时分配 `ShowId`。拿到库存后，`InventoryReserved` 将它与实际 `LoadId` 绑定。被拦截的机会仍计入请求分母。

### 采集框架调用约定

- 每个管理器运行周期共用一个 [AdTracker](../../Core/Tracking/AdTracker.cs)。没有接收器时 `Enabled` 为 `false`，`Track` 直接返回。调用方可在分配关联 ID 和构造业务字段前检查此开关。
- `NewDecisionId()`、`NewLoadId()`、`NewShowId()`、`NewRevenueId()` 生成关联标识，已有收益 ID 时沿用原值。分配这些标识不消耗事件序号。
- `Track(eventType, format, data)` 按值复制 `AdEventData`。接收器通过 `AdEvent.Data` 读取业务字段，各接收器共享同一份只读事件。事件按入队顺序从 1 编号，重入事件等当前事件投递完毕后再分发。
- 接收器在当前分发线程上执行，耗时操作由接收器自行排队。文件接收器在后台写入，远程接收器由宿主提供。

### 数据保存位置与用途

下图展示完整的数据流向。`AdsDecision` 由决策模块写入，`AdTracker` 不重复保存决策历史。`AdsStatistics`、模型更新和远程策略回流是规划能力。

```mermaid
flowchart TD
    Tracker[广告事件采集 AdTracker] --> Memory[运行内存]
    Tracker --> Local[本地持久化]
    Tracker --> Remote[远程数据上报]
    Memory --> Links[当前请求关联]
    Memory --> Live[实时统计数据]
    Local --> Decision["AdsDecision<br/>决策历史"]
    Local --> Tracking["AdsTracking<br/>广告事件记录"]
    Local --> Stats["AdsStatistics<br/>玩家广告统计"]
    Decision --> Tiers[本地动态升降档]
    Stats --> Tiers
    Remote --> Firebase[Firebase Analytics]
    Firebase --> BQ[BigQuery 原始事件数据]
    BQ --> Decisions[广告决策明细]
    BQ --> Lifecycle[广告生命周期明细]
    BQ --> Players[玩家广告统计]
    BQ --> Performance[各档位效果统计]
    Decisions --> Analysis[广告策略分析]
    Lifecycle --> Analysis
    Players --> Analysis
    Performance --> Analysis
    Analysis --> Training[机器学习模型训练]
    Analysis --> Config[远程策略配置]
    Training -.模型更新.-> Tiers
    Config -.策略更新.-> Tiers

    classDef memory fill:#e8f5e9,stroke:#43a047,color:#17324d
    classDef local fill:#e3f2fd,stroke:#4285f4,color:#17324d
    classDef remote fill:#fff3e0,stroke:#fb8c00,color:#604020
    classDef model fill:#f3e5f5,stroke:#9575cd,color:#493669
    class Tracker,Memory,Links,Live,Tiers memory
    class Local,Decision,Tracking,Stats local
    class Remote,Firebase,BQ,Decisions,Lifecycle,Players,Performance remote
    class Analysis,Training,Config model
```

| 位置 | 内容与读取方式 | 进度 |
| --- | --- | --- |
| 运行内存 | 保存当前请求、库存与会话的关联 | 已接入 |
| `AdsDecision/{格式}.json` | 激励与插屏分别保存最近决策、加载、展示和收益快照，启动时恢复 | 已有 |
| `Application.persistentDataPath/AdsTracking/ads-yyyy-MM-dd-<ticks>.jsonl` | 每行一条完整事件，按 UTC 日期分卷，支持离线还原请求过程 | 已接入，正式包默认关闭 |
| `AdsStatistics/{格式}.json` | 按档位和统计窗口保存样本量、成功次数、耗时总和和收益总和，供决策直接读取 | 后续动态升降档阶段 |
| Firebase Analytics → BigQuery | 跨运行周期分析各版本、广告格式、版位和档位表现，生成模型训练样本 | 已有事件映射与检查查询，待游戏接入和实测 |

#### 本地持久化规则

- 开发环境默认开启详细文件记录。正式环境提供独立开关，默认关闭详细文件，可按需开启。控制台打印、文件记录和远程上报分别配置，关闭其中一个不影响其他输出。
- [AdJsonLinesSink](../../Adapters/Runtime/Tracking/Local/AdJsonLinesSink.cs) 使用 512 条队列，单个后台线程按序追加 UTF-8 JSONL。每 **20 条或 10 秒**刷新，失焦或正常退出时尝试刷新，强制结束进程可能丢失尚未落盘的记录。
- 保留最近 **3 个 UTC 日**，总量上限 **5 MB**，每卷约 1 MB。按时间从旧到新清理自有分卷。离线读取时应检查末行是否完整。`SchemaVersion=1` 的顶层 `EventType` 和 `Format` 为名称，`Data` 内枚举按数值解读。
- 队列满、磁盘不足或写入失败时记录丢弃数量和限频告警，不能阻塞展示或奖励回调。文件只用于诊断和分析，不自动回放到 Firebase，避免重复上报。禁止记录玩家身份、广告标识符和未脱敏的错误原文。

### 请求关联与事件字段

**一次决策可以触发多次加载，一次展示也可能用到先前决策留下的库存。** 事件只填写已有信息，缺失值留空。加载时不预填未来的业务版位，未获得库存的展示请求也保留 `ShowId`。

| 字段 | 类型 | 生成与使用规则 |
| --- | --- | --- |
| `SessionId`、`EventId`、`Sequence` | 字符串、字符串、整数 | 管理器初始化生成随机运行 ID。事件按运行周期递增编号，运行 ID 与序号组成唯一事件 ID，所有输出共享同一 ID |
| `EventType`、`TimestampUtc` | 枚举、整数 | 事件类型和发生时的 UTC 毫秒时间戳。耗时用单调时钟计算，同一运行周期按序号还原顺序 |
| `DecisionId`、`LoadDecisionId` | 字符串 | 前者表示事件所属决策，展示时固定为请求当时的决策。后者随库存保存加载时的决策。首轮目标尚未发布时允许为空 |
| `LoadId`、`ParentLoadId` | 字符串 | 每次真实调用 `Load` 前分配新 ID，自动重试指向上次失败的加载。复用缓存、合并在途请求都不生成新 ID |
| `ShowId`、`RevenueId` | 字符串 | 业务请求进入时生成展示 ID，即使被拦截也保留。有效收益沿用唯一收益 ID，迟到收益绑定原会话 |
| `Format`、`AdUnitId`、`Placement` | 枚举、字符串、字符串 | 广告格式、实际单元和业务版位。按单元查找库存时同时核对格式 |
| `TargetTier`、`ActualTier`、`IsFallback` | 枚举、枚举、布尔 | 目标、实际加载或占用的档位、是否兜底。基准本身就是目标时不算兜底，目标未知时不推断 |
| `LoadReason`、`RetryCount`、`RetryDelayMs` | 枚举、整数、整数 | 区分初始化、主动预加载、正常关闭、过期、展示失败与重试。首次加载重试次数为 0 |
| `LoadDurationMs`、`CacheDurationMs`、`ShowDurationMs` | 整数 | 发单至加载结果、就绪至占用或过期、平台确认展示至结束，单位均为毫秒 |
| `RejectReason`、`ErrorCode`、`ErrorMessage` | 枚举、整数、字符串 | 区分无库存、全屏忙碌、格式停用与平台错误。错误说明本地脱敏并截断，云端仅传受控原因和错误码 |
| `RevenueUsd`、`Ecpm`、`Network`、`Precision` | 浮点、浮点、字符串、字符串 | 单次美元收益、单次收益 × 1000、广告渠道、收益精度。保留真实零收益，缺失回调单独统计 |

例如决策 `D001` 加载基准 `L002`，到 `D003` 玩家点击 `S003` 时目标高档不可用，最终展示了该基准。展示和收益事件都带 `DecisionId=D003`、`LoadDecisionId=D001`、`LoadId=L002`、`ShowId=S003`、`IsFallback=true`。即使关闭后换了档，迟到收益仍归 `S003`。

### 采集时机与去重

| 阶段 | 内部事件 | 触发条件 |
| --- | --- | --- |
| 决策 | `DecisionSelected`、`DecisionResolved` | 目标正式生效、目标可用结果确定。重试后重新确定结果时保留对应加载 ID |
| 加载 | `LoadRequested`、`LoadSucceeded`、`LoadFailed` | 调用平台前记录请求，每次加载仅接受一次有效结果，调用异常计入失败 |
| 重试 | `LoadRetryScheduled`、`LoadRetryCancelled` | 成功安排退避或实际取消待执行任务时记录，关联原失败请求 |
| 库存 | `InventoryReserved`、`InventoryExpired` | 占用成功或平台确认失效。正常的一分钟复核和查询异常都不计过期 |
| 展示入口 | `ShowRequested`、`ShowRejected`、`ShowSubmitted` | 业务发起、被拦截、提交平台前。未提交的请求保留拒绝原因 |
| 展示结果 | `ShowSucceeded`、`ShowFailed`、`ShowClosed` | 平台确认展示、报告失败或调用异常、正常关闭。`Show` 正常返回不代表展示成功，重复终态只处理首次 |
| 奖励与收益 | `RewardReceived`、`RevenuePaid`、`RevenueUnmatched` | 首次有效奖励、已归属收益、归属不明的收益。收益允许早于展示确认或晚于关闭到达，无法唯一匹配时单列诊断 |

### Firebase Analytics 与 BigQuery 适配

1. **宿主控制上报**。Firebase 初始化完成且用户同意状态允许后才启用 `FirebaseEventSink`。测试默认使用内存接收器，不发真实广告请求或分析事件。内部 ID 只用于关联，不能消除 MAX 同一单元、同一版位连续展示时的回调歧义。
2. **统一事件映射**。[FirebaseEventSink](../../Adapters/Runtime/Tracking/Firebase/FirebaseEventSink.cs) 用 `ls_ad_event` 记录 `event_type`、`occurred_at_ms` 和各阶段关联键与结果。`ls_ad_sample`、`ls_ad_environment`、`ls_ad_candidate` 分别记录输入、环境和每档候选。每条都有独立 `event_id` 和公共的 `schema_version`、`tracking_session_id`、`event_seq`、`ad_format`。用 `source_event_id` 回连主事件，再按 `sample_kind` 区分 `prediction` 与 `current`。每条最多 25 个参数，布尔用 0/1，金额用双精度，超过 100 字符的字符串会告警并省略。
3. **保留既有口径**。游戏原有 `ls_ad_show` 和 `ls_ad_impression` 保持原样，适配器不重复上报这两个事件。`RevenuePaid` 的 `revenue_id` 由 SDK 单独生成，尚未与游戏原埋点共享。训练时只取一套收益明细，不能把两套金额相加或按时间猜测关联。
4. **导出与关联**。通过 Firebase 项目关联 BigQuery，客户端仅写 Analytics。按应用、数据流、版本和日期读取 `events_YYYYMMDD`，从 `event_params` 按类型提取参数。用 `(stream_id, event_id)` 去重明细，按运行 ID 加 `LoadId` 或 `ShowId` 分别聚合，再关联按 `(stream_id, revenue_id)` 去重的收益。先聚合再连接，避免一条收益被多个事件重复累加。跨日回调按请求归属日回填，日内表仅用于预览。
5. **适配现有训练数据**。[现有样本 SQL](../../Core/Decision/Model/Training/ExtractSamples.sql) 使用特定应用、数据集和广告单元，读取 `interstitial`、`rewarded`。接入新游戏时单独配置项目、应用、格式映射和单元范围，保留旧训练口径。缺少关联 ID 的历史数据单列，不按时间就近匹配。

参考 [Firebase Unity 事件记录](https://firebase.google.com/docs/analytics/unity/events)、[GA4 采集限制](https://support.google.com/analytics/answer/9267744)、[Firebase 关联 BigQuery](https://firebase.google.com/docs/projects/bigquery-export) 和 [BigQuery 导出字段](https://support.google.com/analytics/answer/7029846)。

#### V1 发布前的接入与验收

在 `Init` 前配置 [AdsConfig.Tracking](../../Host/Unity/Tracking/AdTrackingOptions.cs)。下面的变量与回调由游戏提供。`ForwardIfAllowed` 每次检查用户同意状态和 Firebase 初始化结果，将字典中的字符串、长整数和双精度值转为对应的 Firebase 参数，再调用 `FirebaseAnalytics.LogEvent`。

```csharp
config.Tracking.LocalFiles = enableLocalDiagnostics;
config.Tracking.Samples.Player = () => allowPlayerStats ? ReadPlayerSnapshot() : (AdPlayerSnapshot?)null;
config.Tracking.Samples.Environment = () => new AdEnvironment
{
    Country = country,
    DeviceBrand = brand,
    DevicePerformance = performanceTier,
    InstallDays = installDays,
    PlayerSegment = segment,
    StrategyVersion = strategyVersion,
    ConfigVersion = configVersion,
    ExperimentGroup = experimentGroup,
    IsTest = isTestTraffic
};
config.Tracking.Samples.FloorUsd = (format, unit) => ReadEffectiveFloorUsd(format, unit);
config.Tracking.Sink = new FirebaseEventSink(ForwardIfAllowed);
```

正式包默认关闭本地文件。没有接收器时初始化会告警，无权上报或转发方法跳过时也不会产生云端样本。发布前检查已关联 BigQuery 的数据流。使用[样本检查查询](../../Core/Decision/Model/Training/AuditAdSamples.sql)替换数据集、传入 `@app_id` 和属性时区的 `@start_suffix`、`@end_suffix`（`YYYYMMDD`）。分版本、格式和数据流核查原始量、去重量和断链数，仅把明确标记的 `production` 用于正式分析。测试、未知、缺键和缺少安装标识的样本需单查。

检查 `bad_candidates`、`missing_floor`、`missing_config`、`bad_show_chain` 与 `revenue_coverage`。`snapshots_with_player / snapshots` 衡量玩家分片覆盖率，不能证明每个字段都有值。`ls_ad_player` 与其他子事件共享 `source_event_id` 和 `sample_kind`。未授权或旧版本可能没有该分片。完全未上报的机会需与游戏入口计数对账。

### 可计算指标与动态升降档

接入本地持久化或分析平台后，可在覆盖完整的观察窗口内按下表计算。加载按 `LoadId` 去重，展示按 `ShowId` 去重，收益按 `RevenueId` 去重。分母为零时显示暂无样本。表中 **★** 为动态升降档优先观察的六项指标。

| 指标 | 计算方法 | 统计范围与用途 |
| --- | --- | --- |
| ★ 各档位加载成功率 | 加载成功数 ÷ 有最终结果的加载请求数 | 按实际请求档位统计。每次重试独立计数，首发和重试可分开看 |
| ★ 各档位实际展示成功率 | 平台确认展示数 ÷ 提交平台展示数 | 按实际提交档位统计，展示前被拦截的请求不进入分母 |
| ★ 各档位平均加载耗时 | 有效加载耗时总和 ÷ 有有效耗时的完成请求数 | 按实际请求档位统计，成功、失败分列，退避等待单独计算 |
| ★ 各档位过期率 | 确认过期的库存数 ÷ 加载成功库存数 | 按加载成功批次跟踪同一 `LoadId`，另报尚未使用或结束的库存数 |
| ★ 各档位实际 eCPM | 已归属的美元收益总和 ÷ 实际展示成功数 × 1000 | 按实际展示档位统计，同时报告收益回调覆盖率，不能只对收到收益的展示取平均 |
| ★ 每次业务展示机会产生的平均收益 | 归属于该批请求的美元收益总和 ÷ 业务展示请求数 | 按请求时目标档位和版位统计。包含无库存、忙碌及失败请求，兜底收入计入原机会 |
| 广告库存利用率 | 最终成功展示的库存数 ÷ 加载成功库存数 | 对同一批加载成功的库存按 `LoadId` 统计，不能用占用次数代替成功展示次数 |
| 展示请求满足率 | 实际展示成功数 ÷ 业务展示请求数 | 包含未提交平台的请求，反映玩家请求后能看到广告的比例 |
| 兜底使用率 | 兜底展示成功数 ÷ 实际展示成功数 | 目标未知的展示单列，不能默认算作兜底 |
| 奖励达成率 | 收到有效奖励的成功激励展示数 ÷ 激励广告展示成功数 | 仅统计 `REWARDED`，重复奖励不重复计数 |

**决策时用每次展示机会收益比较策略，用其他五项解释差异。** 例如在相同版位、可比人群中，两种策略各有 100 次展示请求。高档策略展示 40 次，实际 eCPM 为 30 美元，每次机会收益为 0.012 美元。中档策略展示 80 次，实际 eCPM 为 20 美元，每次机会收益为 0.016 美元。这个示例说明更高的单次展示价格可能被较低的填充率抵消。后续应结合耗时、过期和展示失败数据，在价格与填充率之间选择收益更好的档位。

分析时按应用版本、广告格式、业务版位和策略版本分组，保留原始量、排除测试流量后的样本量及各指标分母。单列未完成加载、未结束库存、迟到或未匹配收益。观察期未结束或历史缺失时标记样本不完整。升降档阈值通过对照实验确定。
