# AdsManager SDK 观测台

以下命令在 AdsManager 仓库根目录执行，支持 Windows PowerShell 5.1 和 PowerShell 7。如果已进入 `Tool\AdsMonitor`，将命令前缀 `.\Tool\AdsMonitor\` 换成 `.\` 即可。[打包脚本](../../Tool/AdsMonitor/build-release.ps1) · [安装脚本](../../Tool/AdsMonitor/install-aab.ps1) · [观测台入口](../../Tool/AdsMonitor/start.ps1)

启动观测台会打开 [本机页面](http://127.0.0.1:18766/)。启动脚本优先使用项目里的 `TMP/EcpmEnv`，其次查找系统 Python 3.10 及以上版本。`-NoBrowser` 可只启动服务，`-Archive` 可指定其他归档目录。

工具根目录只放 PowerShell 入口，Python 服务位于 [Scripts](../../Tool/AdsMonitor/Scripts/)，网页资源位于 [Web](../../Tool/AdsMonitor/Web/)，Android 构建辅助代码位于 [Android](../../Tool/AdsMonitor/Android/)。

## 构建与安装 Android Release

### 在仓库根目录打包、安装并查看选档

手机开启 USB 调试并授权电脑。下面的命令会保留现有游戏进度。

```powershell
Set-Location -LiteralPath 'D:\C#\AdsManager'

# 生成正式签名的观测包, 验证通过后将本次生成的文件覆盖安装到手机.
.\Tool\AdsMonitor\build-release.ps1 -LocalFiles -Install

# 启动本机观测台.
.\Tool\AdsMonitor\start.ps1
```

打开[本机页面](http://127.0.0.1:18766/)，选择手机及 `com.pixel.ants.colony`，点击「开始监控」，然后手动打开游戏。进入「选档决策」，在 MAX 就绪后等待首批事件写入，通常约 10 秒。点击一条决策可查看「预测前输入」和候选库存。

**如果刚才只用了 `-LocalFiles` 打包**，已有的观测包可以直接安装。以下命令只选 `_Monitor_`，缺少对应包时会提示重新构建。

```powershell
.\Tool\AdsMonitor\install-aab.ps1 -LocalFiles
```

| 在仓库根目录执行 | 构建或选择的文件 | 手机上的操作 |
| --- | --- | --- |
| `.\Tool\AdsMonitor\build-release.ps1` | 新建 `_Release_` | 仅打包 |
| `.\Tool\AdsMonitor\build-release.ps1 -LocalFiles` | 新建 `_Monitor_` | 仅打包 |
| `.\Tool\AdsMonitor\build-release.ps1 -Install` | 新建 `_Release_` | 安装本轮产物，保留进度 |
| `.\Tool\AdsMonitor\build-release.ps1 -LocalFiles -Install` | 新建 `_Monitor_` | 安装本轮产物，保留进度 |
| `.\Tool\AdsMonitor\install-aab.ps1` | 最新 `_Release_` | 覆盖安装，保留进度 |
| `.\Tool\AdsMonitor\install-aab.ps1 -LocalFiles` | 最新 `_Monitor_` | 覆盖安装，保留进度 |

`-Install` 控制构建完成后是否安装。`-LocalFiles` 在打包时为本次 Player 编译增加 `ADS_MANAGER_LOCAL_FILES`，默认启用 AdsTracking 分卷和广告点位客户端调用日志。游戏在初始化前显式设置的 `Tracking.LocalFiles` 优先。观测包使用正式签名和原有平台环境。正式包默认关闭调试明细，仍按游戏配置进行模型预测、历史统计和远程上报。

**正式包和观测包可以共用包名和版本号。** 例如打包得到 `_Monitor_3.3.1_331_…`，随后单独执行 `install-aab.ps1`，脚本会选择 `_Release_3.3.1_331_…`。安装前看输出的完整文件名。对于带 Unity 构建 ID 的包，安装完成后脚本会从设备基础 APK 读回 `build-guid`，与本轮 AAB 比对。

### 清数据安装

**`-ClearData` 会清除所选设备当前用户的游戏进度、偏好设置、广告历史和本地分卷。** 如需保留本次观测，先点击「停止并保存」。安装时先执行覆盖安装，再核对包名、版本号和可用的 Unity 构建 ID，全部通过后才清数据。签名冲突、降级或安装失败会中止操作。若清理失败，脚本会明确提示安装已经完成。

从仓库根目录按需选择下面一条命令。

```powershell
# 重新打包, 安装观测包并清空本地数据.
.\Tool\AdsMonitor\build-release.ps1 -LocalFiles -Install -ClearData

