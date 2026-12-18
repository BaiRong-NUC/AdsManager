"""离线验证切分及基线可见性, 不依赖真实样本."""

import unittest

import pandas as pd

from Training.Analysis.ablation import groups
from Training.Ecpm.Prepare.samples import ALL, CONFIG
from Training.Ecpm.Prepare.splits import splits
from Training.Ecpm.Train.baselines import baselines


class AnalysisTests(unittest.TestCase):
    """使用内存样本检查历史消融的输入与时间可见性."""

    def test_features(self):
        """检查每组特征数量并阻止标签、标识及辅助列入模."""
        variants = groups()
        self.assertEqual([len(variants[key]) for key in "ABCDEFGH"], [19, 5, 11, 15, 16, 16, 16, 11])
        for fields in variants.values():
            self.assertFalse(
                set(fields).intersection(CONFIG["excluded"] + CONFIG["metadata"] + [CONFIG["label"]])
            )
        for name in ALL:
            self.assertEqual(set(variants["drop_" + name]), set(ALL) - {name})

    def test_split(self):
        """同一时刻不跨时间边界, 同一安装不跨安装边界."""
        frame = pd.DataFrame(
            {"event_timestamp": [1, 2, 3, 4, 5, 6, 7, 8, 8, 9], "user_key": list("abcdeabcde")}
        )
        for (_, mask), column in zip(splits(frame), ["event_timestamp", "user_key"]):
            self.assertFalse(set(frame[column][mask].tolist()).intersection(frame[column][~mask].tolist()))
            self.assertEqual(mask.sum(), 3 if column == "event_timestamp" else 2)

    def test_past_only(self):
        """模拟同刻和未来高价, 检查地区回退不偷看结果且保留真实零价."""
        frame = pd.DataFrame(
            {
                "event_timestamp": [1, 2, 2, 3, 4],
                "country": list("aaaab"),
                "ad_format": ["INTER"] * 5,
                "target_ecpm": [2, 100, 900, 5, 7],
                "ecpm_lag_1": [None, 0, 0, None, None],
                "ecpm_mean_3": [None] * 5,
                "ecpm_mean_10": [None] * 5,
            }
        )
        prices = dict(baselines(frame, pd.Series([False, True, False, True, True])))
        self.assertEqual(prices["地区格式"].tolist(), [2, 451, 451])
        self.assertEqual(prices["ecpm_lag_1"].tolist(), [0, 451, 451])
