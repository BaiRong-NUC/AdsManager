"""离线核对首版决策明细、重传和跨轮关联, 使用临时分卷与模拟远程点位."""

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

    def test_first_version_and_join(self):
        """验证首版两份快照、跳过推理和异步采用, 重传不扩大点位行数."""
        # 第一轮未执行模型, 第二轮使用同格式历史进行预测. 等待期间基准从加载中变成就绪.
        initial = {'ThroughSequence': 0, 'Candidates': [], 'ModelInput': None}
        model = dict.fromkeys(MODEL_FIELDS)
        model.update(Country='JP', Format=0, LastEcpm=0, TodayAdCount=1)
        before = {'ThroughSequence': 2, 'Candidates': [{'State': 'Loading'}], 'ModelInput': model}
        adopted = {'ThroughSequence': 3, 'Candidates': [{'State': 'Ready'}], 'ModelInput': None}
        rows = [
            dict(SchemaVersion=1, EventId='E1', EventType='DecisionSelected', Format='INTER', Sequence=1,
                 Data={'DecisionId': 'D1', 'PredictionInput': initial, 'Adopted': initial}),
            dict(SchemaVersion=1, EventId='E4', EventType='DecisionSelected', Format='INTER', Sequence=4,
                 Data={'DecisionId': 'D2', 'PredictionInput': before, 'Adopted': adopted}),
        ]

        # 两个出口以不同字段顺序交付同一批事件, 去重后每轮只保留一个决策.
        with tempfile.TemporaryDirectory() as folder:
            first = Path(folder) / 'first.jsonl'
            retry = Path(folder) / 'retry.jsonl'
            first.write_text('\n'.join(json.dumps(row) for row in rows), encoding='utf-8')
            retry.write_text('\n'.join(json.dumps(row, sort_keys=True) for row in rows), encoding='utf-8')
            decisions = decision_index(read_events([first, retry]))
        self.assertEqual(len(decisions), 2)
        self.assertIsNone(decisions['D1']['features'])
        self.assertEqual(decisions['D2']['schema_version'], 1)
        self.assertEqual(decisions['D2']['prediction_input'], before)
        self.assertEqual(decisions['D2']['adopted'], adopted)

        # 核对训练名称和顺序. 展示决策 D2 使用 D1 库存, 平台地区与决策国家可以不同.
        contract = yaml.safe_load((TRAINING / 'Config/features.yaml').read_text(encoding='utf-8'))
        points = [{'decision_id': 'D2', 'load_decision_id': 'D1', 'ad_format': 'INTER', 'geo_country': 'Brazil'},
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
        # 两个时点显式为空的首版事件可以读取. 不支持的版本、缺字段、残行和同键冲突应定位到对应行.
        row = dict(SchemaVersion=1, EventId='E1', EventType='DecisionSelected', Format='INTER',
                   Sequence=1, Data={'DecisionId': 'D1', 'PredictionInput': None, 'Adopted': None})
        invalid = ['{', json.dumps({**row, 'Sequence': 2}),
                   json.dumps({**row, 'EventId': 'E2', 'Data': {'DecisionId': 'D2', 'PredictionInput': None}})]
        for version in (2, 3, True, 1.0, '1', None):
            invalid.append(json.dumps({**row, 'EventId': 'E2', 'SchemaVersion': version}))
        with tempfile.TemporaryDirectory() as folder:
            path = Path(folder) / 'invalid.jsonl'
            for bad in invalid:
                path.write_text(json.dumps(row) + '\n' + bad, encoding='utf-8')
                with self.subTest(bad=bad), self.assertRaisesRegex(ValueError, 'invalid.jsonl 第 2 行'):
                    list(read_events([path]))

        # 内存入口同样只接受首版. 显式未采样的输入留空, 截止序号必须早于正式采用.
        self.assertIsNone(decision_index([row])['D1']['features'])
        with self.assertRaisesRegex(ValueError, 'SchemaVersion'):
            decision_index([{**row, 'SchemaVersion': 2}])
        row['Data']['PredictionInput'] = {'ThroughSequence': 1}
        with self.assertRaisesRegex(ValueError, '截止序号'):
            decision_index([row])
        # 有效决策只能关联同格式广告点位.
        row['Sequence'] = 2
        with self.assertRaisesRegex(ValueError, '格式'):
            list(link_points([{'decision_id': 'D1', 'ad_format': 'REWARDED'}], decision_index([row])))
