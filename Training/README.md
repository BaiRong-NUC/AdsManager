# Pixel Ants Colony · 训练样本与特征分析

[训练代码改造计划](../Docs/Analyzes/训练代码改造计划.md) · 已有实验、分阶段目录、文件迁移顺序与验收标准

## 环境和离线检查

在仓库根目录使用编辑器选定的 Python 3.14 环境。基础依赖为 [requirements.txt](requirements.txt)，完整分析依赖已包含基础依赖。以下命令使用 PowerShell，类型检查和测试共用当前 Python 解释器，Pyright 使用 `standard` 模式。

```powershell
python -m pip install -r Training/Analysis/requirements.txt
$python = (Get-Command python).Source
$sources = 'Training', 'Test/AI.Test/Training', 'Test/AI.Test/Tracking/test_decision_details.py'
& $python -W error -m compileall -q -f -x '[/\\]\.venv[/\\]' @sources
npx --yes pyright --pythonpath $python @sources
& $python -m ruff check @sources
& $python -W error -m unittest discover -s Training/Tests
& $python -W error -m unittest discover -s Test/AI.Test/Training
& $python -W error -m unittest discover -s Test/AI.Test/Tracking -p test_decision_details.py
```

历史价格样本按一次 Android 插屏或激励的有效美元展示生成。新版 SDK 的决策明细按 `DecisionId` 关联。[训练与推理特征对照](../Docs/Analyzes/PixelAntsColony-数据维度对齐.md) · [上报点位与本地数据](../Docs/Analyzes/广告埋点对接.md)

## 从历史展示准备训练样本

在仓库根目录运行 `python -m Training.Ecpm.Prepare --period 20261116-20261215 --run-id ecpm-v1`。第一次运行需要该批次的 `samples.parquet` 和 `manifest.json`。训练保留所有地区的插屏与激励，国家和格式作为类别输入，历史只取同安装同格式。首测的美国插屏范围和十档分界用于评估。[实验配置](Config/ecpm.yaml) · [地区词表](Config/countries.yaml)

`Outputs/Ecpm/<run_id>/Prepare/` 保存按时间排序的样本、按 `sample_id` 关联的 `splits.parquet` 和批次清单。先排除 `test_时间` 与 `test_安装` 的并集，再按 `时间`、`安装` 两列在开发集内部留出验证行。两组分别以同一时刻和同一安装为界。

运行 `python -m Training.Ecpm.Train --run-id ecpm-v1`。每个验证视角都评估两组特征、三个价格目标和两组超参数。`Train/` 按切分和候选保存 `model.cbm`，每种切分用一份 `predictions.parquet` 按样本键记录基线、还原后的各候选价格与回退来源。

运行 `python -m Training.Ecpm.Evaluate --run-id ecpm-v1` 比较候选，按美国插屏两种验证 MAE 的等权平均选型。运行 `python -m Training.Ecpm.Train --run-id ecpm-v1 --final` 在开发集重新拟合，再用 `python -m Training.Ecpm.Evaluate --run-id ecpm-v1 --test` 检查留出结果。报告保存在 `Reports/Ecpm/<run_id>/`。

有已结算历史时使用预测值，最新展示待结算、模型缺失或输出异常时回退到最近同格式实收价。无已结算历史时使用 Base，预测值留空。真实零价保留。历史展示表只能通过模拟用例验证待结算分支。[回退规则](Ecpm/Train/targets.py)

## 从 BigQuery 读取 SDK 决策

