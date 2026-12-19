# 更新记录

## 未发布

- 已通过 `Assets` 安装插件的项目可直接从本地 `SDK/Runtime/package.json` 引用当前源码，复用 MAX、Firebase 和 EDM4U。[Ant 本地联调](README.md#ant-本地联调)
- `TryShowRewarded` 改用 `Action<AdShowResult> onResult`，调用方将原奖励逻辑放到 `Rewarded` 分支，分别处理 `Dismissed` 和 `Failed`。每次请求只交付一个结果。[激励结果](README.md#激励结果)
- MAX 已确认展示的激励先隐藏时，等到下一帧接收原会话的奖励。隐藏时记录真实展示时长，结算后释放全屏权并通知游戏。

## 1.0.0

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