# 复用已有观测包, 安装并清空本地数据.
.\Tool\AdsMonitor\install-aab.ps1 -LocalFiles -ClearData

# 复用已有正式包, 安装并清空本地数据.
.\Tool\AdsMonitor\install-aab.ps1 -ClearData
```

构建脚本的 `-ClearData` 要与 `-Install` 同用。安装脚本的 `-NoInstall` 只生成拆分 APK，和 `-ClearData` 互斥。可用 `.\Tool\AdsMonitor\install-aab.ps1 -LocalFiles -ClearData -WhatIf` 预览文件、设备和清理范围。`-CleanInstall` 是 `-ClearData` 的别名。

### 指定工程、签名、文件和设备

默认游戏工程为 `D:\Unity\UnityCode\Ant\Ant`。可使用 `-ProjectPath` 指定其他 Unity 游戏，或在当前 PowerShell 设置 `$env:ADS_MONITOR_PROJECT` 供两个脚本共用。编辑器版本取自 `ProjectSettings/ProjectVersion.txt`。请安装对应版本的 Android Build Support、SDK、NDK 和 OpenJDK。脚本支持通过 `-UnityEditor` 或 `UNITY_EDITOR_PATH` 指定 `Unity.exe`。

构建会把游戏资产、启用场景、项目设置及本地 UPM 依赖同步至游戏工程中的 `Build/AdsMonitorRelease/`，使用独立的 Unity 缓存和 `Build/AdsMonitorGradle/`。这两个目录由脚本管理。可用 `-GradleHome` 指定已有 Gradle 用户目录。首轮导入用时较长，进度见 `Builds/Logs/AdsMonitor-Release-*.log`。

签名来自游戏的 `BuildConfig/AndroidSigning.json`，也可以通过 `-SigningConfig` 指定本机配置。字段为 `keystorePath`、`keystorePassword`、`keyAlias`、`keyAliasPassword`。密钥库相对路径以游戏根目录为准。Ant 模板中以“你的”开头的别名使用同一密钥库在 PlayerSettings 里的别名，模板中的独立密钥口令沿用库口令。若两者不同，请提供完整的本地签名配置。

产物通过 bundletool、JDK 签名和清单校验后写入 `Builds/Android/`。`-OutputDir` 可更改输出目录。自定义目录或需要安装某个历史构建时，用 `-Aab` 直接指定文件，和自动选择的 `-LocalFiles` 二选一。脚本自动选择唯一在线设备，多台设备时可输入编号或指定 `-Device`。

```powershell
# 指定另一个项目, 构建完成后安装到选中的设备.
.\Tool\AdsMonitor\build-release.ps1 -ProjectPath 'D:\Unity\OtherGame' -Install -Device 'emulator-5554'

# 指定已有 AAB 的完整文件路径, 安装并保留当前数据.
.\Tool\AdsMonitor\install-aab.ps1 -Aab 'D:\Builds\my-monitor.aab' -Device 'emulator-5554'

