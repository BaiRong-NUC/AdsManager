# eCPM 模型训练指南

**目标是预测用户下一次同格式广告展示能收到的美元 eCPM。** 一次展示实收 0.007 美元，对应标签 `target_ecpm = 7`。如果模型也预测 7，美国插屏会命中 `[6.856, 10.1298)`，常规档为 P15。主动上探、失败退档和 Base 兜底由 SDK 决策层处理。[SDK 任务表](../Docs/Analyzes/插屏主动上探V1任务表.md) · [目录与代码职责](../Docs/Analyzes/训练代码改造计划.md)

```mermaid
flowchart TD
    A[历史展示与实收] -->|清洗与时间校验| B[19 项候选输入和实际 eCPM]
    B -->|按时间与安装预留| C[测试集]
    B -->|排除两组测试样本| D[开发集]
    D -->|内部切分| E[训练集]
    D -->|内部切分| F[验证集]
    E -->|特征组合和超参数| G[训练候选模型]
    G -->|预测价格| H[比较误差和档位]
    F -->|验证标签| H
    H -->|调整特征和参数| G
    H -->|锁定方案| I[重新拟合一个模型]
    D -->|训练和验证样本| I
    I -->|最终模型| J[测试与基线对比]
    C -->|仅用于最终评估| J
    J -->|核对模型摘要| K[导出 model.bytes 并反读]
    K -->|随 SDK 安装| L[初始化绑定 AdTierModel]
    L -->|按同格式历史推理| M[插屏与激励独立查档]
```

## 开始前

在仓库根目录打开 PowerShell，选用与编辑器相同的 Python 3.14 环境。已有本机环境可直接设置 `$python = 'TMP/EcpmEnv/Scripts/python.exe'`。新环境按下面的命令创建，完整依赖包含取数、训练、分析和检查工具。

```powershell
python -m venv Training/.venv
$python = 'Training/.venv/Scripts/python.exe'
& $python -m pip install -r Training/Analysis/requirements.txt
```

