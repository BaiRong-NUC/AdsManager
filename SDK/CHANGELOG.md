# 更新记录

## 1.0.0（未发布）

### 接入与平台

- 已安装插件的游戏可使用独立 Runtime 目录，复用宿主的 MAX 和 Firebase。MAX 按启用格式订阅，已登记的同格式单元才接收平台回调。[宿主插件接入](README.md#游戏已安装-max-和-firebase)
- 新增 `IsInterstitialReady()`、`IsRewardedReady()` 只读查询与 `TryAcquireExternalFullScreen`，支持游戏分批迁移全屏广告并共用展示权。
- 在 Unity 主线程调用 `AdsManager.Init(config)`，用 `UpdateGameContext` 提供关卡与对局信息。插屏与激励共用全屏展示权，激励只在首次有效奖励回调时发奖。[接入示例](README.md#初始化与展示)
- 平台通过 `IAdLoader.Load(format, adUnitId, loadId)` 接收真实请求。`ReturnsLoadId` 指明成功和失败回调能否带回请求键。MAX 8.7.1 按格式、单元和在途状态核验，`InvalidAdUnitId` 会在本次运行禁用无效单元。

### 选档与库存

- `AdsConfig.ModelContext` 提供 8 项宿主输入，结合广告格式和同格式历史生成 19 项特征。地区规范为大写二字码或 `UNKNOWN`。常规模型输出美元 eCPM。
- 插屏、激励分别管理梯度、上探额度和展示历史。`UseUsInterstitialExperiment()` 配置美国 Android 插屏 Base、十个梯度和九个价格分界。上探在真实发单时登记一次，按安装和格式滚动计次。[首测规则](README.md#美国插屏实验)
- Base 独立维护。每轮最多串行发出两笔梯度请求。常规首档明确失败默认退相邻一档，上探失败回原常规档，再失败用 Base。已有梯度跨轮复用，展示时比较有效加载估值。[备货与展示](README.md#插屏和激励的加载与展示)

### 采集与本地数据

- `Tracking.OnShowEvent` 向已授权的游戏交付确认展示、点击、正常关闭和已归属收益。`ShowClicked` 追加在原事件枚举末尾，记录点击序号和展示时长。[宿主展示回调](README.md#宿主展示回调)
- `AdEventType` 从 1 连续编号，`InventoryExpired` 为 8。JSONL 使用事件名称。默认 `FirebaseEventSink` 统一发送七个点位，游戏业务事件通过 `FirebaseReporter.LogEvent` 发送。自定义 `Tracking.Sink` 替换默认广告出口。[数据出口](README.md#数据出口)
- 每轮正式选档发送同键决策与快照。每次发单使用独立 `LoadId`，展示与迟到收益分别保留展示决策和原库存来源。仅可归属的有效 MAX 收益发送 `ad_impression`。
- 本地统计 JSON、调试 JSONL 和远程决策快照均使用各自的 v1 结构。训练端从 Firebase 的 BigQuery 导出按决策关联明细。[调试与取数](README.md#决策快照与本地调试)
