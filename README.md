# AdsManager

Unity 广告管理器。游戏提供单元、策略和对局信息，SDK 负责 Firebase、Adjust、MAX 初始化、库存、展示与收入归属。插屏和激励分别备货并共用全屏展示权，Banner 独立管理显隐与刷新。

[上报点位与本地数据](Docs/Analyzes/广告埋点对接.md) · [文档导航与代码分层](Docs/Analyzes/广告SDK代码分层.md) · [Unity 接入](SDK/README.md#初始化与展示) · [训练与推理特征](Docs/Analyzes/PixelAntsColony-数据维度对齐.md) · [上探任务表](Docs/Analyzes/插屏主动上探V1任务表.md)

Ant `feature/ant-ads-sdk-test` 合入 `android` 主线后，使用本地 SDK 根包完成启动、4 处插屏、9 处激励和 Banner 接入。Android、iOS 两个 Unity 目标和 Android 隔离真机均已通过 13 处版位回放。[接入总图与验收表](Docs/Analyzes/Ant接入新广告SDK第二阶段方案.md) · [逐页结果与候选包](Docs/Analyzes/Ant接入新广告SDK第二阶段方案.md#94-版位回放与-android-候选包)

## 现在能做什么

| 问题 | 当前行为 | 说明 |
| --- | --- | --- |
| 如何安装？ | Ant 引用 `SDK/package.json`。SDK 声明 7 项依赖，游戏用 5 个 Google 本地归档、AppLovin 与 OpenUPM 两个注册表解析 | [本地联调与 Git 安装](SDK/README.md#安装) |
| 如何安排展示提示？ | 用 `IsInterstitialReady()`、`IsRewardedReady()` 预览库存。提交展示时 SDK 重新复核库存，并统一处理插屏与激励互斥 | [展示提示与全屏互斥](SDK/README.md#展示提示与全屏互斥) |
| 配很多个 ID 会全部加载吗？ | 每轮最多请求两个梯度，首档明确加载失败后才发第二档。跨轮等待上一笔终态，成功就复用 | [Flow](Docs/Layers/Flow.md) |
| 如何选档？ | 先按预测价冻结常规档 N。常规走 N → 相邻低一档 → Base。实收连跌且满足条件时上探 H → N → Base | [Decision](Docs/Layers/Decision.md) |
| 如何启用预测？ | 配置有效梯度后 SDK 自动读取内置 `ecpm-v1`，双格式共享模型并独立取历史。可用 `config.Model` 覆盖 | [接入预测](SDK/README.md#接入预测) · [模型验证](Docs/Layers/Decision.md#模型验证与开销) |
| 广告没准备好怎么办？ | 不阻塞游戏等待加载；本次请求结束后由游戏恢复界面 | [Flow](Docs/Layers/Flow.md) |
| 现在会上报哪些数据？ | SDK 默认自动上报选档、决策快照、加载请求、加载结果、展示机会、展示失败和收益七个点位。游戏业务点位按需调用 `FirebaseReporter.LogEvent` | [广告埋点流程图](Docs/Analyzes/广告埋点对接.md) |
| 如何观察手机上的广告？ | 在仓库根目录运行 `.\Tool\AdsMonitor\build-release.ps1 -LocalFiles -Install`，再运行 `.\Tool\AdsMonitor\start.ps1` 查看决策 | [打包和安装](Docs/Tools/AdsMonitor.md#构建与安装-android-release) · [清数据安装](Docs/Tools/AdsMonitor.md#清数据安装) |
| 能恢复上次收益吗？ | 本地统计存档 v1 按格式恢复最近三次确认展示、待结算关联与最近十笔已结算价格 | [Storage](Docs/Layers/Storage.md) |
| 如何取得训练数据？ | 训练端直接查询 Firebase 导出的 BigQuery 事件，按 `decision_id` 生成一轮一行的 Parquet。本地 JSONL 供调试 | [SDK 接入](SDK/README.md#决策快照与本地调试) · [训练读取](Training/README.md) |

## 通过 Git 安装

本阶段优先用[本地根包](SDK/README.md#ant-本地联调)。`v1.0.0` 记录的是早期四依赖快照。安装支持本阶段接口的源码提交时，Git URL 使用 `?path=/SDK#<提交哈希>`，并核对来源仓库中已有该提交。安装独立发布分支时直接选择包根目录。详见 [Git 安装](SDK/README.md#git-安装)。

PowerShell 7.2 及以上可一次准备七个依赖归档。Ant 只引用其中五个 Google 归档，使用七个本地归档的项目按输出顺序安装。

```powershell
./Tool/AI.Scripts/Get-AdsDependencies.ps1 -Destination D:/Unity/AdsDependencies
```

下载脚本按 SHA-256 校验 Google、AppLovin 和 OpenUPM 的归档，复用已校验的本地缓存。Unity 项目直接引用的归档需保存在稳定路径。

## 发布 SDK

[发布脚本](Tool/AI.Scripts/Publish-AdsUpm.ps1)从已提交的 `SDK/` 生成独立 `upm` 分支，按[根清单](SDK/package.json)的版本创建标签。树中只含 SDK、包说明、模型与依赖下载脚本。

```powershell
git fetch origin --tags
./Tool/AI.Scripts/Publish-AdsUpm.ps1
./Tool/AI.Scripts/Publish-AdsUpm.ps1 -Push
```

生成本地分支和标签后，`-Push` 会推送到 `origin` 配置的各个推送地址。内容变更需先更新根清单版本、安装示例及变更记录。相同版本只复用内容一致的提交。

### 离线交付

使用 `tar` 和[导出脚本](Tool/AI.Scripts/Export-AdsSdk.ps1)生成带齐依赖的 ZIP。首次导出将官方 UPM 包缓存到 `TMP/AdsSdk/PluginSources`。

```powershell
./Tool/AI.Scripts/Export-AdsSdk.ps1
```

交付路径为 `TMP/AdsManager-<version>.zip`。`Packages/` 包含 AdsManager、MAX、Adjust、EDM4U 和 Firebase App、Analytics、Remote Config、Crashlytics 共八个内嵌包。[导入验收](Docs/Analyzes/插屏主动上探V1任务表.md#139-ant-接入与首测准备)

## 离线验证

运行时面向 .NET Standard 2.1。安装 [.NET 10 SDK](https://dotnet.microsoft.com/download/dotnet/10.0)，在仓库根目录执行：

```powershell
dotnet build AdsManager.slnx -c Release
dotnet run --project Test/Ads.Tests.csproj -c Release --no-build
```

[测试入口](Test/TestRunner.cs)使用模拟平台和本地接收器，MAX 适配器的订阅与解绑通过内存回调回放。异常场景会主动产生告警，以断言和退出码为准。Unity 条件编译单独使用目标版本编译器与真实插件引用。[宿主适配验收](Docs/Analyzes/插屏主动上探V1任务表.md#139-ant-接入与首测准备)

[双格式离线验收](Docs/Analyzes/插屏主动上探V1任务表.md#138-离线验收结果)覆盖异步换轮、串行退档、库存复用、频控和收益去重。按[训练端反读步骤](Training/README.md#从-sdk-公开入口离线反读)可直接核对 SDK 输出的七个点位与 Parquet 明细。

### Ant 独立导入验收

在 Windows 上用 PowerShell 7.2 及以上运行，指定实际工程和安装了相应平台支持的 Unity。验证脚本在 `TMP/` 建立独立工程，从空 Library 解析 UPM。默认只做导入和内存后端回放，Android 额外执行 EDM4U。

```powershell
$antProject = 'D:/Unity/UnityCode/Ant/Ant'
$unityEditor = 'D:/Unity/UnityEditor/6000.3.30f1/Editor/Unity.exe'
./Tool/AI.Scripts/Test-AntAds.ps1 -AntProject $antProject -UnityEditor $unityEditor -BuildTarget Android
./Tool/AI.Scripts/Test-AntAds.ps1 -AntProject $antProject -UnityEditor $unityEditor -BuildTarget iOS
```

在任一命令末尾追加 `-PlayPlacements`，导入通过后将从 `LoadingScene` 进入 Play Mode，使用实际游戏页面、广告服务和本地模拟平台验证选档、回调、发奖、去广告权益与跳转。每轮结果写入该次独立工程的 `Play.log`，成功时输出 `ANT_PLAY PASS pages=13`。

Android 使用 `-DeviceApk` 可在回放通过后额外生成独立包 `com.pixel.ants.colony.placementqa`。脚本核对成品包名、联网权限和广告 ID 权限后输出 APK 路径，安装启动后会在设备上自动回放。需要复用已有 Gradle 缓存时传入 `-GradleHome`。

```powershell
./Tool/AI.Scripts/Test-AntAds.ps1 -AntProject $antProject -UnityEditor $unityEditor -BuildTarget Android -DeviceApk
```

[验收脚本](Tool/AI.Scripts/Test-AntAds.ps1)会报告 SDK 源文件数、依赖版本、聚合网络识别结果、模型读取结果和宿主行为。iOS 标识、Firebase 配置文件、AdMob App ID 按实际存在性单列，原生构建和真机验收见[任务表](Docs/Analyzes/插屏主动上探V1任务表.md#139-ant-接入与首测准备)。

## 文档约定

`Docs/Layers/` 描述当前源码，`Docs/Analyzes/` 存放总览、对接协议、分析与方案。`Docs/Old/` 归档历史文档和原始 Word 特征表。维护规则见 [AGENTS.md](AGENTS.md)。
