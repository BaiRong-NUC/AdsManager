# Lifecycle · 初始化编排与状态快照

[架构总览](../Analyzes/广告SDK代码分层.md) · [AdSdkRuntime](../../SDK/Runtime/Lifecycle/AdSdkRuntime.cs) · [AdSdkState](../../SDK/Runtime/Lifecycle/AdSdkState.cs) · [FirebaseBootstrap](../../SDK/Runtime/Platform/Firebase/FirebaseBootstrap.cs) · [AttributionBootstrap](../../SDK/Runtime/Platform/Attribution/AttributionBootstrap.cs) · [MaxSdkLifecycle](../../SDK/Runtime/Platform/Max/MaxSdkLifecycle.cs)

`AdsManager.Init` 接收游戏配置，创建并绑定运行时。Lifecycle 负责组装接收器、初始化各平台、发布状态和释放资源。档位与库存规则分别由 Decision、Inventory 维护，Flow 决定何时提交广告。

## 模块职责

| 文件 | 职责 | 边界 |
| --- | --- | --- |
| [AdSdkRuntime](../../SDK/Runtime/Lifecycle/AdSdkRuntime.cs) | 按固定帧调度 `+0/+5/+10` 与 MAX 就绪后 `+5`，维护 `AdSdkState`，MAX 就绪并到达预加载帧后开放 `ActiveFlow` 并触发首轮预加载 | 不直接发起厂商调用，不参与选档、上探或展示状态机 |
| [AdTrackingFactory](../../SDK/Runtime/Lifecycle/AdTrackingFactory.cs) | 创建统计、可选 JSONL、游戏订阅、默认或自定义出口，向 Banner 与全屏提供同一收入接收器 | 业务字段由 Tracking 映射，原生调用归平台 |
| [AdSdkState](../../SDK/Runtime/Lifecycle/AdSdkState.cs) | 不可变状态快照，包含三个平台就绪状态、Remote Config 应用状态、国家码、Consent Flow 地理区域、iOS ATT 状态和失败原因 | 不保存可变业务数据，不暴露第三方 SDK 类型 |
| [FirebaseBootstrap](../../SDK/Runtime/Platform/Firebase/FirebaseBootstrap.cs) | 依赖检查、Crashlytics 开关、首次版本只写一次、初始用户属性、Remote Config 默认值/拉取/激活/回退/映射与一次性 `OnApplied` | 不阻塞后续帧步骤，不决定广告流程 |
| [AttributionBootstrap](../../SDK/Runtime/Platform/Attribution/AttributionBootstrap.cs) | 归因初始化调用、首次非空归因去重、用户属性同步、`ls_adjust_callback` 与 `OnAttribution` | 不直接引用 Adjust 类型，通过 `IAttributionPlatform` 调用厂商适配器 |
| [MaxSdkLifecycle](../../SDK/Runtime/Platform/Max/MaxSdkLifecycle.cs) | 订阅早于初始化；已初始化时复用 `GetSdkConfiguration()`，否则调用一次 `InitializeSdk()`；保存国家码、Consent Flow 地理区域与 ATT 状态 | 不订阅全屏加载/展示回调，不处理 Firebase 或 Adjust |

## 启动时序

实线表示调用或数据流向，虚线表示状态通知。

