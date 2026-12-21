# Inventory · 库存、重试与过期

[架构总览](../Analyzes/广告SDK代码分层.md) · [AdUnitInventory](../../SDK/Runtime/Inventory/AdUnitInventory.cs) · [AdPreloader](../../SDK/Runtime/Inventory/Loading/AdPreloader.cs) · [AdInventoryMaintenance](../../SDK/Runtime/Inventory/Maintenance/AdInventoryMaintenance.cs)

**输入**：格式、实际单元 ID、加载计划、平台就绪状态和回调。**输出**：真实加载结果、一次展示占用，或可取消的补货任务。库存按格式和单元管理，不按业务版位重复创建。

```mermaid
stateDiagram-v2
    [*] --> Idle
    Idle --> Loading: Base 独立发单，梯度需无在途且本轮未满两笔
    Loading --> Idle: 发单前登记被拒，归还加载权
    Loading --> Loading: 跨轮、重复备货或回调校验失败，等待原结果
    Loading --> Ready: 成功，保存原 LoadId 和可用估值
    Loading --> Idle: 明确失败或加载抛错，通知流程
    Ready --> Ready: 游戏预览，仅返回本次复核结果
    Ready --> Reserved: 正式展示复核通过并占用原 LoadId
    Ready --> Idle: 正式展示或维护时确认失效，记录 InventoryExpired
    Reserved --> Idle: 正常关闭或展示失败
```

每种格式同时维护 Base 和一份梯度。`BeginRound` 在正式采用新决策时重置两笔额度，已有梯度跨轮保留。`CommitGradient` 取得加载权后计次，覆盖退档、重试、过期及展示失败后的补货。加载终态和决策反馈分发完毕才允许下一笔梯度发单，防止同步回调重入。

`AdLoadPlan` 和 `AdLoadContext` 固定发单时的 `AdDecisionOrigin`。异步预测期间，基准可携带地区和版本，决策 ID 留空。成功后 `AdLoadContext.ValueUsd` 保存非负有限的单次美元估值，供 Flow 比较两份就绪库存。`AdReadiness` 返回在途、加载失败、明确过期、查询异常或可用状态。平台复核异常时保留原库存。

[AdLoadPlan 与 AdLoadContext](../../SDK/Runtime/Contracts/AdLoadContext.cs) 保存决策、请求和真实库存来源。[AdLoadReason](../../SDK/Runtime/Contracts/AdLoadReason.cs) 标明加载原因。`AdPreloader` 调用 `IAdLoader.Load(format, adUnitId, loadId)`。`OnAdLoaded` 与 `OnAdLoadFailed` 核对格式、单元、在途状态与 `ReturnsLoadId` 声明的标识要求，通过 [AdLoadResult](../../SDK/Runtime/Contracts/AdLoadResult.cs) 交付一次终态、耗时、错误码和重试许可。[平台回调时序](Platform.md#平台接口)

## 谁负责再次加载

| 触发 | 执行逻辑 | 终止条件 |
| --- | --- | --- |
| 上探首发 H | 基准复核通过、无旧梯度且 N 和 H 均可发单时，取得 H 加载权后登记频控 | H 明确失败且本轮仍有效、未绑定机会时只发原常规档 N。N 失败后用 Base |
| 常规梯度失败 | 默认首笔明确失败后只尝试相邻低档 | 第二笔失败、已到最低档或无可用后备档时用 Base |
| [同档重试](../../SDK/Runtime/Inventory/Maintenance/AdLoadRetry.cs) | Base 失败后依次等待 2、4、8、16、32、64 秒，之后保持 64 秒。关闭常规退档时，梯度可重试失败后等待 2 秒 | 常规梯度最多同档重试一次，Base 持续独立补货。已禁用的单元本次运行停止发单 |
| [过期复核](../../SDK/Runtime/Inventory/Maintenance/AdExpiration.cs) | 每分钟复核就绪库存；回前台和展示前也会检查 | 仅确认失效才释放。1 分钟是检查周期，不是广告有效期 |
| 常规展示失败 | 释放实际占用后异步检查当前需要的单元，旧梯度已被消费时按当前目标补货 | 已停止、额度耗尽或已有可复用库存时停止发单 |
| 正常关闭 | 由 [Flow](Flow.md) 按下一轮计划检查缺口 | 不为已退出的旧目标无条件补货 |

重试到期先解除等待，再核实需求。成功后清除退避。自动重试有新的 `LoadId`，`ParentLoadId` 指向上次失败；过期后的新备货不是原失败的重试。只有支持回传请求标识的平台才能严格校验每次加载归属，详见 [Platform](Platform.md)。

`ConsecutiveFailures` 独立于退避次数。同格式同单元每次有效加载失败加一，重复回调不计，加载成功清零。该值用于 `ls_ad_load.retry_times`，即使不安排重试也记录首败。

`AdUnitInventory.CanRequest` 只反映单元自身的 Idle、禁用、退避、重试上限和待执行补货，快照也采用此口径。格式级的在途检查和每轮两笔上限由 `AdInventoryMaintenance` 执行。上探 H 或 N 迟到成功后，即使下一轮目标不同，也可复用原 `LoadId`，展示来源标为 `ReusedProbe`。迟到失败只唤醒最新需求。
