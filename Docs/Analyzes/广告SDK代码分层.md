# 广告 SDK 代码分层

**看一次广告，只需要分清三个问题：选哪档、哪条广告能用、结果记到哪里。** Decision 选档，Routing 把档位换成单元，Inventory 管库存，Flow 管一次展示。Tracking 记录事实，Statistics 把事实汇总成下次决策可以读取的历史。

## 整体架构

实线表示本轮输入与调用，虚线表示事件。图中省略平台接口和调度器的重复连线。

```mermaid
flowchart TD
    Game[游戏业务] --> Host[Host · 组装和转交]
    Host --> Flow
    subgraph Core[纯 C# 核心]
        Host -->|固定数据 5 项与游戏序列 4 项| Decision[Decision · 预测 eCPM 并按分界选档]
        Stats[Statistics · 同格式历史] -->|广告序列 10 项| Decision
        Decision -->|目标档| Routing[Routing · 备货计划]
        Flow[Flow · 展示会话] -->|补货| Routing
        Routing --> Inventory[Inventory · 库存]
        Flow -->|占用| Inventory
        Inventory -.-> Tracking[Tracking · 采集]
        Flow -.-> Tracking
        Decision -.-> Tracking
        Tracking -.展示与收益.-> Stats
    end
    Inventory -->|加载| Ads[Ads · 广告平台]
    Flow -->|展示| Ads
    Tracking --> Runtime[Runtime · 文件或转发]
```

**一轮只预测一次。** 5 项固定数据和 14 项序列信息输入模型，输出下一次同格式展示的预期 eCPM。Decision 用配置分界选档，Routing 准备基准和这个目标。未注入模型时只用基准。正常关闭后重新读取当时可见的历史，无需查询 BigQuery 或扫描 JSONL。

## 按职责读代码

| 层 | 输入 | 输出 | 什么时候看 |
| --- | --- | --- | --- |
| [游戏业务](../Layers/Game.md) | 关卡、玩家操作 | 版位、展示请求、业务回调 | 何时触发、何时发奖 |
| [Host](../Layers/Host.md) | 单元配置、游戏请求、应用生命周期 | 核心调用、游戏通知 | 接 Unity、启用统计 |
| [Flow](../Layers/Flow.md) | 版位、库存、平台回调 | 展示会话、奖励与结束通知 | 忙碌、展示失败、迟到收益 |
| [Decision](../Layers/Decision.md) | 19 项特征、独立的价格分界 | 预测价、目标档 | 输入来源、分界及异常回退 |
| [Routing](../Layers/Routing.md) | 目标档、单元表、库存需求 | 加载计划、目标结果反馈 | 哪个 ID 需要加载 |
| [Inventory](../Layers/Inventory.md) | 计划、就绪查询、加载结果 | 可占用库存、维护任务 | 重试、过期、补货 |
| [Tracking](../Layers/Tracking.md) | 决策、加载和展示事实 | 带关联 ID 的事件 | 为什么同一广告有多个 ID |
| [Statistics](../Layers/Statistics.md) | 展示与收益、历史摘要 | 同格式只读快照 | 最近十笔价格和展示计数 |
| [Contracts](../Layers/Contracts.md) | 核心所需的外部能力 | 接口和回调约定 | 更换平台或存储 |
| [Adapters/Ads](../Layers/Ads.md) | 加载、查询、展示指令 | MAX 或模拟回调 | 平台字段在哪里取得 |
| [Adapters/Runtime](../Layers/Runtime.md) | 状态、统计、事件 | 文件、设备信息、分析参数 | 本地与云端的区别 |
| [Utils](../Layers/Utils.md) | 延迟、任务、日志 | 取消句柄、诊断信息 | 定时和线程问题 |

## 一次兜底展示

```mermaid
sequenceDiagram
    participant D as Decision
    participant R as Routing
    participant I as Inventory
    participant F as Flow
    participant P as 广告平台
    D->>R: 目标为第 2 档
    R->>I: 按需准备基准和第 2 档
    I->>P: 基准 L1、目标 L2 分别加载
    P-->>I: L1 成功、L2 失败
    I-->>R: 返回各自的加载结果
    R-->>R: 记录目标不可用，不重新预测
    F->>I: 展示机会 S1，优先申请目标
    I-->>F: 复核后占用基准 L1
    F->>P: 提交绑定 L1 的展示会话
    P-->>F: 确认展示、关闭
    F->>R: 推进下一轮并补货
    R->>D: 使用当前可见数据重新选档
    P-->>F: 可归属的迟到收益仍记入 S1 / L1
```

这个例子里，目标加载失败和业务展示成功同时成立。数据组的 `ad_unique_id` 应取真正展示的 `L1`，不能取 `L2` 或对局 ID。加载成功也不一定会展示，可能一直闲置到失效。

## 数据与上线

- [广告埋点对接](广告埋点对接.md)：数据组给出的事件、字段来源、缺口和待确认项。**这是目标协议，不是已上线清单。**
- [固定数据与序列信息](PixelAntsColony-数据维度对齐.md) · [MAX 变现策略](AppLovin-MAX-广告变现策略总结.md) · [Pixel Ants Colony 收益分析](PixelAntsColony-广告收益数据分析.md)
- [原分层文档](../Old/广告SDK代码分层.md)：仅供回查旧采集方案、历史图表与迁移说明。
