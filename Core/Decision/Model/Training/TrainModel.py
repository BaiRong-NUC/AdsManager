"""训练插屏和激励展示 eCPM 模型. 在仓库根目录执行:

python Core/Decision/Model/Training/TrainModel.py TMP/FullScreenEcpmAudit.jsonl
首次取数可追加 --fetch, 使用 Google ADC 运行同目录 SQL. 样本仅保存在本机.
本版复现环境为 Python 3.14, 依赖版本见同目录 requirements.txt.
"""

import argparse
from collections import Counter, defaultdict, deque
from dataclasses import dataclass
from itertools import groupby
import json
from pathlib import Path
from tempfile import TemporaryDirectory

import lightgbm as lgb
import numpy as np
import onnx
import onnxmltools
import onnxruntime as ort
from onnxmltools.convert.common.data_types import FloatTensorType


TRAINING_DIR = Path(__file__).resolve().parent
MODEL = TRAINING_DIR.parent / 'Artifacts' / 'FullScreenEcpmModel.onnx'
FORMATS = {'INTER': 0, 'REWARDED': 1}
HISTORY = ['last_ecpm', 'mean_last_3_ecpm', 'prior_count', 'seconds_since_last']
DEVICE = ['platform', 'os_major', 'brand', 'model']
VALID_FROM = '20261118'
TEST_FROM = '20261125'


def fetch_samples(path):
    """用同目录 SQL 提取真实样本. path 为本机 JSONL 路径, 成功后整体替换缓存."""
    from google.cloud import bigquery

    # 使用已配置的 ADC 身份执行只读查询, 限制单次扫描预算.
    sql = (TRAINING_DIR / 'ExtractSamples.sql').read_text(encoding='utf-8')
    config = bigquery.QueryJobConfig(maximum_bytes_billed=2_000_000_000)
    rows = bigquery.Client().query(sql, job_config=config).result(timeout=120)

    # 查询和分页全部成功后再交付文件, 防止中断产生半份样本.
    path.parent.mkdir(parents=True, exist_ok=True)
    with TemporaryDirectory(dir=path.parent) as tmp:
        pending = Path(tmp) / 'samples.jsonl'
        with pending.open('w', encoding='utf-8') as output:
            for row in rows:
                print(json.dumps(dict(row)), file=output)
        pending.replace(path)


def history_matrix(rows):
    """从按回调时间排序的 rows 构造历史矩阵. 第 i 行只使用严格早于该行的收益."""
    # 每个安装分别维护计数和最近三笔收益. 缺失为 -1, 真实零收入保留为 0.
    recent = defaultdict(lambda: deque(maxlen=3))
    counts = Counter()
    last_time = {}
    features = []
    for timestamp, batch in groupby(rows, key=lambda row: row['event_timestamp']):
        batch = list(batch)
        # 同一微秒内的回调共用更新前的状态, 避免互相读取标签.
        for row in batch:
            user = (row['user_key'], row['ad_format'])
            values = recent[user]
            if values:
                age = (int(timestamp) - last_time[user]) / 1_000_000
                features.append([values[-1], sum(values) / len(values), counts[user], age])
            else:
                features.append([-1, -1, 0, -1])

        # 完成本批特征后才提交当前真实标签, 为未来展示提供历史.
        for row in batch:
            user = (row['user_key'], row['ad_format'])
            counts[user] += 1
            recent[user].append(float(row['ecpm']))
            last_time[user] = int(timestamp)
    return np.asarray(features, dtype=np.float32)


def device_columns(rows, train_mask):
    """按训练集建立设备词表, 返回列定义及全量 rows 对应的独热矩阵."""
    # 小样本首版仅保留至少出现在五条训练记录中的类别, 顺序固定以便复现.
    columns = []
    for field in DEVICE:
        counts = Counter(row[field] for row, keep in zip(rows, train_mask) if keep and row[field])
        columns.extend((field, value) for value in sorted(counts) if counts[value] >= 5)

    # 未知或缺失值在所属字段的全部独热列填 0, 与端侧约定一致.
    matrix = [[row[field] == value for field, value in columns] for row in rows]
    return columns, np.asarray(matrix, dtype=np.float32)


