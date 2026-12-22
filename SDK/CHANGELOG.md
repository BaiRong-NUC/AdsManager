# 更新记录

## 未发布

- 开启本地明细时，默认广告出口在 Firebase API 正常返回后记录点位、格式和 SDK 关联键，支持区分每笔 `ad_impression` 和累计达标事件。[本地调试](README.md#决策快照与本地调试)
- 修复 Banner 网络失败后在当前页面一直等不到广告的问题。仍需展示时最多重试三次，隐藏、加载成功或退出时取消。加载日志增加耗时和 DNS 失败标记。[Banner](README.md#banner)
- Ant 接入改由启动器统一调用一次 `AdsManager.Init(config)`。单元、分界、实验映射和业务版位归游戏。原 `UseUsInterstitialExperiment()` 由游戏组装配置替代。[配置迁移](README.md#美国插屏实验)
- `AdShowContext`、`AdLoadReason` 迁到 `Contracts`，事件订阅接口迁到 `Tracking.Events`，历史存储接口迁到 `Decision.Features`。MAX 只通过平台契约交付回调，订阅与历史数据继续沿用原 GUID 和 v1 结构。[公开类型迁移](README.md#公开类型迁移)
- 新增独立 `BannerConfig`、`ShowBanner`、`HideBanner`、`BannerHeight` 和 `IsBannerShowing`。全屏占用可通过 `IsFullScreenBusy` 读取，含激励延迟补奖期间。
- 新增 `AdsConfig.Revenue`。全屏与 Banner 的已归属实收共用 Taichi 余额和 Adjust 出口。累计达到阈值后清零内存与存档。通关归因使用原业务事件标记去重。[收入与归因](README.md#收入与归因)
- 修复无效梯度影响其他格式、远程配置失败误写零值、MAX 复用失败后错过就绪、初始化帧登记异常、同版位相邻展示串奖和提前收入时间错位。提前到账先等确认，存在多笔候选时保留未归属诊断。

- 根 `SDK/package.json` 成为唯一 UPM 入口，声明 MAX 9.7.1、EDM4U 1.2.190、Firebase App/Analytics/RemoteConfig/Crashlytics 13.4.0 与 Adjust 5.6.0 共 7 项依赖；`SDK/Runtime/package.json` 的 Assets 插件复用入口退役，发布、下载与导出脚本同步改为根包依赖。[安装方式](README.md#安装)
- 新增 `Lifecycle` 层与 `AdSdkRuntime`：主线程调用 `AdsManager.Init(config)` 后，在 0 帧发起 Firebase 依赖检查（不等待）、+5 帧初始化 Adjust、累计 +10 帧初始化或复用 MAX，MAX 就绪后 +5 帧创建隐藏的 Banner 并触发已启用格式的首轮预加载。`AdsManager.State` 与 `AdsConfig.OnStateChanged` 发布 `AdSdkState`，包含各平台就绪状态、Remote Config 应用状态、国家码、Consent Flow 地理区域、iOS ATT 状态和失败原因。
- Firebase 初始化收口 Crashlytics 开关、首次版本只写一次、初始用户属性，以及 Remote Config 默认值、缓存、拉取、激活、失败/超时默认值回退、字段属性映射和一次性 `OnApplied`。Adjust 初始化收口首次有效归因去重、用户属性同步、`ls_adjust_callback` 与 `OnAttribution`；MAX 支持复用已初始化配置。平台失败或超时不阻塞已排定步骤，迟到成功只更新状态，不补发旧事件。
- `FirebaseReporter.LogEvent` 由运行时绑定到 `UnityFirebaseReporter`，发送前检查 `FirebaseReady` 与 `Tracking.CanSend`，未就绪或退出后丢弃且不补发；沿用初始化成功即可采集，不新增分析同意弹层、持久化开关或停采调用。
- 新增 `Storage/KeyValue` 与 `Utils/Scheduling`：`PlayerPrefsKeyValueStore` 用于首次版本等本地键，`MemoryKeyValueStore` 用于离线测试；`UnityFrameScheduler` 按 Unity 主线程帧推进初始化，`ImmediateFrameScheduler` 在离线模拟中同步展开。
- `TryShowRewarded` 改用 `Action<AdShowResult> onResult`，调用方将原奖励逻辑放到 `Rewarded` 分支，分别处理 `Dismissed` 和 `Failed`。每次请求只交付一个结果。[激励结果](README.md#激励结果)
- MAX 已确认展示的激励先隐藏时，等到下一帧接收原会话的奖励。隐藏时记录真实展示时长，结算后释放全屏权并通知游戏。

## 1.0.0

以下记录对应历史标签。当前版本按[根包接入说明](README.md#安装)安装。

### 接入与平台

- Git 版通过 `upm` 分支和 `v1.0.0` 标签安装。新项目按需下载 MAX 9.7.1、Firebase Analytics 和 Firebase App 13.4.0、EDM4U 1.2.190，已有 `Assets` 插件时使用 `?path=/Runtime`。离线 ZIP 内置四个依赖。[安装方式](README.md#安装)
- MAX 按启用格式订阅，已登记的同格式单元才接收平台回调。
- `IsInterstitialReady()` 和 `IsRewardedReady()` 只读预览库存，正式提交时复核全屏状态和实际库存。
- 在 Unity 主线程调用 `AdsManager.Init(config)`，用 `UpdateGameContext` 提供关卡与对局信息。插屏与激励共用全屏展示权，激励只在首次有效奖励回调时发奖。[接入示例](README.md#初始化与展示)
- MAX 按格式、单元和在途状态核验加载回调，`InvalidAdUnitId` 会在本次运行禁用无效单元。

### 选档与库存

- `AdsConfig.ModelContext` 提供 8 项宿主输入，结合广告格式和同格式历史生成 19 项特征。地区规范为大写二字码或 `UNKNOWN`。常规模型输出美元 eCPM。
- 插屏、激励分别管理梯度、上探额度和展示历史。`UseUsInterstitialExperiment()` 配置美国 Android 插屏 Base、十个梯度和九个价格分界。上探在真实发单时登记一次，按安装和格式滚动计次。[首测规则](README.md#美国插屏实验)
- Base 独立维护。每轮最多串行发出两笔梯度请求。常规首档明确失败默认退相邻一档，上探失败回原常规档，再失败用 Base。已有梯度跨轮复用，展示时比较有效加载估值。[备货与展示](README.md#插屏和激励的加载与展示)

### 采集与本地数据

- `Tracking.OnShowEvent` 向已授权的游戏交付确认展示、点击、正常关闭和已归属收益。`ShowClicked` 记录点击序号和展示时长。[宿主展示回调](README.md#宿主展示回调)
- `AdEventType` 从 1 连续编号，`InventoryExpired` 为 8。JSONL 使用事件名称。默认 `FirebaseEventSink` 统一发送七个点位，游戏业务事件通过 `FirebaseReporter.LogEvent` 发送。自定义 `Tracking.Sink` 替换默认广告出口。[数据出口](README.md#数据出口)
- 每轮正式选档发送同键决策与快照。每次发单使用独立 `LoadId`，展示与迟到收益分别保留展示决策和原库存来源。仅可归属的有效 MAX 收益发送 `ad_impression`。
- 本地统计 JSON、调试 JSONL 和远程决策快照均使用各自的 v1 结构。训练端从 Firebase 的 BigQuery 导出按决策关联明细。[调试与取数](README.md#决策快照与本地调试)
