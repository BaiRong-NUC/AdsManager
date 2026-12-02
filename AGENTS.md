# AdsManager 说明

## 适用范围

以下约定供仓库维护者在自己的工作副本中使用, 适用范围限于本文件所在目录及其子目录.

其他开发者无论将仓库克隆到哪个目录, 这些约定在其工作副本中均默认停用. 只有该开发者明确要求采用时, AI 助手才应执行下文的规则.

本项目用于更新广告 SDK, 开发新版本广告管理器. 默认使用中文沟通、编写文档和代码注释. SDK 名称、类名、方法名和回调名保留原文, 方便对照源码.

## 开发前先读

编写新版广告 SDK 代码前, 先阅读 `Docs/Analyzes/AppLovin-MAX-广告变现策略总结.md`, 了解项目的变现策略背景. 文中的底价、倍率和超时时间均为实验示例. 选用其中的数值作为项目参数时, 说明选用依据.

## 项目结构

- `AGENTS.md` 所在目录是项目根目录. 新版广告管理器的源码按模块放入根目录下相应的子目录. 每个模块使用独立目录, 即使只有一个源码文件也遵循此约定.
- `Docs/` 存放项目文档.
- `Core/` 使用与宿主无关的广告概念编写接口、注释和日志. 业务版位由调用方传入, 奖励的具体用途由调用方处理. Unity 生命周期和复活等场景放在对应宿主、应用或示例中.
- `Utils/` 存放多个模块共用的代码, 按用途建立子目录, 例如 `Utils/Logging/`. `Core`、`Host` 和 `Adapters` 均可使用 `Ads.Utils`；依赖方向从业务模块指向 `Utils`, 工具类只处理通用逻辑, 广告加载、库存和展示规则归各自模块维护.
- `Log/` 存放代码运行日志.
- `Tool/` 存放常用工具. AI 为本项目编写或引入的工具及辅助脚本统一放在 `Tool/AI.Scripts/` 下.
- `Backups/` 存放中间版本的测试代码和旧版代码备份. 核对旧版广告管理器的行为时, 从 `Backups/Ads/AdsManager.cs` 入手. Git 已忽略 `Backups/`, 其他检出环境可能缺少这些文件.
- `Test/TestRunner.cs` 是整个测试工程的公共入口, `Main()` 在此统一调度测试用例. 开发者手写的测试放在 `Test/` 下.
- `Test/Support/` 存放手写测试和 AI 测试都可以使用的公共辅助代码, 例如断言类 `TestAssert`. 该目录的命名空间为 `LSFramework.Ads.Tests.Support`.
- `Test/AI.Test/` 存放 AI 编写的测试用例、场景专用辅助代码和测试脚本, 按职责划分子目录.

## 代码规范

- 项目代码中的逗号和句号统一使用英文半角 `,` 和 `.`, 包括普通注释、XML 文档注释、运行日志、异常消息和测试断言文本.
- 使用详细、易读的中文注释. 对加载、展示和回调等关键流程, 说明触发条件和处理原因.
- 所有项目代码都必须按逻辑步骤写清中文注释, 包括业务代码、测试用例、模拟实现和脚本. 一个方法包含多个处理阶段时, 在每个阶段的代码前说明目的、触发条件或预期状态变化, 禁止多个阶段连成大段代码却只有方法头的说明.
- 测试按场景分段注释. 说明初始状态、模拟了什么操作或回调, 以及随后一组断言要验证的行为. 涉及重复请求、迟到回调或异常重试时, 写明这些事件的先后顺序为何重要. 断言的失败提示用于定位失败, 场景注释仍须写在对应代码前.
- 为每个方法说明用途、各参数及返回值的含义. C# 方法使用 XML 文档注释：`<summary>` 描述用途, 每个参数对应一个 `<param>`, 有返回值时用 `<returns>` 说明.
- 保持缩进和换行一致, 每条语句独占一行, 较长的调用按参数分行.
- 在 C# 类中访问当前实例的任何字段时, 必须显式使用 `this.` 前缀, 例如 `this._units.TryGetValue(...)` 或 `this._retryCount = 0`.
- 按职责划分模块和类. 新增功能前先检查已有实现, 可复用的逻辑集中维护.
- 各模块打印运行日志时, 使用 `LSFramework.Ads.Utils.Logging` 下的 `AdsLog.Info()`、`AdsLog.Warn()` 和 `AdsLog.Error()`. 日志入口统一添加 `[AdsManager]` 前缀, 调用处可补充广告格式、Ad Unit 或操作名称, 方便筛选和定位.
- 显式处理所有业务分支, 包括查找失败、状态不匹配和调用抛出异常. 预期分支按业务约定返回, 例如重复预加载返回 `false`. 异常情况必须在处理处记录日志：可恢复或可忽略的异常用 `AdsLog.Warn()`, 导致当前操作中断的异常用 `AdsLog.Error()`. 日志应说明操作、相关标识和处理结果；捕获异常时保留异常详情, 重新抛出时使用 `throw;` 保留原始堆栈.
- 异常构造函数需要参数名时, 使用 `nameof(adUnitId)` 等表达式. 重命名参数时, 异常报告的参数名也会同步更新.

## 警告处理

- 新增或修改 C# 代码时, 尽量做到编译器和 ReSharper 零新增警告. 提交前运行 `dotnet build AdsManager.slnx -c Release` 检查编译器输出, 并核对 ReSharper 在本次改动处报告的问题.
- 优先修正触发警告的代码. 若已有对外契约要求保留原写法, 在代码旁说明兼容原因, 仅对相关成员或最小代码段抑制对应检查.

## 命名规范

| 对象 | 命名方式 | 示例 |
| --- | --- | --- |
| 类 | 大驼峰 | `AdsManager` |
| 方法（含私有方法） | 大驼峰 | `LoadAd()`、`RetryLoad()` |
| 属性 | 大驼峰 | `IsReady` |
| 枚举成员 | 默认使用大驼峰 | `Idle`、`Loading`、`Ready`、`Reserved` |
| 私有字段 | 下划线加小驼峰 | `_retryCount` |
| 局部变量 | 小驼峰 | `retryCount` |
| 参数 | 小驼峰 | `adUnitId` |
| 项目目录（含源码模块和辅助目录） | 大驼峰, 保留 `AI` 等缩写的大写写法 | `Core/Inventory/`、`Docs/`、`Tool/AI.Scripts/` |

C# 命名空间由所属 `.csproj` 的 `RootNamespace` 和文件相对工程目录的子目录组成. 例如 `Core/Ads.Core.csproj` 的根命名空间是 `LSFramework.Ads`, 因此 `Core/Contracts/AdFormat.cs` 使用 `LSFramework.Ads.Contracts`, `Core/Inventory/AdUnitInventory.cs` 使用 `LSFramework.Ads.Inventory`.

已上线的 `ls_ad_show` 埋点直接使用 `AdFormat` 成员名作为 `ad_format` 的值. 保留 `INTER`、`REWARDED`、`APPOPEN` 的拼写和数值；这三个成员可局部抑制 ReSharper 的 `InconsistentNaming` 检查.

`MonoBehaviour` 和 `ScriptableObject` 的脚本文件名与对应类名保持一致, 例如 `AdsManager.cs` 对应 `AdsManager`. Unity 生命周期方法保留引擎规定的名称, 例如 `private void Awake()`. 实现接口成员或重写基类成员时, 沿用原声明的名称.