def fit_model(matrix, labels, train_mask, valid_mask, depth, curves):
    """按 depth 拟合树, 在 curves 中记录训练和验证 L1 曲线, 返回最佳轮次的 Booster."""
    # 固定小树的容量, 训练与验证分开建集, 验证集复用训练集的分箱.
    params = dict(objective='regression_l1', metric='l1', learning_rate=0.05,
                  max_depth=depth, num_leaves=2 ** depth - 1, min_data_in_leaf=15, verbosity=-1,
                  num_threads=1, seed=42, deterministic=True, force_col_wise=True)
    training = lgb.Dataset(matrix[train_mask], label=labels[train_mask])
    validation = lgb.Dataset(matrix[valid_mask], label=labels[valid_mask], reference=training)

    # 返回验证误差最佳轮次的模型, 测试标签不参与停止条件.
    callbacks = [lgb.record_evaluation(curves), lgb.early_stopping(15, verbose=False)]
    return lgb.train(params, training, num_boost_round=160, valid_sets=[training, validation],
                     valid_names=['train', 'validation'], callbacks=callbacks)


def predict_onnx(session, features):
    """从已加载的 session 预测 features, 返回每行对应的单个 float32 输出."""
    # ONNX Runtime 也支持序列、稀疏张量等类型. 校验本模型的标量回归契约再取列.
    output = session.run(None, {'features': features})[0]
    if not isinstance(output, np.ndarray) or output.shape != (len(features), 1) or output.dtype != np.float32:
        raise ValueError('eCPM 输出必须是每条输入对应一行一列的 float32 张量.')
    return output[:, 0]


def export_model(candidate, data):
    """根据验证阶段选定的 candidate 生成 ONNX, 用 data 核对所有格式的输出."""
    matrix, columns, coverage = data.matrix, data.columns, data.coverage
    # 树只引用训练时使用的前几列. 所有候选对外共用同一份完整输入契约.
    if candidate.booster is not None:
        graph = onnxmltools.convert_lightgbm(candidate.booster, initial_types=[
            ('features', FloatTensorType([None, matrix.shape[1]]))], target_opset=15)
    else:
        # 历史规则也能赢得验证选择. 有历史取指定列, 冷启动取该格式在训练期的中位数.
        helper = onnx.helper
        tensor = onnx.TensorProto
        shape = [None, matrix.shape[1]]
        nodes = [helper.make_node('Gather', ['features', 'history_col'], ['value'], axis=1),
                 helper.make_node('Gather', ['features', 'format_col'], ['format_float'], axis=1),
                 helper.make_node('Cast', ['format_float'], ['format_int'], to=tensor.INT64),
                 helper.make_node('Gather', ['medians', 'format_int'], ['cold']),
                 helper.make_node('Less', ['value', 'zero'], ['empty']),
                 helper.make_node('Where', ['empty', 'cold', 'value'], ['prediction'])]
        constants = [helper.make_tensor('history_col', tensor.INT64, [1], [candidate.column]),
                     helper.make_tensor('format_col', tensor.INT64, [1], [len(HISTORY)]),
                     helper.make_tensor('medians', tensor.FLOAT, [len(FORMATS)], data.medians),
                     helper.make_tensor('zero', tensor.FLOAT, [], [0])]
        body = helper.make_graph(nodes, 'HistoricalEcpm', [helper.make_tensor_value_info('features', tensor.FLOAT, shape)],
                                 [helper.make_tensor_value_info('prediction', tensor.FLOAT, [None, 1])], constants)
        graph = helper.make_model(body, opset_imports=[helper.make_opsetid('', 15)], ir_version=8)
    # 将训练中缺失格式的回退也写进图, 各端调用同一个 ONNX 即可执行相同逻辑.
    # 输入列依次为历史、格式编码、设备独热. 对缺失格式复用自身上次收益, 无历史返回 -1.
    missing = [code for name, code in FORMATS.items() if coverage[name] == 0]
    if missing:
        tree_output = graph.graph.output[0].name
        for name, value in [('format_index', len(HISTORY)), ('last_index', 0)]:
            graph.graph.initializer.append(onnx.helper.make_tensor(name, onnx.TensorProto.INT64, [1], [value]))
        graph.graph.initializer.append(onnx.helper.make_tensor('missing_format', onnx.TensorProto.FLOAT, [], missing))
        make_node = onnx.helper.make_node
        graph.graph.node.extend([
            make_node('Gather', ['features', 'format_index'], ['format_code'], axis=1),
            make_node('Gather', ['features', 'last_index'], ['last_same_format'], axis=1),
            make_node('Equal', ['format_code', 'missing_format'], ['use_history']),
            make_node('Where', ['use_history', 'last_same_format', tree_output], ['ecpm']),
        ])
        graph.graph.output[0].name = 'ecpm'
        next(item for item in graph.opset_import if item.domain == '').version = 15
    contract = dict(history=HISTORY, format_column=len(HISTORY), format_codes=FORMATS,
                    training_rows_by_format=coverage, device_one_hot=columns, missing_history=-1,
                    unseen_format='last same-format eCPM; -1 means unavailable, use baseline Ad Unit',
                    cold_prior_count=0, unknown_device='all zeros for that field',
                    device_comparison='exact string', os_major='first run of digits in OS version',
                    history_scope='same install, same ad format and its baseline unit; strictly prior paid callbacks',
                    recent_window=3, input_dtype='float32', output_unit='USD eCPM',
                    target='baseline full-screen paid impression, MAE objective')
    contract_json = json.dumps(contract, ensure_ascii=False)
    onnx.helper.set_model_props(graph, {'input_contract': contract_json,
                                'version': 'pdf-fullscreen-v2', 'selected_model': candidate.name, 'validation_from': VALID_FROM,
                                'test_from': TEST_FROM, 'lightgbm_version': lgb.__version__})
    onnx.checker.check_model(graph)

    # 先写临时文件, 用 CPU 运行时从磁盘加载, 验证通过后才替换旧产物.
    MODEL.parent.mkdir(parents=True, exist_ok=True)
    with TemporaryDirectory(dir=MODEL.parent) as tmp:
        pending = Path(tmp) / MODEL.name
        onnx.save_model(graph, pending, save_as_external_data=False)
        session = ort.InferenceSession(str(pending), providers=['CPUExecutionProvider'])
        expected = candidate.predict(data, np.ones(len(matrix), dtype=bool))
        if missing:
            # 缺样本格式也可能出现在验证或测试期, 它的参考输出取同格式历史.
            absent = matrix[:, len(HISTORY)] == missing[0]
            expected[absent] = matrix[absent, 0]
            probes = np.repeat(matrix[:1], 3, axis=0)
            probes[:, len(HISTORY)] = missing[0]
            probes[:, 0] = [-1, 0, 24]
            np.testing.assert_array_equal(predict_onnx(session, probes), probes[:, 0])
        actual = predict_onnx(session, matrix)
        np.testing.assert_allclose(actual, expected, atol=1e-4, rtol=1e-5)
        error = np.max(np.abs(actual - expected))
        del session
        pending.replace(MODEL)
    print(f'ONNX bytes={MODEL.stat().st_size}, max_abs_diff={error:.8f}')


