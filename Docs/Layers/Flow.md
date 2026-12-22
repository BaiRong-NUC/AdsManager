# Flow · 备货与展示

[架构总览](../Analyzes/广告SDK代码分层.md) · [AdFlow](../../SDK/Runtime/Flow/AdFlow.cs) · [AdShowFlow](../../SDK/Runtime/Flow/Show/AdShowFlow.cs) · [AdShowSession](../../SDK/Runtime/Flow/Show/AdShowSession.cs)

激励和插屏各有独立的 [AdPreloadFlow](../../SDK/Runtime/Flow/Preload/AdPreloadFlow.cs)，共用全屏展示权。每种格式常备 Base，同一时间最多一笔梯度在途，每轮最多两笔梯度请求。

## 备货顺序

| 时机 | 动作 |
| --- | --- |
| 初始选档 | `AdsManager.Init` 绑定模型。MAX 就绪后第 5 帧，各启用格式在首次备货时独立选档。需要推理时读取一次宿主，首轮可使用 MAX 已发布的国家码。无已结算历史时内置模型只备 Base。[模型与回退](Decision.md#本地价格模型) |
| 平台就绪或主动预加载 | 先检查 Base，已有梯度在途时等待终态。手动预加载和前台复核共用同一库存及额度 |
| 常规首档明确加载失败 | 默认只尝试相邻低一档，最低档直接使用 Base。`LowerOnLoadFailure=false` 时仅允许一次同档重试 |
| 上探首档明确加载失败 | 首次机会绑定前且在有效期内，H 失败才发冻结的 N。H 和 N 各最多一次，共用一个 `DecisionId` |
| 第二档明确加载失败 | 直接使用 Base，复用已有库存、在途请求或退避任务 |
| 正常关闭 | 新决策重置请求次数，保留原在途或就绪梯度。旧请求成功则复用，失败才执行最新目标 |
| 过期或展示失败 | 释放失效库存。常规轮在额度内异步补当前需求，上探轮停止梯度补货，提交后失败结束本次机会 |

## 常规与上探的串行加载

`AdsConfig.BuildFlowConfig()` 为托管入口启用 `WaitForFirstPreload`。首次备货先登记选档状态，宿主取值或埋点回调中同步重入的同格式预加载返回 `false`。同步预测由外层调用发单，异步预测期间先备 Base，结果返回后复核本轮是否仍有效。直接构造 `AdFlowConfig` 的独立调用方可以在首次预加载前读取预测，保留原有提前选档行为。

```mermaid
flowchart TD
    Ready[MAX 就绪后第 5 帧] -->|首次备货| Start[首次备货、正常关闭或恢复常规需求]
    Start --> Base[独立维护 Base]
    Start -->|最多一次预测| Version{主线程采用时仍为当前轮？}
    Version -->|已换轮或退出| Ignore[丢弃旧预测]
    Version -->|是| Price[按 P 冻结 N，预测缺失仅走常规回退]
    Price --> Old{同格式已有梯度？}
    Old -->|就绪| Stock[保留原加载键供展示]
    Old -->|在途| Wait[只记录最新需求，等待原请求终态]
    Wait -->|成功| Stock
    Wait -->|明确失败| Normal
    Old -->|无| Probe{有效预测且自然关闭、连跌、H 高于 N、频控与库存均通过？}
    Probe -->|否| Normal{常规目标为梯度？}
    Normal -->|否| Base
    Normal -->|是| First[请求预测价或回退末价对应档]
    First -->|明确失败| Lower{还可请求第二笔？}
    Lower -->|默认且有相邻低档| Second[请求低一档 · LowerTier]
    Lower -->|关闭退档且允许重试| Retry[同档退避一次 · Retry]
    Lower -->|无后备或额度耗尽| Base
    Probe -->|是| Commit{高档 H 取得加载权并登记成功？}
    Commit -->|否| Normal
    Commit -->|是| High[发 H 一次，登记 T0]
    High -->|明确失败| Valid{上探仍有效且未绑定机会？}
    Valid -->|是| N[请求原常规档 N · ProbeNormal]
    Valid -->|否| Stop[结束旧轮梯度请求]
    First & High -->|成功| Stock
    Second & Retry & N -->|成功| Stock
    Second & Retry & N -->|明确失败| Base
```

[AdProbeRound](../../SDK/Runtime/Flow/Preload/AdProbeRound.cs) 只为 H 登记一次上探，有效期为 `[T0, T0 + 30 分钟)`。N 沿用该窗口。定时器、手动预加载、回前台和展示入口都会检查未消费状态。绑定机会后取消到期任务，迟到回调继续沿用原会话。配置核对使用本轮已经读取的地区。

## 展示顺序

`IsInterstitialReady()` 和 `IsRewardedReady()` 先检查全屏权、格式和上探绑定状态，再预览实际维护的梯度与基准。平台明确失效或查询异常时还可以检查另一份库存。预览期间阻止同步重入，结束后立即归还查询权。正式展示时根据当时的库存复核结果重新选择。

```mermaid
flowchart TD
    Request[游戏请求插屏或激励] --> Check{格式启用且全屏空闲？}
    Check -->|否| Reject[拒绝本次请求]
    Check -->|是| First[正式决策首次机会标记]
    First --> Ready{梯度已就绪？}
    Ready -->|仍在途或缺货| Base[尝试 Base，保留在途请求]
    Ready -->|是| Compare{两份估值有效且 Base 更高？}
    Compare -->|是| PreferBase[先复核 Base，再试梯度]
    Compare -->|否| PreferTier[先复核梯度，再试 Base]
    Base & PreferBase & PreferTier --> Reserve{取得一份库存？}
    Reserve -->|否| Reject
    Reserve -->|是| Show[绑定展示决策与实际库存来源并调用一次 Show]
    Show -->|激励奖励| Reward[锁定首次有效奖励]
    Show -->|首笔有效收益| Amount[保留原始金额和到账时间]
    Show -->|确认展示| Display[记录展示序号]
    Display -->|结束前每次点击| Click[绑定实际 LoadId、点击序号和展示时长]
    Amount & Display -->|两项到齐| Income[按原展示及库存计收一次]
    Show -->|正常关闭| Hidden{MAX 激励已展示且未收到奖励？}
    Hidden -->|是| Wait[记录关闭和时长，保留全屏权至下一帧]
    Wait -->|收到匹配奖励| Reward
    Wait -->|下一帧| Close[释放占用并推进决策]
    Hidden -->|否| Close
    Show -->|展示失败或调用异常| Fail[释放占用，常规补货或结束上探]
    Close & Fail -->|未确认展示| Drop[清除暂存金额与待匹配记录]
    Reward -.奖励状态.-> Result[按奖励与结束原因结算]
    Close & Fail & Reject --> Result
    Result -->|插屏| End[调用 onClose]
    Result -->|激励| Notify[通过 onResult 交付一次 Rewarded、Dismissed 或 Failed]
```

## 会话边界

| 阶段 | 如何处理 |
| --- | --- |
| 申请展示 | 冻结本次 [AdShowContext](../../SDK/Runtime/Contracts/AdShowContext.cs)，防止重入，再由 [Inventory](Inventory.md) 复核就绪状态。无库存记录 `is_ready=0`，取得库存则绑定真实 `LoadId` 供失败或迟到收益使用 |
| 调用平台 | 先固定 `ShowId`、当前目标和实际库存来源，再以 `IAdPresentation` 交给 `IAdPresenter.Show`。同步回调也能找到原会话 |
| 确认展示 | `ShowSubmitted` 表示即将调用平台，`ShowSucceeded` 记录平台确认展示 |
| 点击 | 自首次 `ShowSucceeded` 起，到首次隐藏或展示失败为止，按收到的点击回调分别生成 `ShowClicked` |
| 奖励与关闭 | 激励收到首次有效奖励时锁定 `Rewarded`，结束后交付。MAX 激励已展示且先隐藏时，允许下一帧结算前补奖，仍无奖励则交付 `Dismissed` |
| 激励失败 | 请求被拦截、未确认展示就关闭、展示失败或调用异常时交付 `Failed`。此前已有有效奖励时优先兑现 `Rewarded` |
| 展示失败 | 同一机会只提交一次。常规轮恢复当前需求，跨轮库存失败时按新目标补货。上探轮结束并恢复常规需求 |
| 收益 | 首笔有效收入先到时暂存，确认展示后结算。已确认后关闭或失败仍保留迟到收益入口。无法定位原会话时单列 `RevenueUnmatched` |

`AdPreloadFlow` 按已采用的决策 ID 判断首次进入选库存的请求。无库存也算首次，启动中、格式停用和全屏忙在这一步之前结束。`AdReservation` 把已有复核结果交给 `AdShowOpportunity`，未检查的单元保留未知。`Finish` 只结算一次，先释放库存和全屏展示权，再通知游戏。游戏可以在插屏 `onClose` 或激励 `onResult` 内发起新请求，原会话的重复回调不会释放新会话。

**排查入口**：被拦截查 `ShowRejected` 的原因；已调用平台后失败查 `ShowFailed`。两者不能都计入平台展示失败率。数据组的事件映射见[埋点协议](../Analyzes/广告埋点对接.md)。

## Banner 的独立流程

[BannerFlow](../../SDK/Runtime/Flow/Banner/BannerFlow.cs) 维护显示意图、加载状态和本次素材的收入资格。宿主按权限、AB、关卡和布局决定显隐，平台适配器负责调用 MAX。`IsFullScreenBusy` 仅供全屏使用。

```mermaid
sequenceDiagram
    participant G as Ant HUD
    participant B as BannerFlow
    participant M as MaxBannerPlatform
    participant S as IBannerRevenueSink
    B->>M: MAX 就绪后第 5 帧创建、隐藏、停止刷新
    G->>B: ShowBanner，保存显示意图
    opt 首载或刷新报告网络错误
        M-->>B: LoadFailed，网络失败分类
        B->>M: 如果已显示，停止刷新并隐藏
        loop 仍需展示且连续网络失败，最多三次
            B->>B: 依次等待 2、4、8 秒，到期复核显示意图和失败状态
            B->>M: Load，复用已有视图
            M-->>B: 加载结果，成功或其他错误结束退避
        end
    end
    M-->>B: 首载、重试或原生刷新成功时通知 Loaded
    alt 仍希望显示
        B->>M: 展示并按配置开启刷新
        M-->>B: 当前已展示素材的有效收入
        B->>S: 本素材只交付一次
        G->>B: 离开或购买去广告，HideBanner
        B->>M: 停止刷新并隐藏
    else 已撤回请求
        B->>B: 只保存就绪状态
    end
```

创建会触发原生首载。游戏仍要求显示时，`NetworkError`、`NetworkTimeout`、`NoNetwork` 采用全屏加载退避的前三个间隔，给短时断网或 DNS 故障留出恢复时间。连续三次补发后停止自动请求，等待下一次 `ShowBanner`。无填充、配置错误、失败原因未知或缺少调度器时也等下次显示请求。创建失败只停用本轮 Banner。

退避中重复调用 `ShowBanner` 共用一个任务。`HideBanner`、退出和迟到的加载成功会取消计时并重置次数。隐藏后允许已展示素材的收入迟到，重复显隐同一份素材只结算一次。[Banner 回归](../../Test/AI.Test/Flow/BannerFlowTest.cs)
