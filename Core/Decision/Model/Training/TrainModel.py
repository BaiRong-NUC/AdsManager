"""训练插屏和激励展示 eCPM 模型. 在仓库根目录执行:

python Core/Decision/Model/Training/TrainModel.py TMP/FullScreenEcpmSamples.jsonl
首次取数可追加 --fetch, 使用 Google ADC 运行同目录 SQL. 样本仅保存在本机.
本版复现环境: Python 3.14, numpy 2.5.5, lightgbm 4.7.0, scikit-learn 1.9.1,
onnx 1.23.2, onnxmltools 1.16.0, onnxruntime 1.32.0. 取数另需 google-cloud-bigquery 3.47.1.
"""

import argparse
from collections import Counter, defaultdict, deque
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


def fit_model(matrix, labels, train_mask, valid_mask):
    """在训练区间拟合浅层树, 用验证区间的绝对误差选迭代轮数并返回 Booster."""
    # 固定小树的容量, 训练与验证分开建集, 验证集复用训练集的分箱.
    params = dict(objective='regression_l1', metric='l1', learning_rate=0.05,
                  max_depth=3, num_leaves=7, min_data_in_leaf=15, verbosity=-1,
                  num_threads=1, seed=42, deterministic=True, force_col_wise=True)
    training = lgb.Dataset(matrix[train_mask], label=labels[train_mask])
    validation = lgb.Dataset(matrix[valid_mask], label=labels[valid_mask], reference=training)

    # 返回验证误差最佳轮次的模型, 测试标签不参与停止条件.
    return lgb.train(params, training, num_boost_round=160, valid_sets=[validation],
                     callbacks=[lgb.early_stopping(15, verbose=False)])


def predict_onnx(session, features):
    """从已加载的 session 预测 features, 返回每行对应的单个 float32 输出."""
    # ONNX Runtime 也支持序列、稀疏张量等类型. 校验本模型的标量回归契约再取列.
    output = session.run(None, {'features': features})[0]
    if not isinstance(output, np.ndarray) or output.shape != (len(features), 1) or output.dtype != np.float32:
        raise ValueError('eCPM 输出必须是每条输入对应一行一列的 float32 张量.')
    return output[:, 0]


def export_model(model, matrix, columns, coverage):
    """导出含格式列的 matrix 对应模型. coverage 记录各格式训练数, columns 定义设备编码."""
    # 固定输入为二维 float32 张量. 历史列排在前面, 设备类别定义按列索引写入文件.
    graph = onnxmltools.convert_lightgbm(model, initial_types=[
        ('features', FloatTensorType([None, matrix.shape[1]]))], target_opset=15)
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
                                'version': 'pdf-fullscreen-v1', 'validation_from': VALID_FROM,
                                'test_from': TEST_FROM, 'lightgbm_version': lgb.__version__})
    onnx.checker.check_model(graph)

    # 先写临时文件, 用 CPU 运行时从磁盘加载, 验证通过后才替换旧产物.
    MODEL.parent.mkdir(parents=True, exist_ok=True)
    with TemporaryDirectory(dir=MODEL.parent) as tmp:
        pending = Path(tmp) / MODEL.name
        onnx.save_model(graph, pending, save_as_external_data=False)
        session = ort.InferenceSession(str(pending), providers=['CPUExecutionProvider'])
        expected = model.predict(matrix)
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


def train(path):
    """从 path 读取 SQL 导出的 JSONL, 比较三种预测并交付含设备特征的模型."""
    # BigQuery 整数可能以字符串导出. 排序固定后, 再按 GA4 日表日期划分区间.
    with path.open(encoding='utf-8') as source:
        rows = sorted((json.loads(line) for line in source if line.strip()), key=lambda row: (
            int(row['event_timestamp']), row['user_key'], int(row['tie_order'])))
    dates = np.array([row['event_date'] for row in rows], dtype=str)
    train_mask = dates < VALID_FROM
    valid_mask = (dates >= VALID_FROM) & (dates < TEST_FROM)
    test_mask = dates >= TEST_FROM
    if not all(mask.any() for mask in (train_mask, valid_mask, test_mask)):
        raise ValueError('训练、验证和测试区间都需要真实样本.')

    # 旧插屏脚本导出的缓存全部为 INTER. 新文件必须使用项目支持的格式名称.
    for row in rows:
        row.setdefault('ad_format', 'INTER')
        if row['ad_format'] not in FORMATS:
            raise ValueError(f"未知广告格式: {row['ad_format']}")
    formats = np.array([row['ad_format'] for row in rows])
    format_codes = np.array([FORMATS[name] for name in formats], dtype=np.float32)

    # 构造两种树模型共用的历史输入. 基线在无历史时使用训练期中位数.
    labels = np.array([float(row['ecpm']) for row in rows])
    history = history_matrix(rows)
    columns, devices = device_columns(rows, train_mask)
    history_and_format = np.column_stack([history, format_codes])
    matrix = np.column_stack([history_and_format, devices])
    warm = history[:, 2] > 0
    naive = history[:, 0].copy()
    coverage = {}
    for name in FORMATS:
        current = formats == name
        fitted = current & train_mask
        coverage[name] = int(fitted.sum())
        if fitted.any():
            naive[current & ~warm] = np.median(labels[fitted])

    # 历史树和完整树使用相同时间窗及训练目标, 衡量设备信息带来的增益.
    history_model = fit_model(history_and_format, labels, train_mask, valid_mask)
    full_model = fit_model(matrix, labels, train_mask, valid_mask)
    predictions = [naive, history_model.predict(history_and_format), full_model.predict(matrix)]
    print(f'train={train_mask.sum()}, valid={valid_mask.sum()}, test={test_mask.sum()}, '
          f'trees={full_model.num_trees()}, features={matrix.shape[1]}')

    # 所有方法在完全相同的测试样本上按历史覆盖情况计分, 空切片显示缺失.
    users = np.array([row['user_key'] for row in rows])
    for name in FORMATS:
        current = formats == name
        print(f'{name}: train={coverage[name]}, valid={(current & valid_mask).sum()}, test={(current & test_mask).sum()}')
        if coverage[name] == 0:
            # 无训练数据的格式使用与 ONNX 相同的历史回退. 冷启动缺预测不计入 MAE.
            for pred in predictions:
                pred[current] = history[current, 0]
    scored = test_mask & (naive >= 0)
    slices = [(name, scored & (formats == name)) for name in FORMATS]
    for name, mask in slices + [('warm', scored & warm), ('cold', scored & ~warm)]:
        scores = [round(float(np.abs(pred[mask] - labels[mask]).mean()), 3)
                  if mask.any() else None for pred in predictions]
        print(f'{name}: rows={mask.sum()}, users={len(set(users[mask]))}, '
              f'MAE [baseline, history, history+device]={scores}')
    export_model(full_model, matrix, columns, coverage)


if __name__ == '__main__':
    # 默认复用本地样本以便审查复现, 显式指定 --fetch 才访问 BigQuery.
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument('samples', type=Path, help='BigQuery 样本 JSONL 文件路径.')
    parser.add_argument('--fetch', action='store_true', help='训练前用同目录 SQL 刷新样本.')
    args = parser.parse_args()
    if args.fetch:
        fetch_samples(args.samples)
    train(args.samples)