在 Firebase 项目中把 Google Analytics 关联到 BigQuery，确认所选导出包含七个广告点位。SDK 默认自动发送，设备上的统计 JSON 和调试 JSONL 留在本地。使用下方[环境与凭据](#单日运行)，在仓库根目录运行命令。

```powershell
# 默认只预估扫描量, 日期举例, 实际使用新版 SDK 的投放日期.
python -m Training.Dataset.Decisions --start 20261213 --end 20261214 --through 20261215

# 读取决策日与随访日, 按运行分批生成决策明细.
python -m Training.Dataset.Decisions --start 20261213 --end 20261214 --through 20261215 --run
```

- [入口](Dataset/Decisions/decisions.py) 使用 [dataset.yaml](Config/dataset.yaml) 的数据集、位置、平台、格式及 `max_gib`。省略日期时只取 `target_date`。`--start` 至 `--end` 为闭区间，`--through` 可向后延长以接收跨日回调，默认等于 `--end`。日期按 GA 属性日计算。
- [查询](Dataset/Decisions/decisions.sql) 默认读取项目的 `events_intraday_YYYYMMDD`。日导出用 `--source daily` 读取 `events_YYYYMMDD`。一次选一种表源。`--run` 才检查所需日表并执行带服务端计费上限的查询。缺表、超限或解码失败时保留上次有效文件。
- 查询在云端对 `stream_id + user_pseudo_id` 加批内随机盐生成 `user_key`，排除缺失安装键和可识别的测试安装。按安装与 SDK 运行分组，跨日取数在同一批完成。仅在同一批内使用 `user_key` 关联安装。
- 输出为 `Training/Data/Decisions/<intraday或daily>/<起始日>-<决策截止日>-<随访截止日>/decisions.parquet`。命令行显示决策总数、同键快照数、匹配率及缺失数。匹配率分母是已收到的正式决策，包含跳过推理的样本。按地区与格式核对见[点位文档](../Docs/Analyzes/广告埋点对接.md#渠道响应编码-v1)。

[关联逻辑](Dataset/Decisions/decision_details.py) 按完整键去重，同键业务内容冲突时报告错误。每个 `decision_id` 一行，保留没有快照、加载、展示或收益的决策。可用 `pyarrow.parquet.read_table` 读取嵌套字段。

| Parquet 字段 | 含义 |
| --- | --- |
| `user_key`、`decision_id`、`event_date`、`event_timestamp`、`app_version`、`geo_country` | 批内安装键、决策键、GA 日期及微秒时间、应用版本和平台观测地区 |
| `summary` | `ls_ad_decision` 的选档摘要，含实际输入地区 `decision_country`、广告格式、开始时间、目标和策略信息 |
| `snapshot` | 同键 `ls_ad_snapshot`。[解码器](Dataset/Decisions/decision_snapshot.py) 校验整数 `snapshot_version=1`、`through_sequence`、输入状态和紧凑字段。快照未到时整个字段为空 |
| `snapshot.features` | 按 [features.yaml](Config/features.yaml) 顺序恢复 19 项实际输入，国家和格式来自摘要，其余来自快照。状态 `ready` 或 `no_statistics` 才有输入，关闭统计时历史为空。真实零值保留 |
| `snapshot.inventory_before`、`snapshot.inventory_adopted`、`snapshot.recent_shows` | 预测前和采用时库存分开，近期三次确认展示保留待结算位置。仅预测前可见的值能用于当时的输入 |
| `loads[]` | 原发单决策下按 `ad_unique_id` 归并的 `request` 和可空的 `result`。每轮最多两笔梯度，Base 独立加载。常规退一档为 `LowerTier`，上探失败回原常规档为 `ProbeNormal` |
| `opportunities[]` | 展示决策下每个 `show_id` 一项。`stages` 按 `event_id` 去重排序，`failure` 是可选的展示失败，`inventory_load` 通过实际加载 ID 追溯，`load_decision_id` 保留原发单决策 |
| `opportunities[].revenues[]` | `ad_impression` 按 `revenue_id` 去重，仅保留有效美元实收。空数组代表窗口内未观察到可归属收入，实收为零则有一条 `value=0` 记录 |

上探实发需同时满足 `summary.is_probe=1` 和同决策的 `loads[].request.actual_tier=summary.probe_tier`。仅高档 H 的 `request_time_ms` 用于定位有效窗口。`ProbeNormal` 与 H 共用同一决策，N 确认展示并正常关闭后，后续快照来源码 `6` 解为 `ProbeNormal`，决策摘要的 `last_probe_result` 为 `NormalFallback`。`ProbeRecovery` 属于新一轮常规备货。

梯度在途时可先展示 Base，跨轮复用的 H 或 N 按 `inventory_load` 追溯。两份库存就绪且 Base 估值更高时记录 `fallback_reason=HigherBaseValue`，计算缺货率时单列。实收按实际展示机会和 `revenue_id` 归并一次。收益观察窗口、标签与模型训练见[任务 14–17](../Docs/Analyzes/插屏主动上探V1任务表.md)。以下命令用于历史单次展示的 `target_ecpm` 分析。

## 30 天对照

[分析报告与热力图](../Docs/Analyzes/PixelAntsColony-30天广告特征分析.md)。已有本地样本时只运行以下命令，无需查询 BigQuery。使用分析依赖、支持 CatBoost 的 NVIDIA GPU 及下文的 `$python` 环境。月度实验比较 8 组特征及 2 个对数目标模型，不做逐项删除重训。

```powershell
$period = '20261116-20261215'
& $python -m Training.Analysis.heatmap --day $period
& $python -m Training.Analysis.ablation --day $period --device GPU
& $python -m Training.Analysis.ablation --day 20261214 --reference --device GPU
& $python -m Training.Analysis.month_report --day $period --reference 20261214
```

`Reports/<起止日期>/Features/Charts/correlation_19.png` 显示 19 项输入和末行、末列的 `target_ecpm`。`correlation_with_ecpm.csv` 为 20×20 矩阵，`correlation.csv` 只含输入。变更模型参数后请使用新的缓存目录，避免复用旧预测。

仅在需要新一批样本时使用 `python -m Training.Dataset.Impressions month --end YYYYMMDD`，默认预估预热查询；加 `--run` 后分两步扫描前置 30 日和目标 30 日，每步均设扫描上限。已有历史任务用 `--history 历史任务号`，已有两步结果再加 `--resume 目标任务号`，可在匿名表有效期内恢复下载。查询与 Storage Read API 可能产生费用。

## 单日运行

在仓库根目录使用 Python 3.11–3.14。使用已有 Google ADC 或通过环境变量 `GOOGLE_APPLICATION_CREDENTIALS` 指定仓库外的授权文件。若查询项目与数据项目不同，用 `BIGQUERY_PROJECT` 指定获准创建查询任务的计费项目。不要把凭据写进配置或提交到 Git。

```powershell
python -m venv Training/.venv
$python = 'Training/.venv/Scripts/python.exe'
& $python -m pip install -r Training/requirements.txt
& $python -m unittest discover -s Training/Tests
& $python -m Training.Dataset.Impressions day
```

默认只检查日表清单与预估扫描量。修改 [dataset.yaml](Config/dataset.yaml) 可切换目标日。确认费用后执行 `& $python -m Training.Dataset.Impressions day --run`。每次执行是独立批次，同日重新运行会替换上次输出。网络中断时，在匿名结果有效期内使用 `--resume 任务编号`，不重复执行历史查询。只重新校验本地文件用 `& $python -m Training.Dataset.Impressions validate`。

## 文件与口径

- `Data/Samples/YYYYMMDD/samples.parquet` 与 `manifest.json`：全日样本及来源、字段、查询任务、SQL 摘要、计费字节。`Data/Preview/YYYYMMDD/samples_preview.csv` 是通过校验后抽取的预览，`Reports/YYYYMMDD/dataset_quality.md` 是质量报告。三者均忽略提交。
- 训练只取 [features.yaml](Config/features.yaml) 的 `fixed + game + ads` 19 项。`target_ecpm` 为本次 `ad_impression` 有效 USD 收益乘 1000。`platform`、`traffic_source`、标识、版本和时间等不入模。类别缺失和占位符在训练编码前统一处理，未知价格不补零。
- 五段 SQL 组合成一次只读查询。按 `stream_id + user_pseudo_id` 区分安装，按格式计算广告历史。原始安装标识不下载，随机盐每次不同，**不能按 user_key 跨批拼接**。多日训练必须在同一批处理、统一匿名键与历史窗口，不要逐日重复扫描。
- 排除窗口内出现 `ls_test_device` 或展示参数名含 `test`、`debug` 或等于 `_dbg` 的安装。按安装、微秒、批次、批内序号、格式、单元及价格近似去重，不等同于按平台收益 ID 对账。无有效价格的展示可计展示数，不提供标签。
- `T` 取目标展示的 `event_timestamp`，序列只使用严格早于 T 的记录。最近七个属性日按参与时长为正或关卡开始、结束计活跃。今日同一对局有效终值按时间更新，`play_time` 暂按毫秒，时长向下取整到秒。会话开始只在最近七个属性日内查找，找不到留空。
- 目标日之前回溯 30 天，`history_ad_count` 不是终身计数。`history_truncated` 按首次触达是否早于起始日 UTC 零点或未知作风险提示，不保证数据完整。GA4 属性日、GA 会话、历史展示时刻与 SDK 的 UTC 日、运行周期、实际决策时刻并不等价。此批仅用于核对与离线实验。

## 本地特征分析

已在 Python 3.14 上验证。直接使用同一份 Parquet，替换样本后请按顺序重跑全部命令。各脚本接受 `--day YYYYMMDD`，默认 `20261214`。

```powershell
& $python -m pip install -r Training/Analysis/requirements.txt
& $python -m unittest discover -s Training/Tests
& $python -m Training.Analysis.profile_features
& $python -m Training.Analysis.ablation
& $python -m Training.Analysis.sensitivity
& $python -m Training.Analysis.report
```

查看 `Reports/YYYYMMDD/Features/feature_analysis.md`。`quality.csv` 和 `distribution.csv` 给出全日描述统计，`importance.csv` 给出两组验证抽样的模型解释。`comparison.csv` 对比四条基线、八组特征和逐项删除结果，`segments.csv` 按历史、地区、格式和价格分组列出 MAE。`sensitivity.csv` 额外比较随机种子和对数目标。预测矩阵只在本地用于复核，不导出模型。