```mermaid
sequenceDiagram
    participant A as Ant 启动器
    participant E as AdsManager
    participant R as AdSdkRuntime
    participant F as FirebaseBootstrap
    participant J as AttributionBootstrap
    participant M as MaxSdkLifecycle
    participant B as BannerFlow
    participant P as AdFlow
    participant T as FirebaseEventSink
    A->>E: Gate 开放，提交 AdsConfig
    E->>R: 注入适配器、调度器与接收器
    R->>F: 第 0 帧发起依赖检查
    E-->>A: Init 是否受理
    par Firebase 独立返回
        F-->>R: FirebaseReady、RemoteConfigApplied 或错误
        opt 首次 FirebaseReady
            R-->>T: 发布状态后通知默认出口检查待发决策
        end
    and 按帧推进
        R->>J: 第 5 帧启动 Adjust
        J-->>R: 启动结果
        R->>M: 第 10 帧初始化或复用 MAX
        M-->>R: 有效配置或失败原因
        R-->>A: 发布 MAX 状态和国家码
        opt MAX 首次就绪后再等 5 帧
            R->>B: 有效 Banner 配置时创建隐藏视图
            R->>P: 开放 ActiveFlow，按格式启动首轮选档和预加载
            P-->>T: 正式选档后交付摘要和快照
            Note over P,T: Firebase 尚未就绪时，已授权的首轮参数留在内存，备货继续
        end
    end
```

1. **受理与冻结**：`AdsManager.Init(config)` 在主线程创建 `AdSdkRuntime`，复制 `FirebaseConfig`、`AttributionConfig` 及默认值和属性映射集合。`Init` 返回 `true` 只表示已受理，不代表任何平台或库存就绪。
2. **+0 帧 Firebase**：先登记依赖检查超时（默认 15 秒，可由 `FirebaseConfig.DependencyTimeout` 关闭），再调用一次 `CheckAndFixDependenciesAsync()`。依赖可用的同一调用栈内完成 Crashlytics 开关、首次版本只写一次和初始用户属性，然后异步设置 Remote Config 默认值、拉取并激活。`FirebaseReady` 只表示 Firebase App 可用，`RemoteConfigApplied` 独立发布；Remote Config 有独立超时（默认 10 秒）。
3. **+5 帧 Adjust**：`AttributionBootstrap` 调用一次 `IAttributionPlatform.Initialize` 并注册归因回调。`AppToken` 为空或调用抛错时记录 `AttributionError` 且 `AttributionReady=false`；初始化调用成功即 `AttributionReady=true`。归因回调只处理本进程第一次非空结果，同步用户属性、发送一次 `ls_adjust_callback` 并通知 `OnAttribution`。
4. **累计 +10 帧 MAX**：`MaxSdkLifecycle` 先订阅 `OnSdkInitializedEvent`。若 `MaxSdk.IsInitialized()` 为真，则读取 `GetSdkConfiguration()` 并复用配置，不重复初始化；否则登记初始化超时（默认 15 秒）并调用一次 `InitializeSdk()`。成功后保存规范化国家码、Consent Flow 地理区域和 iOS ATT 状态。
5. **MAX 就绪后第 5 帧**，`AdSdkRuntime` 先让有效的 `BannerFlow` 创建隐藏视图并自动首载，再开放 `ActiveFlow`。`AdFlow.PreloadOnSdkReady()` 触发各启用格式首次选档和备货。Ant 的插屏预测在此时从 `AdsManager.State.CountryCode` 取值。仅配 Base 的激励跳过模型，决策地区沿用 `UNKNOWN`。

