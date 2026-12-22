# Platform · 广告平台适配

[架构总览](../Analyzes/广告SDK代码分层.md) · [MAX 适配器](../../SDK/Runtime/Platform/Max/MaxFullScreenPlatform.cs) · [MAX 生命周期](../../SDK/Runtime/Platform/Max/MaxSdkLifecycle.cs) · [Firebase 适配器](../../SDK/Runtime/Platform/Firebase/FirebasePlatform.cs) · [Adjust 适配器](../../SDK/Runtime/Platform/Adjust/AdjustPlatform.cs) · [模拟平台](../../Test/Simulated/SimulatedAdPlatform.cs)

**输入**：广告格式、实际单元、就绪查询、已绑定的展示会话，以及 Firebase、Adjust、MAX 的初始化配置。**输出**：平台就绪状态、加载结果、展示回调和第三方平台环境状态。平台不决定目标档，也不负责向游戏发奖。

| 平台通知 | 当前交给核心的内容 | 对接限制 |
| --- | --- | --- |
| 加载成功 | 格式、单元 ID、渠道、估值和响应 | [MaxAdDetails](../../SDK/Runtime/Platform/Max/MaxAdDetails.cs) 只提取可用字段 |
| 加载失败 | 格式、单元、失败原因、可重试性、错误码 | MAX 返回 `MaxSdkBase.ErrorCode.InvalidAdUnitId`（`-5603`）时禁用该单元。远程只记录脱敏错误分类 |
| 确认展示 | 原会话确认展示，记录可用的素材和渠道线索 | `Show` 正常返回不能代替本回调 |
| 点击 | 对应会话的 `OnAdClicked()` | 仅在确认展示后到首次结束前有效，多次点击逐次编号 |
| 展示失败 | 取回原会话，传递错误码、错误说明、渠道和估值 | 使用失败回调当时可见的信息 |
| 奖励 | 校验单元、版位及双方可用的素材和渠道，原激励会话锁定首次有效奖励 | 已收到收益的会话仍保留展示时的素材与渠道 |
| 隐藏 | 插屏直接关闭。已展示且未获奖的激励先记录关闭，等下一帧结算 | 只接受原会话的补奖，重复隐藏不会延长等待 |
| 收益 | 美元金额、渠道、精度 | 匹配原会话或转入未归属收益，不得重复确认 |

## 平台模块边界

| 模块 | 输入与职责 | 提供给上层 |
| --- | --- | --- |
| [Platform/Contracts](../../SDK/Runtime/Platform/Contracts/) | 厂商无关的配置、枚举、接口及回调 | `IMaxSdkPlatform`、`IAdPlatformCallbacks`、`IAdPresentation`、`IBannerPlatform`、`IFirebaseAnalytics` 等 |
| [Platform/Max](../../SDK/Runtime/Platform/Max/) | `MaxSdkLifecycle` 订阅、初始化与复用，`MaxSdkPlatform` 执行 MAX 原生调用，`MaxFullScreenPlatform` 处理全屏会话，`MaxBannerPlatform` 处理独立视图 | 环境快照、加载结果、展示事件、已知归属的奖励与收入 |
| [Platform/Firebase](../../SDK/Runtime/Platform/Firebase/) | `FirebaseBootstrap` 驱动依赖检查、超时、默认值、远程配置和属性同步。`FirebasePlatform` 实现初始化与 Analytics 发送契约 | Firebase 就绪状态与 `RemoteConfigSnapshot` |
| [Platform/Attribution](../../SDK/Runtime/Platform/Attribution/) | 启动归因、首次有效回调去重、用户属性映射、通关事件去重 | `AttributionInfo`、`ls_adjust_callback` 和可选的 `OnAttribution` |
| [Platform/Adjust](../../SDK/Runtime/Platform/Adjust/AdjustPlatform.cs) | 调用 Adjust 5.6.0，归因回调切回主线程，按映射提交业务事件和正收入 | 通过 `IAttributionPlatform` 交付结果 |

```mermaid
flowchart TD
    Life[AdSdkRuntime] -->|初始化或复用| MX[MaxSdkLifecycle]
    MX -->|IMaxSdkPlatform| Native[MaxSdkPlatform]
    Native -.环境快照.-> MX
    MX -.状态变化.-> Life
    Inventory[Inventory] -->|IAdLoader 加载与就绪查询| Full[MaxFullScreenPlatform]
    Full -.就绪结果.-> Inventory
    Full -.IAdPlatformCallbacks 加载终态.-> Flow[AdFlow]
    Flow -->|格式、单元和平台信息| Inventory
    Flow -->|IAdPresenter 展示| Full
    Full -.IAdPresentation 单次结果.-> Session[AdShowSession]
    Banner[BannerFlow] -->|IBannerPlatform 创建、显隐、刷新与重试| View[MaxBannerPlatform]
    View -.加载结果、网络失败分类与实收.-> Banner
```

## 平台接口

根 [SDK/package.json](../../SDK/package.json) 声明 MAX 9.7.1、EDM4U 1.2.190、Firebase 四件套 13.4.0 与 Adjust 5.6.0，离线 ZIP 内置同一组 7 个依赖。`AdsManager.asmdef` 引用 `MaxSdk.Scripts` 与 `AdjustSdk.Scripts`，Firebase 程序集由 UPM 解析或预编译 DLL 自动引用。

`AdSdkRuntime` 在累计第 10 帧调用 [MaxSdkLifecycle](../../SDK/Runtime/Platform/Max/MaxSdkLifecycle.cs)。它先订阅就绪通知，再通过 `IMaxSdkPlatform` 读取已有配置或发起初始化。成功后解除初始化订阅。无效复用配置保留迟到恢复路径。全屏适配器只调用 `Bind(IAdPlatformCallbacks)` 注册已启用格式的事件，通过 `HandlesFormat`、`OwnsUnit` 以及可用的 `AdUnitIdentifier` 核对来源。

