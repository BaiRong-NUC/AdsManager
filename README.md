# AdsManager

Unity 全屏广告管理器。激励和插屏分别备货，共用全屏展示权。每种格式可同时准备 Base 和一笔梯度。梯度在途时用 Base，梯度就绪后优先展示估值较高的库存，估值缺失或相同时优先梯度。

[上报点位与本地数据](Docs/Analyzes/广告埋点对接.md) · [文档导航与代码分层](Docs/Analyzes/广告SDK代码分层.md) · [Unity 接入](SDK/README.md#初始化与展示) · [训练与推理特征](Docs/Analyzes/PixelAntsColony-数据维度对齐.md) · [上探任务表](Docs/Analyzes/插屏主动上探V1任务表.md)

## 现在能做什么

| 问题 | 当前行为 | 说明 |
| --- | --- | --- |
| 如何安装？ | Ant 联调当前源码时选择 `SDK/Runtime/package.json`。使用 Git 快照时，已有 `Assets` 插件的项目选择 `?path=/Runtime`，新项目按需安装依赖后选择根包 | [本地联调与 Git 安装](SDK/README.md#安装) |
| 如何安排展示提示？ | 用 `IsInterstitialReady()`、`IsRewardedReady()` 预览库存。提交展示时 SDK 重新复核库存，并统一处理插屏与激励互斥 | [展示提示与全屏互斥](SDK/README.md#展示提示与全屏互斥) |
| 配很多个 ID 会全部加载吗？ | 每轮最多请求两个梯度，首档明确加载失败后才发第二档。跨轮等待上一笔终态，成功就复用 | [Flow](Docs/Layers/Flow.md) |
| 如何选档？ | 先按预测价冻结常规档 N。常规走 N → 相邻低一档 → Base。实收连跌且满足条件时上探 H → N → Base | [Decision](Docs/Layers/Decision.md) |
| 如何启用预测？ | 配置有效梯度后 SDK 自动读取内置 `ecpm-v1`，双格式共享模型并独立取历史。可用 `config.Model` 覆盖 | [接入预测](SDK/README.md#接入预测) · [模型验证](Docs/Layers/Decision.md#模型验证与开销) |
| 广告没准备好怎么办？ | 不阻塞游戏等待加载；本次请求结束后由游戏恢复界面 | [Flow](Docs/Layers/Flow.md) |
| 现在会上报哪些数据？ | SDK 默认自动上报选档、决策快照、加载请求、加载结果、展示机会、展示失败和收益七个点位。游戏业务点位按需调用 `FirebaseReporter.LogEvent` | [广告埋点流程图](Docs/Analyzes/广告埋点对接.md) |
| 能恢复上次收益吗？ | 本地统计存档 v1 按格式恢复最近三次确认展示、待结算关联与最近十笔已结算价格 | [Storage](Docs/Layers/Storage.md) |
| 如何取得训练数据？ | 训练端直接查询 Firebase 导出的 BigQuery 事件，按 `decision_id` 生成一轮一行的 Parquet。本地 JSONL 供调试 | [SDK 接入](SDK/README.md#决策快照与本地调试) · [训练读取](Training/README.md) |

## 通过 Git 安装

Gitee 和阿里云 Codeup 共用 `upm` 分支与版本标签。已有 MAX、Firebase 和 EDM4U 的 Ant 工程直接使用 [Runtime 地址](SDK/README.md#项目已通过-assets-安装插件)。新项目用 PowerShell 7.2 或更高版本运行以下命令，按输出顺序从 Package Manager 安装四个 `.tgz`，再添加 [SDK 根包地址](SDK/README.md#新项目或使用-upm-管理插件的项目)。

```powershell
./Tool/AI.Scripts/Get-AdsDependencies.ps1 -Destination D:/Unity/AdsDependencies
```

下载脚本从 AppLovin 和 Google 官方源获取依赖，按 SHA-256 校验并复用本地缓存。Unity 项目引用 `.tgz` 时应选择长期保存的位置。

## 发布 SDK

[发布脚本](Tool/AI.Scripts/Publish-AdsUpm.ps1)从已提交的 `SDK/` 生成独立 `upm` 分支，并以 [package.json](SDK/package.json) 的版本创建 `v版本号` 标签。根包声明第三方依赖，`Runtime` 子目录复用项目已安装的插件。发布树仅包含 SDK、文档、模型和依赖下载脚本。

```powershell
git fetch origin --tags
./Tool/AI.Scripts/Publish-AdsUpm.ps1
./Tool/AI.Scripts/Publish-AdsUpm.ps1 -Push
```

第一条脚本命令生成本地分支和标签，`-Push` 将二者一起推送至 `origin` 配置的各个推送地址。相同版本内容一致时复用原提交。更新发布内容时，同步修改 [根包](SDK/package.json) 和 [Runtime 包](SDK/Runtime/package.json) 的版本，更新安装示例与变更记录并提交，再运行脚本。发布前可通过 `git remote get-url --push --all origin` 检查目标。

### 离线交付

使用 `tar` 和[导出脚本](Tool/AI.Scripts/Export-AdsSdk.ps1)生成带齐依赖的 ZIP。首次导出将官方 UPM 包缓存到 `TMP/AdsSdk/PluginSources`。

```powershell
./Tool/AI.Scripts/Export-AdsSdk.ps1
```

交付文件为 `TMP/AdsManager-1.0.0.zip`。`Packages/` 下包含 AdsManager、MAX、Firebase Analytics、Firebase App 和 EDM4U 五个内嵌包。[导入验收](Docs/Analyzes/插屏主动上探V1任务表.md#139-ant-接入与首测准备)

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
