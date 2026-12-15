# AdsManager

Unity 全屏广告管理器。游戏传入版位和回调，SDK 为激励广告与插屏广告分别备货，展示时优先使用目标档，没有可用目标时尝试基准档。两个格式共用一个全屏展示权。

**从这里开始**：[架构总览与分层目录](Docs/Analyzes/广告SDK代码分层.md) · [Unity 接入](Docs/Layers/Host.md) · [数据维度对齐](Docs/Analyzes/PixelAntsColony-数据维度对齐.md) · [数据组埋点协议](Docs/Analyzes/广告埋点对接.md)

## 现在能做什么

| 问题 | 当前行为 | 说明 |
| --- | --- | --- |
| 配很多个 ID 会全部加载吗？ | 不会。每种格式按需准备基准和当前目标 | [Routing](Docs/Layers/Routing.md) |
| 会根据收益自动升档吗？ | 默认规则只保持或降档，尚未实现收益驱动的升档 | [Decision](Docs/Layers/Decision.md) |
| 广告没准备好怎么办？ | 不阻塞游戏等待加载；本次请求结束后由游戏恢复界面 | [Flow](Docs/Layers/Flow.md) |
| 现在会上报哪些数据？ | 默认不接外部分析。现有 Firebase 映射与数据组新协议不同 | [Tracking](Docs/Layers/Tracking.md) |
| 能恢复上次收益吗？ | 初始化前开启本地统计，按格式和实际单元读取历史 | [Statistics](Docs/Layers/Statistics.md) |

## 离线验证

运行时面向 .NET Standard 2.1。安装 [.NET 10 SDK](https://dotnet.microsoft.com/download/dotnet/10.0)，在仓库根目录执行：

```powershell
dotnet build AdsManager.slnx -c Release
dotnet run --project Test/Ads.Tests.csproj -c Release --no-build
```

[测试入口](Test/TestRunner.cs)使用模拟平台和本地接收器，不请求真实广告、不上传 Analytics 事件。异常场景会主动产生告警，以断言和退出码为准。该构建不验证 Unity 条件编译下的 MAX 插件。

## 文档约定

`Docs/Layers/` 描述当前源码，`Docs/Analyzes/` 放总览、对接协议、分析与方案。`Docs/Old/` 保存 `cabd5d1` 的旧版 README 和四份文档，保留历史路径与当时的判断，不作为当前接入说明。维护规则见 [AGENTS.md](AGENTS.md)。
