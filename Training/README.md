# Pixel Ants Colony · 训练样本与特征分析

每条样本代表一次 Android 插屏或激励的有效美元展示。样本生成与离线特征实验分开运行，均不修改游戏、SDK 或 BigQuery 源表。字段对应 [Word 特征表](../Docs/Analyzes/PixelAntsColony-训练特征值.docx) 和 [SDK 输入](../Docs/Layers/Decision.md)。

## SDK 决策明细与广告点位

[decision_details.py](Dataset/decision_details.py) 读取 SDK 本地分卷或授权训练接收器导出的首版 JSONL。每行 `SchemaVersion` 必须为整数 `1`。`DecisionSelected` 的 `Data` 必须包含 `PredictionInput` 和 `Adopted` 两个键，未采样时值为 `null`。版本或结构不匹配时，读取器报告对应文件和行号。

把已展开的广告点位放在 `points.jsonl`，每行一个 JSON 对象，保留 `decision_id`、`load_decision_id`、`ad_format` 和所需的原始参数。以下示例从仓库根目录读取 `Training/Data/Details` 中的文件。

```python
import json
from pathlib import Path
from Training.Dataset.decision_details import decision_index, link_points, read_events

# 按完整 EventId 去重, 只使用正式采用事件建立两个时点的索引.
folder = Path('Training/Data/Details')
decisions = decision_index(read_events(sorted(folder.glob('ads-*.jsonl'))))

# 按两个决策 ID 分别关联, 未采到明细的点位仍计入总行数.
with (folder / 'points.jsonl').open(encoding='utf-8-sig') as stream:
    points = (json.loads(line) for line in stream if line.strip())
    total = 0
    matched = 0
    for row in link_points(points, decisions):
        total += 1
        matched += row['decision_detail'] is not None
    print(total, matched)
```

| 字段 | 训练端含义 |
| --- | --- |
| `decision_detail`、`load_detail` | 当前决策和库存发单决策。ID 未采集或明细缺失时返回 `None`，跨轮时两份可以不同 |
| `features` | 取 `Data.PredictionInput.ModelInput` 的 19 项输入，名称和顺序与 [features.yaml](Config/features.yaml) 一致。缺历史价格为空，真实 0 保留，跳过推理或未采集预测前快照时整组为 `None` |
| `prediction_input`、`adopted` | 分别读取 `Data.PredictionInput` 和 `Data.Adopted`。两次观察各有自己的 `ThroughSequence`，采用时的库存可能已变化 |
| `summary` | 决策摘要。客户端地区为 `DecisionCountry`，平台导出的 `geo.country` 另存为点位的 `geo_country` |

`read_events` 对相同 `EventId`、内容一致的重传只保留第一条。遇到残行或同键冲突时报告文件和行号。`decision_index` 校验决策唯一性、截止序号、特征字段和广告格式。`link_points` 保留传入点位的粒度，按机会汇总时另用 `show_id`，收入按 `revenue_id` 去重。[采集协议和时序](../Docs/Analyzes/广告埋点对接.md)

## 30 天对照

[分析报告与热力图](../Docs/Analyzes/PixelAntsColony-30天广告特征分析.md)。已有本地样本时只运行以下命令，无需查询 BigQuery。使用分析依赖、支持 CatBoost 的 NVIDIA GPU 及下文的 `$python` 环境。月度实验比较 8 组特征及 2 个对数目标模型，不做逐项删除重训。

```powershell
$period = '20261116-20261215'
& $python Training/Analysis/heatmap.py --day $period
& $python Training/Analysis/run.py --day $period --device GPU
& $python -c "import sys; sys.path.insert(0,'Training/Analysis'); from run import load,experiment; data,folder=load('20261214'); dest=folder/'GPU'; dest.mkdir(exist_ok=True); experiment(data,dest,True,'GPU')"
& $python Training/Analysis/month_report.py --day $period --reference 20261214
```

`Reports/<起止日期>/Features/Charts/correlation_19.png` 显示 19 项输入和末行、末列的 `target_ecpm`。`correlation_with_ecpm.csv` 为 20×20 矩阵，`correlation.csv` 只含输入。变更模型参数后请使用新的缓存目录，避免复用旧预测。

仅在需要新一批样本时使用 `Training/Dataset/month.py --end YYYYMMDD`，默认预估预热查询；加 `--run` 后分两步扫描前置 30 日和目标 30 日，每步均设扫描上限。已有历史任务用 `--history 历史任务号`，已有两步结果再加 `--resume 目标任务号`，可在匿名表有效期内恢复下载。查询与 Storage Read API 可能产生费用。

## 单日运行

在仓库根目录使用 Python 3.11–3.14。使用已有 Google ADC 或通过环境变量 `GOOGLE_APPLICATION_CREDENTIALS` 指定仓库外的授权文件。若查询项目与数据项目不同，用 `BIGQUERY_PROJECT` 指定获准创建查询任务的计费项目。不要把凭据写进配置或提交到 Git。

```powershell
python -m venv Training/.venv
$python = 'Training/.venv/Scripts/python.exe'
& $python -m pip install -r Training/requirements.txt
& $python -m unittest discover -s Training/Tests
& $python Training/Dataset/generate.py
```

默认只检查日表清单与预估扫描量。修改 [dataset.yaml](Config/dataset.yaml) 可切换目标日。确认费用后执行 `& $python Training/Dataset/generate.py --run`。每次执行是独立批次，同日重新运行会替换上次输出。网络中断时，在匿名结果有效期内使用 `--resume 任务编号`，不重复执行历史查询。只重新校验本地文件用 `& $python Training/Dataset/validate.py`。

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
& $python Training/Analysis/profile_features.py
& $python Training/Analysis/run.py
& $python Training/Analysis/sensitivity.py
& $python Training/Analysis/report.py
```

查看 `Reports/YYYYMMDD/Features/feature_analysis.md`。`quality.csv` 和 `distribution.csv` 给出全日描述统计，`importance.csv` 给出两组验证抽样的模型解释。`comparison.csv` 对比四条基线、八组特征和逐项删除结果，`segments.csv` 按历史、地区、格式和价格分组列出 MAE。`sensitivity.csv` 额外比较随机种子和对数目标。预测矩阵只在本地用于复核，不导出模型。
