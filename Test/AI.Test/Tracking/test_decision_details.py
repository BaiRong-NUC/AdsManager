"""离线核对决策明细版本、重传和跨轮关联, 使用临时分卷与模拟远程点位."""

import json
import sys
import tempfile
import unittest
from pathlib import Path

import yaml

TRAINING = Path(__file__).resolve().parents[3] / 'Training'
sys.path.insert(0, str(TRAINING / 'Dataset'))
from decision_details import MODEL_FIELDS, decision_index, link_points, read_events


class DecisionDetailsTests(unittest.TestCase):
    """单独验证采集输出, 不访问 Firebase 或 BigQuery."""

    def test_versions_and_join(self):
        """旧决策缺字段时保持未知, 新决策只能使用预测前输入, 重传不扩大点位行数."""
        # v1 和 v2 分别保留 Sample 与 Adopted, 两份都没有完整模型输入.
        old = {'ThroughSequence': 0, 'Candidates': []}
        model = dict.fromkeys(MODEL_FIELDS)
        model.update(Country='JP', Format=0, LastEcpm=0, TodayAdCount=1)
        rows = []
        for version in (1, 2, 3):
            data = {'DecisionId': f'D{version}', 'PredictionInput': old}
            data['Sample' if version == 1 else 'Adopted'] = {'ThroughSequence': version - 1}
            if version == 3:
                data['PredictionInput'] = {**old, 'ModelInput': model}
                data['Adopted']['ModelInput'] = {**model, 'LastEcpm': 900}
            rows.append(dict(SchemaVersion=version, EventId=f'E{version}', EventType='DecisionSelected',
                             Format='INTER', Sequence=version, Data=data))

        # 同一批事件以不同字段顺序重新交付, 去重后应保留三个独立决策.
        with tempfile.TemporaryDirectory() as folder:
            first = Path(folder) / 'first.jsonl'
            retry = Path(folder) / 'retry.jsonl'
            first.write_text('\n'.join(json.dumps(row) for row in rows), encoding='utf-8')
            retry.write_text('\n'.join(json.dumps(row, sort_keys=True) for row in rows), encoding='utf-8')
            decisions = decision_index(read_events([first, retry]))
        self.assertEqual(len(decisions), 3)
        self.assertEqual(decisions['D1']['adopted'], rows[0]['Data']['Sample'])
        self.assertIsNone(decisions['D2']['features'])
        self.assertEqual(decisions['D2']['adopted']['ThroughSequence'], 1)

        # 核对训练名称和顺序. 展示决策 D3 使用 D1 库存, 平台地区与决策国家可以不同.
        contract = yaml.safe_load((TRAINING / 'Config/features.yaml').read_text(encoding='utf-8'))
        points = [{'decision_id': 'D3', 'load_decision_id': 'D1', 'ad_format': 'INTER', 'geo_country': 'Brazil'},
                  {'decision_id': 'missing'}, {'ad_unique_id': 'L9'}]
        linked = list(link_points(points, decisions))
        features = linked[0]['decision_detail']['features']
        self.assertEqual(list(features), contract['fixed'] + contract['game'] + contract['ads'])
        self.assertEqual(features['country'], 'JP')
        self.assertEqual(features['ad_format'], 'INTER')
        self.assertEqual(features['ecpm_lag_1'], 0)
        self.assertIsNone(features['ecpm_lag_2'])
        self.assertEqual(linked[0]['geo_country'], 'Brazil')
        self.assertEqual(linked[0]['load_detail']['event_id'], 'E1')
        self.assertEqual(len(linked), len(points))
        self.assertTrue(all(row['decision_detail'] is None for row in linked[1:]))

    def test_invalid_records(self):
        """同键冲突、残行、不支持的版本和超前快照不能作为有效预测输入."""
        # 模拟重传时内容被修改, 与完全相同的重传区分处理.
        row = dict(SchemaVersion=3, EventId='E1', EventType='DecisionSelected', Format='INTER',
                   Sequence=1, Data={'DecisionId': 'D1', 'PredictionInput': {'ThroughSequence': 1}})
        with tempfile.TemporaryDirectory() as folder:
            path = Path(folder) / 'invalid.jsonl'
            for bad in ('{', json.dumps({**row, 'SchemaVersion': 9}), json.dumps({**row, 'Sequence': 2})):
                path.write_text(json.dumps(row) + '\n' + bad, encoding='utf-8')
                with self.assertRaisesRegex(ValueError, '第 2 行'):
                    list(read_events([path]))

        # 截止序号必须早于正式采用, 两种广告格式也不能交叉关联.
        with self.assertRaisesRegex(ValueError, '截止序号'):
            decision_index([row])
        row['Sequence'] = 2
        with self.assertRaisesRegex(ValueError, '格式'):
            list(link_points([{'decision_id': 'D1', 'ad_format': 'REWARDED'}], decision_index([row])))
