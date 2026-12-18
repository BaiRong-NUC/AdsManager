# Inventory · 库存、重试与过期

[架构总览](../Analyzes/广告SDK代码分层.md) · [AdUnitInventory](../../SDK/Runtime/Inventory/AdUnitInventory.cs) · [AdPreloader](../../SDK/Runtime/Inventory/Loading/AdPreloader.cs) · [AdInventoryMaintenance](../../SDK/Runtime/Inventory/Maintenance/AdInventoryMaintenance.cs)

**输入**：格式、实际单元 ID、加载计划、平台就绪状态和回调。**输出**：真实加载结果、一次展示占用，或可取消的补货任务。库存按格式和单元管理，不按业务版位重复创建。

```mermaid
stateDiagram-v2
    [*] --> Idle
    Idle --> Loading: 取得加载权，上探登记成功后分配 LoadId
    Loading --> Idle: 发单前登记被拒，归还加载权
    Loading --> Ready: 加载成功
    Loading --> Idle: 加载失败或调用异常
    Ready --> Reserved: 复核通过并占用原 LoadId
    Ready --> Idle: 确认失效
    Reserved --> Idle: 正常关闭或展示失败
```

**`Idle` 不一定可以发单**。退避、禁用、本轮额度耗尽是额外限制。`Loading` 复用在途请求，`Ready` 复用已有库存，`Reserved` 等会话结束。复用不会生成新加载 ID。

`AdLoadPlan` 和 `AdLoadContext` 只持有发单时的只读 `AdDecisionOrigin`。预加载期间还在等待模型返回时，基准可携带地区和版本，决策 ID 留空。`AdReadiness` 把本次检查的在途、加载失败、明确过期、查询异常或可用结果交给 Flow。平台复核异常时保留原库存，后续仍可复核。

`OnAdLoaded` 与 `OnAdLoadFailed` 先核对单元、在途状态和平台支持的请求 ID，再通过 [AdLoadResult](../../SDK/Runtime/Inventory/Loading/AdLoadResult.cs) 交付一次终态、耗时、错误码和重试许可。

## 谁负责再次加载

| 触发 | 执行逻辑 | 终止条件 |
| --- | --- | --- |
| 上探梯度首次发单 | 基准通过平台复核、N 和 H 均空闲可发单时，H 取代 N。取得加载权后先提交频控登记 | 单次失败、抛错或确认过期均停止 H 的重试、退档及补货。首次机会可立即选择原有 Base |
| [同档重试](../../SDK/Runtime/Inventory/Maintenance/AdLoadRetry.cs) | 可重试失败第 n 次等待 `2^min(n,6)` 秒，即 2、4、8、16、32、64 秒，之后保持 64 秒 | 非基准目标每轮最多自动重试两次，基准仍有需求时继续。配置被明确禁用后本次运行不再请求该单元 |
| 开启退档后的梯度失败 | 仅向 Flow 报告仍需维护的梯度失败，跳过该档的同档重试 | 退至基准时继续使用基准自己的退避任务 |
| [过期复核](../../SDK/Runtime/Inventory/Maintenance/AdExpiration.cs) | 每分钟复核就绪库存；回前台和展示前也会检查 | 仅确认失效才释放。1 分钟是检查周期，不是广告有效期 |
| 常规展示失败 | 释放实际占用后异步检查该单元，补货加载失败再按上述策略处理 | 已换档、已停止或已有可复用库存时不重复发单 |
| 正常关闭 | 由 [Flow](Flow.md) 按下一轮计划检查缺口 | 不为已退出的旧目标无条件补货 |

重试到期先解除等待，再核实需求。成功后清除退避。自动重试有新的 `LoadId`，`ParentLoadId` 指向上次失败；过期后的新备货不是原失败的重试。只有支持回传请求标识的平台才能严格校验每次加载归属，详见 [Platform](Platform.md)。

`ConsecutiveFailures` 独立于退避次数。同格式同单元每次有效加载失败加一，重复回调不计，加载成功清零。该值用于 `ls_ad_load.retry_times`，即使不安排重试也记录首败。

`AdUnitInventory.CanRequest` 统一检查 Idle、禁用、退避、当前轮重试上限和待执行补货。候选复核与远程库存快照共用这个判断。上探轮结束后仍在途的 H 保留原 `LoadId`。后续常规轮命中时可复用，展示来源标为 `ReusedProbe`，不计入普通展示恢复次数。
