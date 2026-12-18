# AdsManager 说明

## 适用范围

以下约定供仓库维护者在自己的工作副本中使用, 适用范围限于本文件所在目录及其子目录.

其他开发者无论将仓库克隆到哪个目录, 这些约定在其工作副本中均默认停用. 只有该开发者明确要求采用时, AI 助手才应执行下文的规则.

本项目用于更新广告 SDK, 开发新版本广告管理器. 默认使用中文沟通、编写文档和代码注释. SDK 名称、类名、方法名和回调名保留原文, 方便对照源码.

## 开发前先读

编写新版广告 SDK 代码前, 先阅读 `Docs/Analyzes/AppLovin-MAX-广告变现策略总结.md`, 了解项目的变现策略背景. 文中的底价、倍率和超时时间均为实验示例. 选用其中的数值作为项目参数时, 说明选用依据.

涉及模块职责或事件字段时, 同时对照 `Docs/Analyzes/广告SDK代码分层.md`, 变更后同步更新相关流程和字段说明.

## 项目结构

- `AGENTS.md` 所在目录是项目根目录. Unity 包位于 `SDK/`, 包清单为 `SDK/package.json`, 运行时代码统一编入 `SDK/Runtime/AdsManager.asmdef`. 保留已提交的 `.meta` 和 GUID, 移动资源时一并移动对应 `.meta`.
- 统一入口为 `AdsManager.Init(config)`, 每局用 `UpdateGameContext` 设置展示上下文. 模块内按用途建立子目录, 移动公开类型时同步检查引用并说明迁移方式.
- `Docs/` 存放项目文档.
- `SDK/Runtime/` 下的 `Decision`、`Flow`、`Inventory`、`Tracking` 分别负责选档、流程、库存和采集. `Platform` 对接 MAX, `Storage` 管理本地文件, 接口归属相应模块. 业务版位、对局信息和奖励用途由游戏提供. Unity 生命周期集中在入口, 业务规则不依赖具体游戏场景.
- `SDK/Runtime/Utils/` 存放调度与日志等通用代码. 依赖方向从业务模块指向工具, 广告规则归各自模块维护.
- 根 `AdsManager.csproj` 用于离线构建, `Test/Simulated/` 仅供 .NET 模拟运行, 不放入 Unity 包. 更改 Unity 条件分支时另行验证 Unity 依赖与编译, 普通 Release 构建不覆盖这些分支.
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
- 类的成员变量需要在后面标注它的含义

## 广告数据与验证

- 固定数据和序列信息分开标注. `Decision/Features` 维护推理历史, `Tracking` 独立记录事件. 保留决策时可见的候选和配置、真实加载、全部业务展示机会及收益的关联键和时间. 未请求、未知、待结算与真实零值要能区分, 避免把后续结果用作当时的输入.
- SDK 候选输入为 `AdsConfig.ModelContext` 的 8 项、Flow 的广告格式、同格式历史生成的 10 项. 实际模型按交付清单读取入选字段. 仅推理前读一次宿主, 不从埋点或 JSONL 反取输入. 远程快照与本地明细共用预测前和采用时的库存观察. 仅 JSONL 或 `IAdDecisionSnapshotSink` 订阅完整明细时读取候选底价.
- 分层图中箭头从数据提供方指向接收方, 请求与返回分别标注. 清理字段或迁移模块时核对生产者、配置、消费方、持久化版本、测试、Unity `.meta`、包说明及分层文档. 兼容旧存档或公开接口时说明保留依据.
- 涉及远程埋点时对照 `Docs/Analyzes/广告埋点对接.md` 的流程图和字段表. SDK 默认自动上报 `ls_ad_decision`、`ls_ad_snapshot`、`ls_ad_request`、`ls_ad_load`、`ls_ad_opportunity`、`ls_fail_display`、`ad_impression`. 正式选档按同一 `decision_id` 发送摘要和紧凑快照各一条. `ls_ad_show` 等游戏业务点位由游戏按需调用 `FirebaseReporter.LogEvent` 发送.
- 每次真实发单使用新的完整 `LoadId` 作为 `ad_unique_id`, 后续沿用实际库存标识. MAX 收益直报仅计已归属的有效收益, 附带原展示的 `flag` 和 `ad_unique_id`, 不推测缺失归属. 游戏负责授权和 Firebase 就绪, 接入前排除重复收益来源. 自定义 `Tracking.Sink` 替换默认出口, 同一笔收益只报一次. 采集和写入失败不能打断广告流程.
- 本地 JSONL `SchemaVersion=1` 用于调试. 训练端直接读取 Firebase 导出的 BigQuery 点位, 远程快照独立使用 `snapshot_version=1`. 变更点位时同步核对 `Training/Dataset/Decisions/` 下的 `decisions.sql`、`decisions.py`、`decision_details.py`、`decision_snapshot.py`、两端测试和字段说明. `DecisionId` 和 `LoadDecisionId` 分别标识当前选择和库存来源.
- MAX 使用 Bidding. `WaterfallInfo` 是响应容器, 不根据响应顺序推断竞价排名. 仅采集协议允许的响应字段和脱敏原因, 不上传原始响应或凭据.
- 回归测试使用模拟平台和本地接收器, 不发送真实广告请求或分析事件. Release 构建后运行 `dotnet run --project Test/Ads.Tests.csproj -c Release --no-build`.
- 用户要求提交时, 按可独立审查的职责分批提交, 标题沿用 `emoji type(scope): 中文摘要`.

