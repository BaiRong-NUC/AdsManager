# AdsManager

Unity 全屏广告管理器。激励和插屏分别备货，共用全屏展示权。每种格式可同时准备 Base 和一笔梯度。梯度在途时用 Base，梯度就绪后优先展示估值较高的库存，估值缺失或相同时优先梯度。

[上报点位与本地数据](Docs/Analyzes/广告埋点对接.md) · [文档导航与代码分层](Docs/Analyzes/广告SDK代码分层.md) · [Unity 接入](SDK/README.md#初始化与展示) · [训练与推理特征](Docs/Analyzes/PixelAntsColony-数据维度对齐.md) · [上探任务表](Docs/Analyzes/插屏主动上探V1任务表.md)

## 现在能做什么

| 问题 | 当前行为 | 说明 |
| --- | --- | --- |
| 如何安装？ | 已有 MAX 和 Firebase 的宿主可直接使用 `SDK/Runtime` 和元数据。UPM 安装使用 `SDK/package.json` 或 Git 地址加 `?path=/SDK` | [Unity 包](SDK/README.md#安装) |
| 如何分批迁移？ | 仅配置已接管格式，`IsInterstitialReady()`、`IsRewardedReady()` 预览库存。外部全屏广告通过 `TryAcquireExternalFullScreen` 参与互斥 | [游戏与 SDK 的交接](SDK/README.md#分格式迁移与展示提示) |
| 配很多个 ID 会全部加载吗？ | 每轮最多请求两个梯度，首档明确加载失败后才发第二档。跨轮等待上一笔终态，成功就复用 | [Flow](Docs/Layers/Flow.md) |
| 如何选档？ | 先按预测价冻结常规档 N。常规走 N → 相邻低一档 → Base。实收连跌且满足条件时上探 H → N → Base | [Decision](Docs/Layers/Decision.md) |
| 如何启用预测？ | 配置有效梯度后 SDK 自动读取内置 `ecpm-v1`，双格式共享模型并独立取历史。可用 `config.Model` 覆盖 | [接入预测](SDK/README.md#接入预测) · [模型验证](Docs/Layers/Decision.md#模型验证与开销) |
| 广告没准备好怎么办？ | 不阻塞游戏等待加载；本次请求结束后由游戏恢复界面 | [Flow](Docs/Layers/Flow.md) |
| 现在会上报哪些数据？ | SDK 默认自动上报选档、决策快照、加载请求、加载结果、展示机会、展示失败和收益七个点位。游戏业务点位按需调用 `FirebaseReporter.LogEvent` | [广告埋点流程图](Docs/Analyzes/广告埋点对接.md) |
| 能恢复上次收益吗？ | 本地统计存档 v1 按格式恢复最近三次确认展示、待结算关联与最近十笔已结算价格 | [Storage](Docs/Layers/Storage.md) |
| 如何取得训练数据？ | 训练端直接查询 Firebase 导出的 BigQuery 事件，按 `decision_id` 生成一轮一行的 Parquet。本地 JSONL 供调试 | [SDK 接入](SDK/README.md#决策快照与本地调试) · [训练读取](Training/README.md) |

## 离线验证

运行时面向 .NET Standard 2.1。安装 [.NET 10 SDK](https://dotnet.microsoft.com/download/dotnet/10.0)，在仓库根目录执行：

```powershell
dotnet build AdsManager.slnx -c Release
dotnet run --project Test/Ads.Tests.csproj -c Release --no-build
```

[测试入口](Test/TestRunner.cs)使用模拟平台和本地接收器，MAX 适配器的订阅与解绑通过内存回调回放。异常场景会主动产生告警，以断言和退出码为准。Unity 条件编译单独使用目标版本编译器与真实插件引用。[宿主适配验收](Docs/Analyzes/插屏主动上探V1任务表.md#139-ant-接入与首测准备)

[双格式离线验收](Docs/Analyzes/插屏主动上探V1任务表.md#138-离线验收结果)覆盖异步换轮、串行退档、库存复用、频控和收益去重。按[训练端反读步骤](Training/README.md#从-sdk-公开入口离线反读)可直接核对 SDK 输出的七个点位与 Parquet 明细。

## 文档约定

`Docs/Layers/` 描述当前源码，`Docs/Analyzes/` 存放总览、对接协议、分析与方案。`Docs/Old/` 归档历史文档和原始 Word 特征表。维护规则见 [AGENTS.md](AGENTS.md)。