def collect_samples(path):
    """读取 path 中的审计记录, 旧缓存只有已清洗记录, 缺省格式为插屏."""
    with path.open(encoding='utf-8') as source:
        records = [json.loads(line) for line in source if line.strip()]
    for row in records:
        row.setdefault('ad_format', 'INTER')
    return records


def preprocess(records):
    """从 records 选择 SQL 审计通过的行, 检查标签契约, 返回按真实回调时间排序的样本."""
    rows = [row for row in records if row.get('disposition', 'valid') == 'valid']
    for row in rows:
        label = float(row['ecpm'])
        if row['ad_format'] not in FORMATS or not row['user_key'] or not np.isfinite(label) or label < 0:
            raise ValueError('有效样本含未知格式、缺失安装标识或无效收益.')
    # 来源顺序不保证稳定. 同一安装同时发生的多条收益由 SQL 提供确定的次序.
    return sorted(rows, key=lambda row: (int(row['event_timestamp']), row['user_key'], int(row['tie_order'])))


@dataclass
class Samples:
    """三个日期区间共享输入列, 设备词表和冷启动统计只从训练期拟合."""
    matrix: np.ndarray
    labels: np.ndarray
    formats: np.ndarray
    train: np.ndarray
    valid: np.ndarray
    test: np.ndarray
    columns: list
    coverage: dict
    medians: np.ndarray


def build_features(rows):
    """使用有序 rows 计算历史、格式和设备特征, 返回带时间划分的 Samples."""
    dates = np.array([row['event_date'] for row in rows], dtype=str)
    train = dates < VALID_FROM
    valid = (dates >= VALID_FROM) & (dates < TEST_FROM)
    test = dates >= TEST_FROM
    if not all(mask.any() for mask in (train, valid, test)):
        raise ValueError('训练、验证和测试区间都需要真实样本.')

    # 先按安装和格式还原截至本次回调的历史, 再拼接格式编码和训练集设备词表.
    formats = np.array([row['ad_format'] for row in rows])
    codes = np.array([FORMATS[name] for name in formats], dtype=np.float32)
    labels = np.array([float(row['ecpm']) for row in rows])
    columns, devices = device_columns(rows, train)
    matrix = np.column_stack([history_matrix(rows), codes, devices])

    # 冷启动缺省值按广告格式独立学习, 无训练标签的格式保留回退标记.
    coverage = {}
    medians = np.full(len(FORMATS), -1, dtype=np.float32)
    for name, code in FORMATS.items():
        mask = train & (formats == name)
        coverage[name] = int(mask.sum())
        if mask.any():
            medians[code] = np.median(labels[mask])
    return Samples(matrix, labels, formats, train, valid, test, columns, coverage, medians)


