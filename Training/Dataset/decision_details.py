"""读取 SDK 的 JSONL 明细, 按事件去重并为广告点位关联决策快照."""

import hashlib
import json
from pathlib import Path


# 与 SDK 的 AdEvent.SchemaVersion 对齐, 本地分卷和授权训练接收器共用同一份协议.
SCHEMA_VERSION = 1

# 仅声明实际模型输入与训练表的字段对应关系. 采用时的库存和后续收益始终在特征之外.
MODEL_FIELDS = {
    'Country': 'country',
    'DeviceBrand': 'device_brand',
    'OsVersion': 'os_version',
    'Language': 'language',
    'Format': 'ad_format',
    'InstallDays': 'install_days',
    'ActiveDays7D': 'active_days_7d',
    'SessionSeconds': 'session_duration',
    'TodayPlayTime': 'play_time_today',
    'LastEcpm': 'ecpm_lag_1',
    'SecondEcpm': 'ecpm_lag_2',
    'ThirdEcpm': 'ecpm_lag_3',
    'MeanLast3Ecpm': 'ecpm_mean_3',
    'MeanLast10Ecpm': 'ecpm_mean_10',
    'StdLast10Ecpm': 'ecpm_std_10',
    'SecondsSinceLast': 'seconds_since_last_ad',
    'SessionAdCount': 'session_ad_count',
    'TodayAdCount': 'today_ad_count',
    'HistoryAdCount': 'history_ad_count',
}
FORMATS = {0: 'INTER', 1: 'REWARDED', 2: 'APPOPEN'}


def _validate_record(row, location):
    """校验单条首版明细的版本和事件结构, 异常时用文件行号或事件 ID 定位."""
    # JSON 的布尔值和小数也可能与整数 1 相等, 版本只接受整数.
    version = row.get('SchemaVersion') if isinstance(row, dict) else None
    if type(version) is not int or version != SCHEMA_VERSION:
        raise ValueError(f'{location} 需要整数 SchemaVersion={SCHEMA_VERSION}, 实际为 {version!r}.')
    event_id = row.get('EventId')
    data = row.get('Data')
    if not isinstance(event_id, str) or not event_id.strip() or not isinstance(data, dict):
        raise ValueError(f'{location} 缺少有效 EventId 或 Data.')

    # 两个时点必须有各自的键. 未采样时 SDK 显式写入 null, 与结构缺失分开处理.
    if row.get('EventType') == 'DecisionSelected' and not {'PredictionInput', 'Adopted'} <= data.keys():
        raise ValueError(f'{location} 的正式决策缺少 PredictionInput 或 Adopted 字段.')


def read_events(paths):
    """按传入文件和行顺序返回唯一事件. 相同 ID 内容冲突或残行时报告文件和行号."""
    seen = {}
    for path in paths:
        with Path(path).open(encoding='utf-8-sig') as stream:
            for number, line in enumerate(stream, 1):
                if not line.strip():
                    continue

                # 先校验本行协议, 再按完整事件 ID 核对重复交付.
                location = f'{path} 第 {number} 行'
                try:
                    row = json.loads(line)
                except json.JSONDecodeError as error:
                    raise ValueError(f'{location} 的明细 JSON 不完整.') from error
                _validate_record(row, location)
                event_id = row['EventId']

                # 本地和训练接收器可能交付同一事件, 字段顺序变化仍视作一次. 冲突记录禁止静默覆盖.
                canonical = json.dumps(row, sort_keys=True, separators=(',', ':'), allow_nan=False)
                digest = hashlib.sha256(canonical.encode()).digest()
                if event_id in seen:
                    if seen[event_id] != digest:
                        raise ValueError(f'{location} 与已有 EventId={event_id} 的内容冲突.')
                    continue
                seen[event_id] = digest
                yield row


def decision_index(events):
    """将去重后的正式采用事件按 DecisionId 建索引, 保留两个时点和可选的原始模型特征."""
    decisions = {}
    for row in events:
        # 仅正式采用产生一份决策. 加载反馈和库存复用事件不可覆盖原快照.
        if row['EventType'] != 'DecisionSelected':
            continue
        # 训练接收器也可直接提供内存记录, 与读文件使用相同的首版契约.
        _validate_record(row, f"EventId={row.get('EventId')}")
        data = row['Data']
        key = data.get('DecisionId')
        if not isinstance(key, str) or not key.strip() or key in decisions:
            raise ValueError(f"正式决策的 DecisionId 缺失或重复, EventId={row['EventId']}.")

        # 预测前和采用时分别校验截止序号, 保留异步等待期间发生的库存变化.
        before = data['PredictionInput']
        adopted = data['Adopted']
        for snapshot in (before, adopted):
            if snapshot is not None and not 0 <= snapshot['ThroughSequence'] < row['Sequence']:
                raise ValueError(f'{key} 快照截止序号超出决策前已知范围.')
        if before and adopted and before['ThroughSequence'] > adopted['ThroughSequence']:
            raise ValueError(f'{key} 预测截止序号晚于采用时点.')

        # 只有预测前实际传给模型的 19 项可作为这一版输入. 保留 0、空值和未知类别.
        model = before.get('ModelInput') if before else None
        features = None
        if model is not None:
            if model.keys() != MODEL_FIELDS.keys() or FORMATS.get(model['Format']) != row['Format']:
                raise ValueError(f'{key} 模型输入字段或格式与 SDK 协议不匹配.')
            features = {name: model[field] for field, name in MODEL_FIELDS.items()}
            features['ad_format'] = row['Format']
        decisions[key] = {
            'event_id': row['EventId'],
            'schema_version': row['SchemaVersion'],
            'ad_format': row['Format'],
            'prediction_input': before,
            'adopted': adopted,
            'summary': data.get('DecisionSummary'),
            'features': features,
        }
    return decisions


def link_points(points, decisions):
    """为已展开的远程点位分别关联展示与库存决策. 缺少来源时保留原点位和空关联."""
    for point in points:
        # 两个关联键可能指向不同国家、版本和时间. geo_country 只随原始点位保留.
        current = decisions.get(point.get('decision_id'))
        source = decisions.get(point.get('load_decision_id'))
        for detail in (current, source):
            if detail and point.get('ad_format') and point['ad_format'] != detail['ad_format']:
                raise ValueError(f"点位格式与决策明细不一致, EventId={detail['event_id']}.")
        yield {**point, 'decision_detail': current, 'load_detail': source}