本文按本机已有的 30 天样本讲解。第 1–8 步使用本地数据。示例编号 `ecpm-demo` 用于新实验，已完成的 `ecpm-v1` 结果见[本次结果](#本次结果)。同一次实验的各步骤使用相同编号。下文 `Data/`、`Outputs/`、`Reports/` 均以 `Training/` 为根目录，本机样本、报告和模型由 Git 忽略。

```powershell
$period = '20261116-20261215'
$run = 'ecpm-demo'
```

## 1. 数据处理

每行表示一笔已结算展示。输入取该展示之前的历史，标签是该次实收乘以 1000。按安装、广告格式分别计算历史，同一微秒内的多次展示共享此前的历史。插屏和激励可以合并训练，两个格式的价格序列独立。

```powershell
& $python -m Training.Dataset.Impressions validate --period $period
```

输入为 `Training/Data/Samples/<period>/` 中的 `samples.parquet` 和 `manifest.json`。校验字段、重复键、日期、跨日计数、上一笔价格和滚动窗口。查看 `Training/Reports/<period>/dataset_quality.md`。首次取数见[云端取数配置](#云端取数配置)。

本批共 3,782,991 条，20,073 个安装，含 1,937,543 条插屏和 1,845,448 条激励。历史表用展示时间近似预加载决策时间。首测后用 `ls_ad_snapshot` 核对实际可见输入。[校验实现](Dataset/Impressions/validate.py)

## 2. 特征筛选

先根据 SDK 在预测时能提供的信息确定候选范围。19 项包括固定字段 5 项、游戏序列 4 项、同格式广告历史 10 项。安装键、版本、时间、渠道和实际标签只用于关联与核对。[特征定义](Config/features.yaml) · [SDK 字段对照](../Docs/Analyzes/PixelAntsColony-数据维度对齐.md)

**全地区共同训练一个模型。** `country` 与 `ad_format` 是类别输入。美国、`USA`、`United States` 统一为 `US`，未知地区记作 `UNKNOWN`。在首测阶段，`evaluation` 指定美国 Android 插屏，用于选型与分档评估。其他地区和激励仍参与拟合。[地区词表](Config/countries.yaml)

| 特征组合 | 输入 | 比较目的 |
| --- | --- | --- |
| `compact`，5 项 | 国家、广告格式、最近实收价、近 3 次均价、已结算笔数 | 检验短期价格历史的预测能力 |
| `history`，9 项 | 在上述基础上增加倒数第 2、3 次实收价、近 10 次均价及总体标准差 | 检验连续降价和波动信息能否改善预测 |

两组均保留真实零价。历史不足时，缺少的前序价格留空。会话和当天计数等字段在历史表与 SDK 之间存在时点差异，首版先使用结算历史。特征取舍在第 5 步用内部验证集确定。[历史分布、热力图与消融](#历史特征分析)可用于理解 19 项输入。

## 3. 划分训练集、验证集和测试集

```powershell
& $python -m Training.Ecpm.Prepare --period $period --run-id $run
```

`Prepare` 在完整批次上先锁定两组测试行，排除其并集后剩下 **2,453,869 条开发样本**。再分别从开发集内划分训练和验证。每一行的归属保存在 `Outputs/Ecpm/<run_id>/Prepare/splits.parquet`，通过 `sample_id` 与同目录的样本关联。[切分代码](Ecpm/Prepare/splits.py)

| 验证视角 | 它回答的问题 | 训练集 | 验证集 | 测试集 |
| --- | --- | ---: | ---: | ---: |
| 时间 | 用较早数据预测后面的展示，表现怎样 | 1,963,095 | 490,774 | 756,599 |
| 安装 | 遇到训练时未见过的安装，表现怎样 | 1,968,776 | 485,093 | 725,442 |

时间切分留出末尾约 20% 的展示，边界相同的时间戳整体划入后一组。安装切分用固定种子留出约 20% 的安装，同一安装整体归组。新安装可以使用它自己预测前已经发生的同格式历史。

两组测试有交集，行数不能直接相加。`test_时间` 或 `test_安装` 为真时，该行退出全部拟合和调参。在剩余行上，`时间`、`安装` 分别标记对应的内部验证集。表中包含无历史行，实际拟合需要已结算末价。

## 4. 训练基线和候选模型

```powershell
& $python -m Training.Ecpm.Train --run-id $run
```

先算三条个人价格基线，分别取上次价、近 3 次均价和近 10 次均价。再让 CatBoost 在相同样本上学习三个目标。以最近实收价为 10、下一次实收价为 7 举例。

| 目标 | 训练标签 | 输出还原 |
| --- | --- | --- |
| `direct` 直接价格 | `7` | 原始预测值 |
| `log` 对数价格 | `log1p(7)` | `expm1(预测值)` |
| `delta` 价格变化量 | `7 - 10 = -3` | 上次价加预测变化量，例如 `10 + (-3) = 7` |

变化量可以为负。还原后的有效 eCPM 下限为零。无已结算价时使用 Base，预测为空。已有历史且最新收益待结算、模型缺失或预测异常时，回退到最近同格式已结算价格。[目标和回退](Ecpm/Train/targets.py)

每种切分训练 `2 组特征 × 3 个目标 × 2 组超参数 = 12` 个候选，合计 24 次拟合。每个候选保存在 `Train/<切分>/<候选>/model.cbm`，反读后将各列价格和 Base 回退标记写到 `Train/<切分>/predictions.parquet`。[拟合实现](Ecpm/Train/fit.py)

## 5. 模型评估和选型

```powershell
& $python -m Training.Ecpm.Evaluate --run-id $run
```

查看 `Reports/Ecpm/<run_id>/validation.csv`。仅在有已结算历史的相同行上比较价格。先看美国插屏 `priced` 组的两种验证 MAE，等权平均最小的候选入选，同分优先高估至少两档比例较低的方案。`Evaluate/selection.json` 保存入选目标、特征顺序和训练参数。

| 报告字段 | 读法 |
| --- | --- |
| `mae`、`rmse` | 平均绝对误差与均方根误差，单位为美元 eCPM。后者对大误差更敏感 |
| `bias` | 预测总和除以实收价格总和再减一。正值表示整体偏高 |
| `hit`、`over`、`over_two` | 按美国插屏十档计算命中率、偏高率、高估至少两档的比例，等于边界时进入高档 |
| `delta`、`low`、`high` | 相对上次价的 MAE 差及按安装重采样 1,000 次的 95% 区间。负差值表示误差下降 |
| `segment` | `global` 为全地区有历史样本，`priced` 为首测组有历史样本，`cold` 为首测组无历史，`few` 为 1–3 笔历史，`decline` 为近三笔严格下降且累计跌幅至少 20%、末价大于零 |

`cold` 单列 Base 次数。连跌组只按历史价格识别，实际 30 分钟窗口、库存、频控和收益到账时点由首测事件核对。[价格指标](Ecpm/Evaluate/metrics.py) · [档位指标](Ecpm/Evaluate/tiers.py)

## 6. 超参数调整

[实验配置](Config/ecpm.yaml) 的 `feature_sets` 定义输入组合，`fit` 定义公共训练参数，`trials` 定义每次比较的树深和学习率。当前固定 120 轮、MAE 损失、随机种子 `20261214`，分别比较深度 6、学习率 0.07 和深度 4、学习率 0.05。

第 4 步已跑完这些参数组合，第 5 步已选出结果。继续调参时修改配置，换一个 `$run`，保留相同批次和切分种子，重跑第 3–5 步。只调整评价指标时可直接重跑第 5 步。用验证结果做决定，确定方案后再打开测试集。

## 7. 重拟合与最终测试

```powershell
& $python -m Training.Ecpm.Train --run-id $run --final
& $python -m Training.Ecpm.Evaluate --run-id $run --test
```

合并开发集里的训练和验证样本，用固定方案重新训练一个模型，保存在 `Train/Final/model.cbm`。两组测试均使用这一个模型和相同的个人价格基线。查看 `Reports/Ecpm/<run_id>/test.csv`。测试结果用于最终报告，若据此重新选型，应另取后续批次做新的独立验证。

## 8. 导出和反读验证

```powershell
& $python -m Training.Ecpm.Export --run-id $run
```

交付目录是 `Outputs/Ecpm/<run_id>/Export/`。**Unity 运行时只需模型文件 `model.bytes`**。Unity 将 `.bytes` 导入为 `TextAsset`，C# 通过 `TextAsset.bytes` 取得字节，再用 `GZipStream` 解压并用 `BinaryReader` 读取。模型只需在初始化时解析一次。[Unity 二进制资源说明](https://docs.unity3d.com/6000.0/Documentation/Manual/class-TextAsset.html#binary-data)

| 文件 | 内容与用途 |
| --- | --- |
| `model.bytes` | GZip 压缩的小端二进制模型。包含版本、特征顺序、目标类型、缩放、偏置、分裂条件和叶值 |
| `manifest.json` | 供开发者核对文件大小、SHA-256、适用范围、缺失规则、反变换和验证结果 |
| `examples.json` | 供 SDK 回归测试使用的输入、预期价格、档位边界和回退示例 |

导出器从磁盘重新读取二进制模型并独立遍历树，要求与原 CatBoost 模型的最大绝对价差不超过 `1e-8`，参考档位完全一致。通过后按[更新内置模型](../SDK/README.md#更新内置模型)将选定版本纳入 SDK 并更新同批测试样本。[打包](Ecpm/Export/package.py) · [二进制读写](Ecpm/Export/binary.py) · [预测对照](Ecpm/Export/parity.py)

<details>
<summary>二进制格式 v1 与 C# 读取顺序</summary>

所有整数和浮点数按小端存储。文本字段先读 `Byte` 得到 UTF-8 字节数，再按长度读取并解码。

1. 文件头按顺序读取 4 字节 `ECPM`、格式版本 `Byte`、特征数 `Byte`、树数 `UInt32`、缩放 `Double`、偏置 `Double`。
2. 依次读取模型版本、目标类型及各输入名称。目标为 `direct`、`log` 或 `delta`，价格还原见第 4 步。
3. 每棵树先读深度 `Byte`。每层读取从 0 起算的特征下标 `Byte` 和判断方式 `Byte`。方式 0、1 后接 `Single` 阈值，输入转换为单精度后严格大于阈值走右侧，缺失时分别走左、右。方式 2 后接类别文本，完全相等走右侧。
4. 每棵树最后读取 `2^深度` 个 `Double` 叶值。走右侧将对应位置 1，第一层对应最低位。按树顺序用双精度累加命中的叶值，乘以缩放后加偏置，再按目标类型还原价格。

</details>

## 本次结果

本机 `ecpm-v1` 在两组内部验证上都选中 `delta_history_standard`，使用 9 项输入、深度 6、学习率 0.07。最终用 2,436,795 条有历史的开发样本重拟合。国家参与了 23 个树分裂条件。以下是美国 Android 插屏的离线测试。原始记录见本机 `Reports/Ecpm/ecpm-v1/validation.csv` 和 `test.csv`，模型包位于 `Outputs/Ecpm/ecpm-v1/Export/`。

| 测试视角 | 有历史 / Base | 上次价 MAE → 模型 MAE | 上次价命中 → 模型命中 | 模型总额偏差 | 模型偏高 / 高估至少两档 |
| --- | ---: | ---: | ---: | ---: | ---: |
| 时间 | 17,356 / 155 | 7.247 → 7.071 | 66.41% → 66.93% | −1.65% | 16.39% / 2.43% |
| 安装 | 15,327 / 163 | 6.414 → 6.203 | 63.33% → 64.02% | −0.61% | 17.70% / 2.90% |

连跌组的时间测试 MAE 从 6.332 降到 6.303，安装测试从 6.581 变为 6.587。该组的改善有限。历史批次此前已用于特征探索，本轮在同一批次内隔离测试。要判断上探是否改善填充率和实际收益，需要首测的请求、展示机会和结算数据。

`ecpm-v1` 的 120 棵树导出后为 34,376 字节，比原 JSON 的 283,413 字节减少 87.9%。Python 反读最大绝对价差为 0。Unity 6000.6.11f1 编辑器已从 SDK 包内加载模型，并运行正式特征映射、模型委托与查档代码。对照 2,259 条插屏和 2,275 条激励，最大价差为 `8.88 × 10⁻¹⁶`。4,534 条都用美国插屏分界作为算术对照，档位全部一致。游戏运行时使用各格式自己的分界。

`Test/AI.Test/Decision/EcpmExamples.json` 的 `prices` 由导出器写入 `[0.0, 7.0, *edges]`。Python 将整组价格和档位与 `Config/ecpm.yaml` 核对，C# 用同一文件检查九个分界和实际查档。Unity 独立验收再核对 Ant 的 Android 插屏单元顺序及分界。配置变更时同步更新交付样本与离线夹具。[导出逻辑](Ecpm/Export/parity.py) · [跨端样本](../Test/AI.Test/Decision/EcpmExamples.json) · [宿主核对](../Test/AI.Test/Unity/AntHostCheck.cs)
[SDK 回归和测量](../Docs/Layers/Decision.md#模型验证与开销)

## 历史特征分析

`Analysis/` 用于复核已有实验。下列命令使用全批次描述统计和历史报告的两套切分。正式选型只读当前 `run_id` 的内部验证预测。单日批次与月度日期重叠，分别运行。

```powershell
# 单日特征分布、逐项删除、随机种子敏感性及报告.
& $python -m Training.Analysis.profile_features --day 20261214
& $python -m Training.Analysis.ablation --day 20261214
& $python -m Training.Analysis.sensitivity --day 20261214
& $python -m Training.Analysis.report --day 20261214

# 月度热力图、八组特征和两个对数目标. 原报告使用 GPU, 也可把三个设备参数均改为 CPU.
& $python -m Training.Analysis.heatmap --day $period
& $python -m Training.Analysis.ablation --day $period --device GPU
& $python -m Training.Analysis.ablation --day 20261214 --reference --device GPU
& $python -m Training.Analysis.month_report --day $period --reference 20261214 --device GPU
```

输出位于 `Reports/<日期或批次>/Features/`。`quality.csv` 和 `distribution.csv` 用于核对分布，`Charts/correlation_19.png` 展示输入与标签关联，`comparison.csv` 和 `segments.csv` 比较模型及分组误差，`importance.csv` 记录 SHAP 和置换贡献。单日总结为 `feature_analysis.md`。[历史分析报告](../Docs/Analyzes/PixelAntsColony-30天广告特征分析.md)

## 云端取数配置

已有本地样本可跳过本节。使用 Google ADC 或 `GOOGLE_APPLICATION_CREDENTIALS` 指向仓库外的授权文件。`BIGQUERY_PROJECT` 可单独指定计费项目。数据集、格式、目标日期和每步扫描上限在 [dataset.yaml](Config/dataset.yaml)。默认查询日表清单并预估扫描量，`--run` 执行查询与下载，可能产生费用。

```powershell
# 单日预检与本月批次预检. 分别加 --run 才会生成样本.
& $python -m Training.Dataset.Impressions day
& $python -m Training.Dataset.Impressions month --end 20261215
```

月度分前 30 天预热与后 30 天目标展示两步，同批复用匿名盐。单日中断用 `--resume 任务号`。月度恢复用 `--history 预热任务号`，已有第二步结果时加 `--resume 目标任务号`。恢复会核对任务类型、SQL 与参数。相同日期重新取数会更新本地文件。

### 原始样本口径

- `Data/Samples/YYYYMMDD/samples.parquet` 与 `manifest.json`：全日样本及来源、字段、查询任务、SQL 摘要、计费字节。`Data/Preview/YYYYMMDD/samples_preview.csv` 是通过校验后抽取的预览，`Reports/YYYYMMDD/dataset_quality.md` 是质量报告。三者均忽略提交。
- 原始样本提供 [features.yaml](Config/features.yaml) 的 `fixed + game + ads` 19 项。`target_ecpm` 为本次 `ad_impression` 有效 USD 收益乘 1000。`platform`、`traffic_source`、标识、版本和时间等不入模。类别缺失和占位符在训练编码前统一处理，未知价格不补零。
- 五段 SQL 组合成一次只读查询。按 `stream_id + user_pseudo_id` 区分安装，按格式计算广告历史。原始安装标识不下载，随机盐每次不同，**不能按 user_key 跨批拼接**。多日训练必须在同一批处理、统一匿名键与历史窗口，不要逐日重复扫描。
- 排除窗口内出现 `ls_test_device` 或展示参数名含 `test`、`debug` 或等于 `_dbg` 的安装。按安装、微秒、批次、批内序号、格式、单元及价格近似去重，不等同于按平台收益 ID 对账。无有效价格的展示可计展示数，不提供标签。
- `T` 取目标展示的 `event_timestamp`，序列只使用严格早于 T 的记录。最近七个属性日按参与时长为正或关卡开始、结束计活跃。今日同一对局有效终值按时间更新，`play_time` 暂按毫秒，时长向下取整到秒。会话开始只在最近七个属性日内查找，找不到留空。
- 目标日之前回溯 30 天，`history_ad_count` 不是终身计数。`history_truncated` 按首次触达是否早于起始日 UTC 零点或未知作风险提示，不保证数据完整。GA4 属性日、GA 会话、历史展示时刻与 SDK 的 UTC 日、运行周期、实际决策时刻并不等价。此批仅用于核对与离线实验。

## 从 BigQuery 读取 SDK 决策

在 Firebase 项目中把 Google Analytics 关联到 BigQuery，确认所选导出包含七个广告点位。SDK 默认自动发送，设备上的统计 JSON 和调试 JSONL 留在本地。使用[云端取数配置](#云端取数配置)，在仓库根目录执行。

```powershell
# 默认只预估扫描量, 日期举例, 实际使用新版 SDK 的投放日期.
& $python -m Training.Dataset.Decisions --start 20261213 --end 20261214 --through 20261215

# 读取决策日与随访日, 按运行分批生成决策明细.
& $python -m Training.Dataset.Decisions --start 20261213 --end 20261214 --through 20261215 --run
```

- [入口](Dataset/Decisions/decisions.py) 使用 [dataset.yaml](Config/dataset.yaml) 的数据集、位置、平台、格式及 `max_gib`。省略日期时只取 `target_date`。`--start` 至 `--end` 为闭区间，`--through` 可向后延长以接收跨日回调，默认等于 `--end`。日期按 GA 属性日计算。
- [查询](Dataset/Decisions/decisions.sql) 默认读取项目的 `events_intraday_YYYYMMDD`。日导出用 `--source daily` 读取 `events_YYYYMMDD`。一次选一种表源。`--run` 才检查所需日表并执行带服务端计费上限的查询。缺表、超限或解码失败时保留上次有效文件。
- 查询在云端对 `stream_id + user_pseudo_id` 加批内随机盐生成 `user_key`，排除缺失安装键和可识别的测试安装。按安装与 SDK 运行分组，跨日取数在同一批完成。仅在同一批内使用 `user_key` 关联安装。
- 输出为 `Training/Data/Decisions/<intraday或daily>/<起始日>-<决策截止日>-<随访截止日>/decisions.parquet`。命令行显示决策总数、同键快照数、匹配率及缺失数。匹配率分母是已收到的正式决策，包含跳过推理的样本。按地区与格式核对见[点位文档](../Docs/Analyzes/广告埋点对接.md#渠道响应编码-v1)。

[关联逻辑](Dataset/Decisions/decision_details.py) 按完整键去重，同键业务内容冲突时报告错误。每个 `decision_id` 一行，保留没有快照、加载、展示或收益的决策。可用 `pyarrow.parquet.read_table` 读取嵌套字段。

| Parquet 字段 | 含义 |
| --- | --- |
| `user_key`、`decision_id`、`event_date`、`event_timestamp`、`app_version`、`geo_country` | 批内安装键、决策键、GA 日期及微秒时间、应用版本和平台观测地区 |
| `summary` | `ls_ad_decision` 的选档摘要，含实际输入地区、格式、时间、目标及策略。上探时 `reference_ecpm` 为预测价 P，`ecpm_lag_1` 为最新确认展示的实收 C，`probe_ecpm` 为判定价 S |
| `snapshot` | 同键 `ls_ad_snapshot`。[解码器](Dataset/Decisions/decision_snapshot.py) 校验整数 `snapshot_version=1`、`through_sequence`、输入状态和紧凑字段。快照未到时整个字段为空 |
| `snapshot.features` | 按 [features.yaml](Config/features.yaml) 顺序恢复 19 项实际输入，国家和格式来自摘要，其余来自快照。状态 `ready` 或 `no_statistics` 才有输入，关闭统计时历史为空。真实零值保留 |
| `snapshot.inventory_before`、`snapshot.inventory_adopted`、`snapshot.recent_shows` | 预测前和采用时库存分开，近期三次确认展示保留待结算位置。仅预测前可见的值能用于当时的输入 |
| `loads[]` | 原发单决策下按 `ad_unique_id` 归并的 `request` 和可空的 `result`。每轮最多两笔梯度，Base 独立加载。常规退一档为 `LowerTier`，上探失败回原常规档为 `ProbeNormal` |
| `opportunities[]` | 展示决策下每个 `show_id` 一项。`stages` 按 `event_id` 去重排序，`failure` 是可选的展示失败，`inventory_load` 通过实际加载 ID 追溯，`load_decision_id` 保留原发单决策 |
| `opportunities[].revenues[]` | `ad_impression` 按 `revenue_id` 去重，仅保留有效美元实收。空数组代表窗口内未观察到可归属收入，实收为零则有一条 `value=0` 记录 |

**先按预测 P 冻结 N，再用实收 C 算 S。** 例如 `P=6`、`C=5.6`，则 `N=P5`、`S=7`、`H=P15`。上探与失败后退回 N 的 `loads[].request.predicted_value` 均为 6。如果 `P=7`，则 `H=N=P15`，只按常规备货。最新展示待结算时 `summary.ecpm_lag_1` 为空，快照同名字段仍可能是更早的已结算价；常规末价回退只填 `reference_ecpm`，请求预测价为空。

上探实发需同时满足 `summary.is_probe=1` 和同决策的 `loads[].request.actual_tier=summary.probe_tier`。仅高档 H 的 `request_time_ms` 用于定位有效窗口。`ProbeNormal` 与 H 共用同一决策，N 确认展示并正常关闭后，后续快照来源码 `6` 解为 `ProbeNormal`，决策摘要的 `last_probe_result` 为 `NormalFallback`。`ProbeRecovery` 属于新一轮常规备货。

梯度在途时可先展示 Base，跨轮复用的 H 或 N 按 `inventory_load` 追溯。两份库存就绪且 Base 估值更高时记录 `fallback_reason=HigherBaseValue`，计算缺货率时单列。实收按实际展示机会和 `revenue_id` 归并一次。收益观察窗口、标签与模型训练见[任务 14–17](../Docs/Analyzes/插屏主动上探V1任务表.md)。

## 从 SDK 公开入口离线反读

安装 .NET 10 SDK 和上文的 Python 依赖。在仓库根目录执行下列命令，测试会自动构建并运行[双格式回放](../Test/AI.Test/Unity/AdSdkEventsTest.cs)，测试结束时清理临时文件。

```powershell
& $python -W error -m unittest discover -s Test/AI.Test/Tracking -p test_decision_details.py -k test_sdk_replay
```

```mermaid
flowchart LR
    Init[AdsManager.Init 与内置 model.bytes] -->|公开预加载与展示入口| SDK[插屏和激励]
    Local[本地模拟平台] -.加载、展示、奖励与收入回调.-> SDK
    SDK -->|实际映射的七个点位| Sink[FirebaseEventSink 本地接收器]
    Sink -->|核对唯一键和 SQL 字段| Replay[模拟 GA4 参数与 BigQuery 结果]
    Replay -->|逆序再重复投递| Join[按正式决策归并]
    Join -->|download| File[临时 Parquet]
    File -->|反读明细| Verify[逐键核对快照、库存、机会与实收]
    Sink -->|原始参数| Verify
```

[回归用例](../Test/AI.Test/Tracking/test_decision_details.py)将 100 条原始记录回放两遍，反读得到 10 行决策，全部匹配快照。15 笔加载中 13 笔有结果，2 笔仍在途。41 条机会状态归为 12 次点击，涵盖全屏忙、无库存、提交后失败和正常展示。8 笔实收包含激励的真实零值。尚未正式选档时的 Base 垫播沿用已有 `show_id`、`ad_unique_id`，缺少 `decision_id` 时留在原始事件中。

## 提交前检查

在仓库根目录用同一个解释器检查训练源码、现有回归、AI 训练用例和七点位回归。下面的 Pyright 采用标准模式，配合 `pandas-stubs` 检查编辑器常见的重载、联合类型及列选择问题。测试使用本地样本或模拟客户端。

```powershell
$sources = 'Training', 'Test/AI.Test/Training', 'Test/AI.Test/Tracking/test_decision_details.py'
& $python -W error -m compileall -q -f -x '[/\\]\.venv[/\\]' @sources
npx --yes pyright --pythonpath $python @sources
& $python -m ruff check @sources
& $python -W error -m unittest discover -s Training/Tests
& $python -W error -m unittest discover -s Test/AI.Test/Training
& $python -W error -m unittest discover -s Test/AI.Test/Tracking -p test_decision_details.py
```