@dataclass
class Candidate:
    """保存可导出的历史估计或已训练树, width 定义树实际使用的输入列数."""
    name: str
    column: int = 0
    booster: lgb.Booster | None = None
    width: int = 0

    def predict(self, data, mask):
        """预测 data 中 mask 指定的记录, 缺训练格式执行与 ONNX 相同的回退."""
        features = data.matrix[mask]
        codes = features[:, len(HISTORY)].astype(int)
        if self.booster is None:
            history = features[:, self.column]
            values = np.where(history >= 0, history, data.medians[codes])
        else:
            values = self.booster.predict(features[:, :self.width])
            # 单目标回归每行应有一个预测值, 在合并回退结果前核对输出形状.
            if not isinstance(values, np.ndarray) or values.shape != (len(features),):
                raise ValueError('LightGBM 必须为每条输入返回一个 eCPM 预测值.')
        return np.where(data.medians[codes] < 0, features[:, 0], values)


def select_model(data):
    """在 data 的训练区间拟合, 以验证 MAE 选择候选, 返回赢家、分数和学习曲线."""
    candidates = [Candidate('上次收益'), Candidate('最近三次均值', column=1)]
    curves = {}
    known = np.isin(data.formats, [name for name, count in data.coverage.items() if count])
    if not (data.valid & known).any():
        raise ValueError('验证期缺少有训练标签的广告格式, 无法比较模型.')
    # 限定两个特征集和两个树深度, 用同一训练窗和验证窗比较模型容量与设备信息的影响.
    for group, width in [('历史', len(HISTORY) + 1), ('历史和设备', data.matrix.shape[1])]:
        for depth in (2, 3):
            name = f'{group}树 D{depth}'
            curves[name] = {}
            booster = fit_model(data.matrix[:, :width], data.labels, data.train, data.valid & known,
                                depth, curves[name])
            candidates.append(Candidate(name, booster=booster, width=width))

    # 所有候选共用同一可评分人群. 缺训练格式且无历史的 -1 表示请求回基线 ID.
    scores: dict[str, float] = {}
    for candidate in candidates:
        pred = candidate.predict(data, data.valid)
        scored = pred >= 0
        scores[candidate.name] = float(np.mean(np.abs(pred[scored] - data.labels[data.valid][scored])))
    winner = min(candidates, key=lambda item: scores[item.name])
    return winner, scores, curves


def evaluate(data, winner):
    """仅在 data 的测试窗口对 winner 与上次收益基线评分, 返回分组覆盖和误差."""
    mask = data.test
    warm = data.matrix[mask, 2] > 0
    labels = data.labels[mask]
    predicted = winner.predict(data, mask)
    baseline = Candidate('上次收益').predict(data, mask)
    slices = {'全部': np.ones(len(labels), dtype=bool), '有历史': warm, '冷启动': ~warm}
    slices.update({name: data.formats[mask] == name for name in FORMATS})
    # 分组保留总数与可评分数, 空格式和回退标记不记为零误差.
    metrics = {}
    for name, subset in slices.items():
        scored = subset & (predicted >= 0) & (baseline >= 0)
        error = predicted[scored] - labels[scored]
        row: dict[str, int | float] = {'total': int(subset.sum()), 'scored': len(error)}
        if len(error):
            row.update(mae=float(np.mean(abs(error))), rmse=float(np.sqrt(np.mean(error ** 2))),
                       bias=float(np.mean(error)), baseline_mae=float(np.mean(abs(baseline[scored] - labels[scored]))))
        metrics[name] = row
    return metrics


def train(path):
    """以 JSONL 路径 path 复现 Notebook 的选模、评估和导出."""
    data = build_features(preprocess(collect_samples(path)))
    winner, scores, _ = select_model(data)
    print('Validation MAE:', scores, 'Selected:', winner.name)
    print(json.dumps(evaluate(data, winner), ensure_ascii=False, indent=2))
    export_model(winner, data)


if __name__ == '__main__':
    # 默认复用本地样本以便审查复现, 显式指定 --fetch 才访问 BigQuery.
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument('samples', type=Path, help='BigQuery 样本 JSONL 文件路径.')
    parser.add_argument('--fetch', action='store_true', help='训练前用同目录 SQL 刷新样本.')
    args = parser.parse_args()
    if args.fetch:
        fetch_samples(args.samples)
    train(args.samples)
