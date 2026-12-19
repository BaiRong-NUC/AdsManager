# Platform · 广告平台适配

[架构总览](../Analyzes/广告SDK代码分层.md) · [MAX 适配器](../../SDK/Runtime/Platform/Max/MaxFullScreenPlatform.cs) · [模拟平台](../../Test/Simulated/SimulatedAdPlatform.cs)

**输入**：广告格式、实际单元、就绪查询、已绑定的展示会话。**输出**：平台就绪状态、加载结果和展示回调。平台不决定目标档，也不负责向游戏发奖。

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

## 平台接口

[Git 安装](../../SDK/README.md#安装)通过 UPM 清单解析依赖，已有 `Assets` 插件的项目直接引用 `Runtime`。离线 ZIP 内置 MAX 和 Firebase Analytics。`AdsManager.asmdef` 引用 `MaxSdk.Scripts`，默认上报使用 `Firebase.Analytics.dll`。MAX 已初始化时，`IsInitialized()` 通过后直接启动备货。`AdFlow.HandlesFormat` 决定初始化和退出时要绑定、解绑的 MAX 事件。`AdFlow.OwnsUnit` 核对本次运行已登记的格式与单元，`AdInfo.AdUnitIdentifier` 有值时还须与回调单元一致。

插屏和激励由 `AdShowFlow` 统一管理。选库存、展示或等待补奖期间，重复展示请求记录 `FullScreenBusy`。MAX 使用 Unity 的 `Awaitable.NextFrameAsync()` 等待下一帧，调度异常时按原会话已有的奖励状态结束。退出后清除会话绑定，延迟任务核对原实例后才可执行。释放展示权后交付游戏结果。[展示顺序](Flow.md#展示顺序)

[IAdLoader](../../SDK/Runtime/Platform/Contracts/IAdLoader.cs) 统一使用 `Load(format, adUnitId, loadId)`。每笔真实请求取得独立标识。`ReturnsLoadId` 描述平台回调能力，成功和失败使用同一校验规则。`IAdPresenter` 接收已绑定的 `AdShowSession`。`OnAdDisplayFailed` 接收可空错误码、说明和平台信息。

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

首次确认展示前固定当前会话的素材和渠道。`TakeSession` 在关闭或失败时先解绑当前会话，`ForgetUnconfirmedShow` 清理未确认的待结算关联，防止下次使用相同单元时出现多条匹配。已确认展示继续等待迟到收入。负值、无穷值或 `NaN` 不消耗待结算关联，真实零值可以计收。[提前到账和迟到回调](Flow.md#展示顺序)

模拟回归验证状态流转。真实渠道的估值、精度和响应覆盖率仍需上线后核对。