插屏和激励由 `AdShowFlow` 统一管理。选库存、展示或等待补奖期间，重复展示请求记录 `FullScreenBusy`。MAX 使用 Unity 的 `Awaitable.NextFrameAsync()` 等待下一帧，调度异常时按原会话已有的奖励状态结束。退出后清除会话绑定，延迟任务核对原实例后才可执行。释放展示权后交付游戏结果。[展示顺序](Flow.md#展示顺序)

[IAdLoader](../../SDK/Runtime/Platform/Contracts/IAdLoader.cs) 接收 `Load(format, adUnitId, loadId)`，每笔真实请求取得独立标识。`ReturnsLoadId` 描述平台回调能力。[IAdPresenter](../../SDK/Runtime/Platform/Contracts/IAdPresenter.cs) 接收 [IAdPresentation](../../SDK/Runtime/Platform/Contracts/IAdPresentation.cs)。具体会话由 Flow 持有，平台通过这个接口交付展示、点击、奖励、关闭、失败及收入。

```mermaid
sequenceDiagram
    participant I as Inventory
    participant P as IAdLoader
    participant F as AdFlow
    I->>P: Load(format, adUnitId, loadId)
    alt ReturnsLoadId 为真
        P-->>F: 成功或失败，带发单时的 loadId
    else MAX 回调
        P-->>F: 成功或失败，带格式、单元和平台信息
    end
    F->>I: 转交回调与可用标识
    alt 格式、单元、在途状态或标识校验失败
        I->>I: 忽略本次回调，保留在途请求
    else 校验通过
        I->>I: 按原 LoadId 结算一次
    end
```

### Banner 加载反馈

`MaxBannerPlatform` 先核对广告单元，再通过原有 `IBannerPlatform.LoadFailed` 通知流程。新增的内部接口 `IBannerFailureInfo` 让流程在回调中读取网络失败分类，已有实现继续使用原回调签名。MAX 返回 `NetworkError`、`NetworkTimeout` 或 `NoNetwork` 时，`BannerFlow` 根据当前显示意图安排[有限重试](Flow.md#banner-的独立流程)。

本地日志记录单元、错误码和 `latencyMs`，网络错误消息含 `Unable to resolve host` 时附加 `reason=DNS`，原始地址和响应内容留在 MAX 内。加载成功后记录 `MAX Banner 加载成功`，供观测台更新状态。

## MAX Bidding 的加载字段

项目使用 Bidding。`WaterfallInfo` 是 [MAX Unity SDK](https://github.com/AppLovin/AppLovin-MAX-Unity-Plugin/blob/master/DemoApp/Assets/MaxSdk/Scripts/MaxSdkBase.cs) 的接口名。`NetworkResponses` 描述 SDK 返回的渠道加载状态，不能用列表顺序推断竞价排名，也不能据此还原所有参与方的出价。

| `ls_ad_load` 参数 | 取值 |
| --- | --- |
| `ad_source` | 加载成功的广告来自哪个渠道。将 `AdInfo.NetworkName` 从 MAX 回调传给库存和采集层 |
| `value` | `OnAdLoaded` 回调的 `AdInfo.Revenue`，单次美元估值。非负有限值写入库存，两份有效估值供 Flow 比较。缺失或无效时省略，实际结算取收益回调 |
| `network_responses` | 成功从 `AdInfo`、失败从 `ErrorInfo` 读取 `WaterfallInfo.NetworkResponses`，仅编码可用的渠道、加载状态、耗时和错误码。缺失不代表无人出价 |
| `retry_times` | 由[库存](Inventory.md)按格式和单元维护，首败为 1，成功清零 |
| `message` | 加载失败时的 `ErrorInfo.Message`。仅传可安全分享的原因，去除标识符、凭据和 URL 参数，无法安全提取时用错误分类 |

完整编码及缺失值约定见[广告埋点对接](../Analyzes/广告埋点对接.md)。

## 迟到回调

`ReturnsLoadId=true` 时，缺少标识或标识不匹配的回调都会被忽略。MAX 的 `ReturnsLoadId=false`，实际回调只提供单元和平台信息，适配器按对应订阅补充格式。库存核对格式、单元和在途状态，显式传入的标识也必须匹配。同一单元重试后，MAX 缺少可区分前后两笔请求的标识，无法可靠识别前一笔的迟到结果。

展示关闭后仍可能收到收益。适配器按格式、单元及可用的版位、素材、渠道筛选等待记录，每个单元最多保留 32 条待归属会话。没有唯一匹配时不强行绑定。数据组需要的 `ad_unique_id` 也必须服从此规则。

展示前绑定实际库存的已知素材和渠道，确认时补齐缺失字段。同单元、同版位的旧回调若与本次素材或渠道冲突，会被隔离。奖励或收入早到时先保留必要标量，待确认后再匹配，收入保留原始 UTC 毫秒。未确认即关闭或失败时清理等待，已确认的展示仍可接收迟到收入。负数、无穷值和 `NaN` 不能消耗结算资格，真实零值有效。超过每单元 32 条待结算记录时改为按数量排空，期间的回调记为未归属。

MAX 回调缺少 SDK 生成的展示流水号。如果前后两次单元、版位、素材和渠道完全相同或都缺失，平台信息不足以判明所有迟到重复回调。收益存在多个可能会话时只做未归属记录。[相邻展示回放](../../Test/AI.Test/Unity/MaxSessionIsolationTest.cs) · [展示时序](Flow.md#展示顺序)

模拟回归验证状态流转。真实渠道的估值、精度和响应覆盖率仍需上线后核对。