帧推进由 [IFrameScheduler](Utils.md#帧调度) 负责。Unity 使用 `UnityFrameScheduler`，离线入口使用 `ImmediateFrameScheduler`。上图表示正常异步时序。复用已有状态或模拟平台同步完成时，状态通知可以早于 `Init` 返回。

## 状态快照

`AdsManager.State` 读取当前 `AdSdkState`，未初始化或已释放时返回 `AdSdkState.Empty`。`AdsConfig.OnStateChanged` 仅在快照字段发生变化时回调，回调内发生异常只记录告警，不中断初始化。

| 字段 | 含义 | 更新时机 |
| --- | --- | --- |
| `FirebaseReady` | Firebase App 可用 | `CheckAndFixDependenciesAsync()` 返回 `Available` 并完成 Crashlytics、首次版本和初始属性配置后 |
| `RemoteConfigApplied` | Remote Config 已应用远程值或回退默认值 | 拉取并激活成功，或失败/超时后回退默认值；业务回调 `OnApplied` 只调用一次 |
| `AttributionReady` | 归因平台初始化调用成功 | `IAttributionPlatform.Initialize` 正常返回 |
| `MaxReady` | MAX 返回有效配置并完成订阅清理 | 复用已有配置或 `OnSdkInitializedEvent` 返回成功配置后 |
| `CountryCode` | MAX 规范化国家码，未就绪为 `UNKNOWN` | 随 `MaxReady` 更新 |
| `ConsentFlowGeography` | MAX 返回的 Consent Flow 地理区域 | 随 `MaxReady` 更新 |
| `AppTrackingStatus` | MAX 返回的 iOS ATT 状态，其他平台为 `Unknown` | 随 `MaxReady` 更新 |
| `FirebaseError`、`RemoteConfigError`、`AttributionError`、`MaxError` | 对应步骤的失败或降级原因 | 失败、超时或回退时写入，后续成功清空对应错误 |

## 失败隔离与迟到结果

| 场景 | 行为 |
| --- | --- |
| Firebase 依赖失败、发起抛错或超时 | 写入 `FirebaseError` 并发布状态。Adjust、MAX 和预加载继续按帧启动。默认出口保留各格式已授权的首轮决策对，超时后迟到成功时尝试发送，退出时释放 |
| Firebase 超时后迟到成功 | 更新 `FirebaseReady=true`、清空错误并继续 Crashlytics、首次版本、用户属性和 Remote Config；不重放此前事件 |
| Remote Config 默认值、拉取或激活失败，或等待超时 | 使用冻结的默认值构造 `RemoteConfigSnapshot` 并调用一次 `OnApplied`；记录 `RemoteConfigError`；不阻塞广告与 Firebase 事件 |
| Adjust 配置缺失或初始化抛错 | 写入 `AttributionError`，MAX 仍按累计第 10 帧启动 |
| 重复或无字段的归因回调 | 空对象或无任何字段的回调忽略；首次非空归因之后的重复回调只记录日志，不再通知业务 |
| MAX 已初始化 | 读取 `GetSdkConfiguration()`。无效时记录失败并保留就绪订阅，迟到成功可以恢复，避免重复初始化 |
| 登记帧步骤时抛错 | 当前步骤在主线程立即执行一次，即使原任务已排队，迟到通知也会被同一执行标记拦截 |
| MAX 初始化失败或超时 | 写入 `MaxError`；保留对迟到成功回调的订阅，`ActiveFlow` 不开放、展示请求安全结束；Firebase/Adjust 不受影响 |
| 回调或订阅方抛错 | 平台适配器、状态通知和宿主回调分别捕获并记录日志，继续后续步骤 |
| `Dispose()` 后迟到回调 | 先置释放标记并解除平台通知订阅，再释放帧调度器、各平台模块、流程与全屏平台；迟到结果不再更新状态或安排任务 |

## 采集与依赖边界

- 游戏业务事件和默认广告出口共用 `UnityFirebaseReporter`，每次发送前复查 `FirebaseReady` 和 `Tracking.CanSend`。首次就绪时由 `AdSdkRuntime` 通知默认出口取出暂存的[首轮决策](Tracking.md)。其他事件沿用即时投递规则。Adjust 收入按 `AttributionReady` 及宿主条件判断。[启动回归](../../Test/AI.Test/Tracking/StartupDecisionTest.cs)
- `AdTrackingFactory` 在一次启动内选择唯一广告出口。自定义 `Tracking.Sink` 替换七点位和补充收入，游戏调用 `FirebaseReporter` 的业务事件继续经过公共出口。
- 首次版本、通关归因去重键和收入余额共用 [Storage/KeyValue](Storage.md)。订阅清理、帧任务取消、旧回调隔离由运行时统一收尾。[初始化回归](../../Test/AI.Test/Lifecycle/InitializationTest.cs)