# 为已连接手机生成拆分 APK 集合, 保留在游戏的 Build/AdsMonitorApks 下供检查.
.\Tool\AdsMonitor\install-aab.ps1 -Aab 'D:\Builds\game-release.aab' -NoInstall
```

## 在手机上测试任意接入 AdsManager 的游戏

1. 手机开启 USB 调试并授权电脑，在页面选择 Android 设备。可点击刷新按钮重新读取设备和已安装应用。
2. 在「游戏包名」中搜索或粘贴完整包名。已有 `AdsTracking` 目录的应用会排在前面。每台手机单独记住上次选中的包名。
3. 点击「开始监控」。可以先启动监控再打开游戏，也可以在游戏运行时连接。工具每轮读取当前包的 SDK 分卷和主进程 Logcat。切换到「历史会话」时，后台继续记录当前目标。
4. 在手机上触发要检查的广告流程。需要从冷启动观察时，点击「重启应用」会关闭并重新打开所选包。SDK 按批次落盘，首条入队后最多等待 10 秒。点击「停止并保存」会再读取一次增量，近期回调尚未落盘时会等待剩余写入时间。切换设备或游戏前先停止当前监控。
5. 要直接读取手机上的旧分卷，选择设备和游戏后点击「重启应用」右侧的归档图标。相同内容重复读取会复用已有归档。该操作只读文件，无需启动游戏。

观测台从 ADB 读取目标包的本地记录。界面只监听 `127.0.0.1`，所有页面资源随工具一起提供。监控已安装的游戏只需设备与包名。

### 直接查看选档决策

启动服务后可打开[本机选档决策](http://127.0.0.1:18766/?page=decisions)。开始监控后再进入游戏。MAX 就绪后第 5 帧开始首轮选档，收到 `DecisionSelected` 后页面自动显示。指定 `?page=decisions&session=<归档编号>` 可直接回看本地历史，归档编号是 `Log/AdsMonitor/` 下的目录名。回放和实时会话各自显示独立数据。

在「事件与日志 → 客户端日志」搜索 `Tracking.LocalFiles`。新版 SDK 在初始化时记录本轮实际配置。旧版纯日志里缺少决策时的输入和候选库存，历史分卷按原会话单独保存。

| 观测证据 | 如何排查 |
| --- | --- |
| `Tracking.LocalFiles=False` | 核对实际安装的文件名。用 `.\Tool\AdsMonitor\install-aab.ps1 -LocalFiles` 安装已有观测包，并检查游戏初始化前是否显式关闭了开关 |
| `Tracking.LocalFiles=True` | MAX 就绪后等待首批写入。超时检查本次进程是否生成了 `AdsTracking/ads-*.jsonl`，以及 ADB 是否可读 |
| 客户端报告创建采集器或写入失败 | 点击「运行概览 → 本地明细」核对异常、可用空间和目录权限 |
| 旧版无开关记录 | 用上述安装命令明确选择观测包，再开新会话。保留自上次安装的目录和旧分卷只能说明之前有过明细 |

Ant 的 Android 插屏配置了 Base 和十档梯度。首次启动缺少同格式已结算价格时，`NoHistory` 会选择 Base。收到有效实收并正常关闭插屏后，下一轮可使用同格式末价进行预测。激励只配 Base，`NoPriceBands` 表示该格式跳过价格选档。预测 eCPM 为模型输出，参考 eCPM 为实际用于查档的价格，回退时可以只有参考价。

## 没接手机时复盘日志

点击「导入日志」，选择或拖入文件。可选填游戏包名作为标签。导入时无需安装 ADB。每批最多 128 个文件、24 MiB，支持 UTF-8 和带 BOM 的 UTF-16 文本。

| 手头的文件 | 可查看的内容 |
| --- | --- |
| SDK 的 `ads-*.jsonl` 分卷 | 选档、模型输入、两次库存快照、加载、展示、奖励和收益。按 `SessionId` 拆分运行，同一运行按 `EventId` 去重、按 `Sequence` 排序 |
| 同一次运行的 JSONL 和 `.log` / `.txt` | 额外显示客户端接收记录、初始化信息以及各点位与本地触发的差异 |
| 只有 Logcat 或 Unity 日志 | 按格式查看 MAX 加载、显隐、点击、奖励、收益及 AdsManager 反馈。加载与展示页按日志时间排列，只有 JSONL 可还原选档、库存和单次展示间的完整关联 |
| 观测台「导出报告 → 完整数据 · JSON」 | 用单个文件恢复包名、设备型号、版本、事件和日志。统计由导入端重新计算 |

多轮一起导入时优先按日志中的完整 SDK 关联键配对。缺少关联键时，可把对应文件命名为 `race.jsonl` 和 `race.log`，或每轮单独导入。无法判定归属的记录单独保留。多次运行可以从「历史会话」按包名、设备、版本、文件名或会话 ID 查找。

「逐条复盘」支持拖动、前进、回退、0.5 至 4 条/秒播放和跳到下一处异常。SDK 事件按采集顺序播放，客户端日志按记录顺序播放。上方累计值只统计到当前游标。点击「查看完整关联」可以对照该次运行前后的完整事件链。

## 怎么判断 SDK 是否正常

- 「运行概览」对照各格式的发单、成功、展示和结算数量。加载成功率只使用有明确结果的请求。全屏实收只累计有对应确认展示且收益 ID 唯一的有效 `RevenuePaid`。eCPM 使用已结算展示作分母，包含真实零价。待结算、缺少原展示、重复以及未归属收益单独提示。
- 「选档决策」的详情显示当时的预测输入和候选库存。只有实际采集到的字段才有值。档位 1 显示为 Base，其他档位沿用接入游戏的编号。当前选择看 `DecisionId`，实际库存来源看 `LoadDecisionId`。
- 「加载记录」按完整 `LoadId` 关联结果和渠道响应。「展示与收益」按 `ShowId` 查看拦截、展示、奖励和迟到收益。点击记录可查看错误码、原始事件与关联 ID。
- 例如首轮激励选档 `D1`、加载 `L2`，插屏选档 `D3`、加载 `L4`。`D`、`L`、`S`、`R` 分别代表决策、加载、展示和收益，共用本次运行的递增编号。`L4` 对应第 4 个业务标识，档位看「实际档」列。可按 `D3`、`L4` 等短编号精确搜索，详情保留带会话前缀的完整 ID。
- 「埋点核对」上表按[全屏广告的七个点位](../Analyzes/广告埋点对接.md)列出关联证据。点击点位可以回看时间、来源和关联键。「已配对」表示 ID 和次数都匹配，「次数一致」表示只有计数证据，「仅见回调」表示目前只有平台或 SDK 反馈。横杠表示该列缺少证据或不适用。
- 「相关回调」优先使用同一格式、同一阶段的 MAX Unity 回调，缺失时使用 AdsManager 反馈。例如激励已展示有一条显示回调，该次机会还可能有请求、提交和关闭等多条 `ls_ad_opportunity` 调用。两列次数分别展示。
- 「本地可触发」根据 AdsTracking 分卷中的事件计算。「客户端调用」读取 `[AdsManager]` 的明确 `event=...` 记录或设备已有的 `FA / Logging event (FE)`。相同调用同时出现在两端时优先使用 SDK 记录，缺少关联键时只核对次数。授权、初始化、日志轮转与自定义 `Tracking.Sink` 会影响可见范围。远程入库需在分析平台核实。

### 逐笔实收和累计达标

| 事件名 | 记录时机 | 核对位置 |
| --- | --- | --- |
| `ad_impression` | 每笔有效的广告实收，含真实零价。加载阶段的价格为估值 | 全屏按原库存核对，Banner 依已展示的素材单独查看 |
| `Ad_Impression_Revenue` | 启用 `AdsConfig.Revenue` 后，按笔记录全屏和 Banner 的补充收入 | Banner 与补充收益 |
| `Total_Ads_Revenue_001` | 上一项受理的正金额共用余额。Ant 默认达到 0.01 美元时提交整笔累计值并清零 | Banner 与补充收益 |

例如余额从零开始，激励 0.006 美元和 Banner 0.005 美元均获受理，标准事件和逐笔补充事件各出现两次，达标事件出现一次，金额 0.011 美元。收入汇总只使用标准实收。观测台只在看到明确记录时计入达标事件。

## 记录位置与排查

| 观测台提示 | 判断依据 |
| --- | --- |
| MAX 格式解析 | Android MAX 13.7.1 的 `MaxAdFormat.formatFromString` 会将 `REWARDED_INTER` 记为未知格式。最近日志合并连续的同类记录，点击可查看最后一条。完整日志、复盘和导出保留每条记录的原始时间与级别。插屏和激励加载结果以各自回调为准 |
| MAX 收益订阅 | `AppLovinCommunicator` 对 `max_revenue_events` 的重复订阅提示单独计数。Android MAX 13.7.1 对同一主题和订阅者复用已有记录。重复计收需另查同一展示的 `revenue_id`、`ad_unique_id` 及标准收益调用次数 |
| MAX 回传队列 | `PersistentPostbackQueueSaveTask` 提示 `Postbacks queue file does not exist.` 时，Android MAX 13.7.1 读取不到历史缓存 `persistent_postback_cache.json`，随后从空队列继续。首次启动、清数据后可能出现。单次缺失显示为说明，同一会话反复缺失时提示复核。空文件、写入失败等其他错误仍保留。点击检查项可定位原始 E 级记录。 |
| Vungle 自适应 Banner | `VungleMediationAdapter` 提示需要 Inline Placement ID 时，7.8.1.0 适配器将本次 Vungle 请求回退到固定尺寸。请核对 MAX 中该 Banner 对应的 Liftoff Monetize 网络映射，使用 Vungle 后台的 Inline 版位 ID。整个广告单元的加载结果以 MAX 回调为准。 |
| Banner 显隐 | `MaxUnityAdManager` 的 `Showing BANNER` 和 `Hiding BANNER` 更新状态条，点击可回到该行。启动或停止刷新、隐藏后的加载及收益回调保留最后一次明确的显隐状态 |
| Banner 收益 | 缺少视图和加载记录时，原生收益回调显示「已见收益回调」，Banner 的 `ad_impression` 客户端记录显示「已见实收记录」。迟到的收入保留原有隐藏或加载故障状态 |
| Banner 刷新 | `AutoRefreshOnShow` 默认开启，AdsManager 调用 MAX 启停自动刷新，刷新时间由 MAX 控制。加载耗时、预加载、隐藏和恢复都会影响成功回调间隔。网络故障后的 2、4、8 秒为有限重试等待时间 |
| Banner 网络错误 | 旧版 `NetworkError` 只表示一般网络异常。明确出现域名解析失败时标注 `reason=DNS`。可筛选 Banner 加载失败、网络重试、加载成功。成功后恢复已知显隐状态，缺少显隐记录时显示「已加载」 |
| Adjust 生产模式 | `PRODUCTION` 是正式环境提示。初始化结果与实际归因回调分别核对 |
| Firebase Analytics 已初始化 | Android 的 `FA` 已记录 `App measurement initialized`。事件投递仍按接收记录核对 |
| Firebase 已见客户端调用 | 缺少初始化、依赖检查及原生事件记录时，定位到 `UnityFirebaseReporter` 的首条调用完成日志。远程入库按分析平台核对 |

采集时会遮盖 MAX 初始化日志的 SDK Key。重开旧归档时，页面与导出也会对原行做脱敏。Unity 的 `[AppLovin MAX] Invoking event` 仅保留已识别的回调名、合法单元、耗时、错误分类及收益回调的数值。原始广告响应、奖励参数和创意字段不写入归档。

SDK 编辑器和 Unity Development Build 默认开启本地分卷。其他测试构建需要完整明细时，在调用 `AdsManager.Init(config)` 之前设置 `config.Tracking.LocalFiles = true;`。手机上的文件位于 `/sdcard/Android/data/<包名>/files/AdsTracking/`，SDK 默认保留最近三个 UTC 自然日，合计约 5 MiB。设备读取权限、旧系统的进程时长支持和 Logcat 缓冲区都会影响能回读的范围。

点击左下角的「打开日志目录」进入项目下的 `Log/AdsMonitor/`。每次归档写入 `events.jsonl`、`sdk.log`、`meta.json`、`summary.json` 和 `report.md`。要在另一台电脑回放，使用页面导出的完整 JSON。停止监控后可在启动窗口按 Ctrl+C 关闭本机服务。

找不到设备时可将 `ADB_PATH` 设为 `adb.exe` 的完整路径，或配置 `ANDROID_SDK_ROOT`、`ANDROID_HOME`、`PATH`。默认端口被其他进程占用时，在仓库根目录的 PowerShell 执行以下命令。

```powershell
.\Tool\AdsMonitor\start.ps1 -Port 18767
```

运行观测台的离线回归可在仓库根目录执行以下命令。

```powershell
.\TMP\EcpmEnv\Scripts\python.exe -B -X utf8 -W error -m unittest discover -s Test/AI.Test/AdsMonitor
.\Test\AI.Test\AdsMonitor\Test-InstallAab.ps1
```
