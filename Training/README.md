# Pixel Ants Colony · 单日训练样本

每条样本代表一次 Android 插屏或激励的有效美元展示。只生成样本，不训练模型，不修改游戏、SDK 或 BigQuery 源表。字段对应 [Word 特征表](../Docs/Analyzes/PixelAntsColony-训练特征值.docx) 和 [SDK 输入](../Docs/Layers/Decision.md)。

## 运行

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
