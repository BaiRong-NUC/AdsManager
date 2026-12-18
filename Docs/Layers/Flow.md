# Flow · 备货与展示

[架构总览](../Analyzes/广告SDK代码分层.md) · [AdFlow](../../SDK/Runtime/Flow/AdFlow.cs) · [AdShowFlow](../../SDK/Runtime/Flow/Show/AdShowFlow.cs) · [AdShowSession](../../SDK/Runtime/Flow/Show/AdShowSession.cs)

激励和插屏各有独立的 [AdPreloadFlow](../../SDK/Runtime/Flow/Preload/AdPreloadFlow.cs)，共用全屏展示权。**备货先保基准，展示优先当前梯度。**

## 备货顺序

| 时机 | 动作 |
| --- | --- |
| 平台就绪或主动预加载 | 先检查基准。预测已返回时再独立检查一个目标，目标为基准时只检查一次 |
| 梯度加载失败 | `AdsConfig` 默认启用 `LowerOnLoadFailure`，关闭后同档退避。启用时向 Decision 请求下一档，立即检查该单元，退至基准时复用已有库存、请求或等待任务 |
| 正常关闭 | 启动下一轮选档。等待期间可补基准，同档保留已有等待，换档撤销旧维护 |
| 过期或展示失败 | 按实际单元异步补货，执行前复核需求，不启动新一轮 |

## 展示顺序

```mermaid
flowchart TD
    Request[业务请求展示] --> Check{格式启用且全屏空闲？}
    Check -->|否| Reject[拒绝本次请求]
    Check -->|是| First[正式决策首次机会标记]
    First --> Reserve{目标或基准可占用？}
    Reserve -->|否| Reject
    Reserve -->|是| Show[绑定展示决策与实际库存来源并调用 Show]
    Show -->|激励奖励| Reward[沿用原版位和奖励用途发奖一次]
    Show -->|可归属收益| Income[按原会话计收，允许关闭后到达]
    Show -->|正常关闭| Close[释放占用并推进决策]
    Show -->|展示失败或调用异常| Fail[释放占用并安排异步补货]
    Close --> End[通知游戏结束]
    Fail --> End
    Reject --> End
```

## 会话边界

| 阶段 | 如何处理 |
| --- | --- |
| 申请展示 | 冻结本次 `AdShowContext`，防止重入，再由 [Inventory](Inventory.md) 复核就绪状态。无库存记录 `is_ready=0`，取得库存则绑定真实 `LoadId` 供失败或迟到收益使用 |
| 调用平台 | 先固定 `ShowId`、当前目标和实际库存来源，再调用 `Show`。同步回调也能找到原会话 |
| 确认展示 | `ShowSucceeded` 才表示平台确认展示；`ShowSubmitted` 只表示即将调用平台 |
| 奖励与关闭 | 首次有效奖励交给游戏。关闭不是奖励，也不证明已收到收益 |
| 展示失败 | 已提交后不在同一次机会改播第二条。只安排恢复实际占用的单元，到期仍要核实需求；不按正常关闭推进决策 |
| 收益 | 与关闭分开处理。能定位原会话才归属，否则单列 `RevenueUnmatched` |

`AdPreloadFlow` 按已采用的决策 ID 判断首次进入选库存的请求。无库存也算首次，启动中、格式停用和全屏忙在这一步之前结束。`AdReservation` 把已有复核结果交给 `AdShowOpportunity`，未检查的单元保留未知。`Finish` 只接受第一个终态，先释放库存和全屏展示权，再通知游戏。这样游戏在 `onClose` 内发起新请求时，原会话的重复回调不会释放新会话。

**排查入口**：被拦截查 `ShowRejected` 的原因；已调用平台后失败查 `ShowFailed`。两者不能都计入平台展示失败率。数据组的事件映射见[埋点协议](../Analyzes/广告埋点对接.md)。
