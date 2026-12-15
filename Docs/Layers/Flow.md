# Flow · 一次展示如何结束

[架构总览](../Analyzes/广告SDK代码分层.md) · [AdFlow](../../Core/Flow/AdFlow.cs) · [AdShowFlow](../../Core/Flow/Show/AdShowFlow.cs) · [AdShowSession](../../Core/Flow/Show/AdShowSession.cs)

**输入**：广告格式、非空版位、奖励与结束回调、平台通知。**输出**：一次展示提交或拒绝，以及对应的游戏通知。激励和插屏各有独立路由，但不能同时占用全屏。

```mermaid
flowchart TD
    Request[业务请求展示] --> Check{格式启用且全屏空闲？}
    Check -->|否| Reject[拒绝本次请求]
    Check -->|是| Reserve{目标或基准可占用？}
    Reserve -->|否| Reject
    Reserve -->|是| Show[绑定会话并调用 Show]
    Show -->|正常关闭| Close[释放占用并推进决策]
    Show -->|展示失败或调用异常| Fail[释放占用并安排异步补货]
    Close --> End[通知游戏结束]
    Fail --> End
    Reject --> End
```

## 会话边界

| 阶段 | 如何处理 |
| --- | --- |
| 平台初始化完成 | `PreloadOnSdkReady` 交给各格式的 [Routing](Routing.md)，不占用全屏 |
| 申请展示 | 先防止重入，再由 [Inventory](Inventory.md) 复核就绪状态。没有库存立即返回，不在界面上等待重试 |
| 调用平台 | 先固定 `ShowId`、当前目标和实际库存来源，再调用 `Show`。同步回调也能找到原会话 |
| 确认展示 | `ShowSucceeded` 才表示平台确认展示；`ShowSubmitted` 只表示即将调用平台 |
| 奖励与关闭 | 首次有效奖励交给游戏。关闭不是奖励，也不证明已收到收益 |
| 展示失败 | 已提交后不在同一次机会改播第二条。只安排恢复实际占用的单元，到期仍要核实需求；不按正常关闭推进决策 |
| 收益 | 与关闭分开处理。能定位原会话才归属，否则单列 `RevenueUnmatched` |

`Finish` 只接受第一个终态，先释放库存和全屏展示权，再通知游戏。这样游戏在 `onClose` 内发起新请求时，原会话的重复回调不会释放新会话。

**排查入口**：被拦截查 `ShowRejected` 的原因；已调用平台后失败查 `ShowFailed`。两者不能都计入平台展示失败率。数据组的事件映射见[埋点协议](../Analyzes/广告埋点对接.md)。