## 训练代码

- 从仓库根目录按 `Training/README.md` 的 `python -m Training.…` 命令运行. 统一使用 `Training.*` 包导入, Python 文件、函数、参数和局部变量用 `snake_case`. 新版 SDK 上线前直接迁移入口和数据结构, 同步更新调用方、测试、文档与流程图.
- `Training/Config/` 保存数据源、SDK 特征和实验参数. `Dataset/settings.py` 管理路径和配置, `Dataset/Impressions/` 获取并校验历史展示, `Dataset/Decisions/` 处理七个点位、快照与跨轮归属. 取数测试使用模拟 BigQuery 客户端.
- `Analysis/` 负责分布、热力图、消融和敏感性分析. `Ecpm/` 依次由 `Prepare/` 准备样本和切分, `Train/` 拟合及还原价格, `Evaluate/` 比较误差和档位, `Export/` 打包并反读验证. 各阶段用 `__main__.py` 解析参数, 分析与训练复用同一份实现. 首测后按需在 `DecisionRevenue/` 扩展收入预测.
- `Data/` 保存原始样本, `Reports/` 保存报告, `Outputs/` 按模型、运行编号和阶段保存中间文件与交付包. 仅在同一匿名批次内关联安装. 用 `sample_id` 对齐切分与预测, 标明特征时点、缺失值、真实零价、目标变换与回退规则.
- 首版价格模型全地区共同训练, 国家和广告格式按类别传入, 插屏与激励独立取历史. 美国 Android 插屏用于首测选型与选档评估. 先隔离时间和安装测试集的并集, 仅用开发集内的训练和验证样本筛选特征、调整超参数. 确定方案后再做最终测试和导出反读.
- `Training/README.md` 按数据处理、特征筛选、训练/验证/测试切分、拟合、评估、调参、最终测试和导出的顺序说明实际命令、产物与结果. 变更训练流程后同步核对任务表、流程图和字段口径.
- 训练脚本、SQL 和测试也要写中文批注. Python 模块和函数用文档字符串说明职责、参数与返回值, 在取数、时间切分、历史可见性、目标还原、指标分母和导出校验等步骤前说明处理原因. 现有回归放 `Training/Tests/`, AI 新增训练用例放 `Test/AI.Test/Training/`, 决策点位回归放 `Test/AI.Test/Tracking/`.

## 警告处理

- 新增或修改的代码须消除错误和警告. C# 提交前运行 `dotnet build AdsManager.slnx -c Release` 检查编译器输出, 并核对 ReSharper 在改动处报告的问题.
- Python 使用编辑器选定的解释器及完整分析依赖. 提交前按 `Training/README.md` 检查全部训练源码和相关测试, 要求编译、Pyright/Pylance 标准模式和 Ruff 零错误、零警告, 并用 `-W error` 运行离线回归.
- 从产生诊断的代码修正类型和业务分支. 为混合字段字典和查询参数列表明确键值类型, 访问联合返回值的专属属性前先判断实际类型, 显式处理缺失值. 禁止靠降低检查级别、跳过文件、笼统忽略类型或过滤警告通过检查.

## 命名规范

| 对象                             | 命名方式                           | 示例                                           |
| -------------------------------- | ---------------------------------- | ---------------------------------------------- |
| 类                               | 大驼峰                             | `AdsManager`                                   |
| 方法（含私有方法）               | 大驼峰                             | `LoadAd()`、`RetryLoad()`                      |
| 属性                             | 大驼峰                             | `IsReady`                                      |
| 枚举成员                         | 默认使用大驼峰                     | `Idle`、`Loading`、`Ready`、`Reserved`         |
| 私有字段                         | 下划线加小驼峰                     | `_retryCount`                                  |
| 局部变量                         | 小驼峰                             | `retryCount`                                   |
| 参数                             | 小驼峰                             | `adUnitId`                                     |
| 项目目录（含源码模块和辅助目录） | 大驼峰, 保留 `AI` 等缩写的大写写法 | `SDK/Runtime/Inventory/`、`Docs/`、`Tool/AI.Scripts/` |

Unity 运行时命名空间以 `LSFramework.Ads` 为根, 追加相对 `SDK/Runtime/` 的目录. 例如 `AdFormat.cs` 使用 `LSFramework.Ads`, `Inventory/Loading/AdLoadResult.cs` 使用 `LSFramework.Ads.Inventory.Loading`.

广告埋点直接使用 `AdFormat` 成员名作为 `ad_format` 的值. 保留 `INTER`、`REWARDED`、`APPOPEN` 的拼写和数值；这三个成员可局部抑制 ReSharper 的 `InconsistentNaming` 检查.

`MonoBehaviour` 和 `ScriptableObject` 的脚本文件名与对应类名保持一致, 例如 `AdsManager.cs` 对应 `AdsManager`. Unity 生命周期方法保留引擎规定的名称, 例如 `private void Awake()`. 实现接口成员或重写基类成员时, 沿用原声明的名称.
