# 广告 SDK 代码分层

**Core 保留五个模块。** Flow 决定何时备货和展示，Decision 选出单元，Inventory 确认单元能否使用。Tracking 记录事实，Contracts 定义平台与存储接口。

## 整体架构

实线表示调用或数据，虚线表示事件。`Features` 属于 Decision，使用同格式的展示与收益记录生成广告历史特征。

```mermaid
flowchart TD
    Game[游戏业务] --> Host[Host · 组装与转交]
    Host -->|预加载、展示请求| Flow
    Host -->|固定 5 项、游戏序列 4 项| Decision
    subgraph Core[纯 C# 核心]
        Flow[Flow · 备货与展示] -->|选档或退档| Decision[Decision · 预测、映射单元]
        Decision -->|预测价、档位、单元 ID| Flow
        Flow -->|备货与占用| Inventory[Inventory · 单元库存与维护]
        Flow -.展示与收益.-> Tracking[Tracking · 关联与分发]
        Inventory -.加载与过期.-> Tracking
        Decision -.决策.-> Tracking
        Tracking -.更新 Features 的 10 项广告特征.-> Decision
        Inventory -->|加载与查询| Contracts[Contracts · 接口]
        Flow -->|展示| Contracts
        Tracking -->|事件输出| Contracts
    end
    Contracts --> Ads[Ads · 广告平台]
    Contracts --> Runtime[Runtime · 文件与转发]
```

**每种格式每轮最多预测一次。** Decision 从宿主和 `IAdStatisticsReader` 取得 5 项固定数据与 14 项序列信息。模型输出下一次同格式展示的预期 eCPM。未注入模型时只准备基准。正常关闭后重新读取当前内存快照，无需查询 BigQuery 或扫描 JSONL。

## 按职责读代码

| 模块 | 输入 | 输出 |
| --- | --- | --- |
| [Flow](../Layers/Flow.md) | 版位、选档结果、平台回调 | 备货请求、展示会话、奖励与结束通知 |
| [Decision](../Layers/Decision.md) | 19 项特征、价格分界、单元表 | 预测价、原始目标、当前档位和单元 ID |
| [Inventory](../Layers/Inventory.md) | 备货需求、就绪查询、加载结果 | 可占用库存、失败通知、维护任务 |
| [Tracking](../Layers/Tracking.md) | 决策、加载、展示和收益 | 带关联 ID 的事件，分发给已配置的接收器 |
| [Contracts](../Layers/Contracts.md) | 核心所需的外部能力 | 广告操作、事件输出和存储契约 |

外围接入见[游戏业务](../Layers/Game.md)、[Host](../Layers/Host.md)、[广告平台](../Layers/Ads.md)、[运行环境](../Layers/Runtime.md)和[通用工具](../Layers/Utils.md)。

## 一次兜底展示

默认加载失败按同档退避。以下示例在初始化前设置了 `LowerOnLoadFailure = true`，每次梯度加载失败降低一档，基准仍按原策略重试。

```mermaid
sequenceDiagram
    participant F as Flow
    participant D as Decision
    participant I as Inventory
    participant P as 广告平台
    F->>D: 首轮选档
    D-->>F: 预测价、第 2 档和单元 ID
    F->>I: 先保基准，再备目标
    I->>P: 基准 L1、目标 L2 分别加载
    P-->>I: L1 成功、L2 失败
    I-->>F: 目标加载失败
    F->>D: 请求下一档
    D-->>F: 退至基准，不重复预测或发单
    F->>I: 展示机会 S1，申请基准
    I-->>F: 复核后占用 L1
    F->>P: 提交绑定 L1 的展示会话
    P-->>F: 确认展示、关闭
    F->>D: 开始下一轮
    P-->>F: 可归属的迟到收益仍记入 S1 / L1
```

目标加载失败和业务展示成功同时成立。`TargetTier` 保留第 2 档，`ActualTier` 为基准，`IsFallback` 为真。数据组的 `ad_unique_id` 应取实际展示的 `L1`。

## 旧代码迁移

游戏使用 `AdFlow` 或 `UnityAdsManager` 的预加载和展示入口不变。直接引用底层类型的调用方按下表迁移，命名空间均省略 `LSFramework.Ads.` 前缀。

| 原引用 | 现在使用 |
| --- | --- |
| `Routing.AdUnitRoute` | `Decision.Configuration.AdUnitConfig` |
| `AdPreloadRouter`、`CreateShowReservation` | 创建 `Flow.Preload.AdPreloadFlow(loader, units, isReady, model, scheduler, config)`，同一实例传给 `AdShowFlow.TryShow` |
| `Decision.AdTierModel` | `Decision.Model.AdTierModel` |
| `Statistics` 及其 `Persistence` | `Decision.Features` 及其 `Persistence`，`Contracts.Statistics` 和存档路径保持不变 |

## 数据与上线

- [广告埋点对接](广告埋点对接.md)列出四个点位、完整 `LoadId` 关联和 Bidding 响应编码。[Host](../Layers/Host.md) 可配置 Unity Firebase 直报或游戏转发，同一笔收益只选一个入口。内部记录事件不代表已上传到 Firebase 或 BigQuery。
- [固定数据与序列信息](PixelAntsColony-数据维度对齐.md) · [MAX 变现策略](AppLovin-MAX-广告变现策略总结.md) · [Pixel Ants Colony 收益分析](PixelAntsColony-广告收益数据分析.md)
- [原分层文档](../Old/广告SDK代码分层.md)仅供回查历史方案。
