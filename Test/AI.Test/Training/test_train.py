"""校验训练目标、特征和超参数组合, 使用内存样本完成一次落盘反读."""

import unittest
from pathlib import Path
from tempfile import TemporaryDirectory

import numpy as np
import pandas as pd

from Training.Dataset.settings import config
from Training.Ecpm.Train.fit import fit, plans, predict, saved_model
from Training.Ecpm.Train.targets import TARGETS, labels, restore


class TrainingTests(unittest.TestCase):
    """只使用构造的记录, 训练过程不访问外部数据源."""

    def test_targets(self) -> None:
        """同时包含降价、真实零价和升价, 三种目标应当还原到同一个价格尺度."""
        frame = pd.DataFrame({"ecpm_lag_1": [10.0, 5.0, 0.0], "target_ecpm": [7.0, 0.0, 3.0]})
        last = frame["ecpm_lag_1"].to_numpy()
        self.assertEqual(labels(frame, "delta").tolist(), [-3.0, -5.0, 3.0])
        for target in TARGETS:
            np.testing.assert_allclose(restore(labels(frame, target), last, target), frame["target_ecpm"])
        # 缺失末价必须走回退, 不得把缺失当成零来计算变化量.
        frame.loc[0, "ecpm_lag_1"] = np.nan
        with self.assertRaises(ValueError):
            labels(frame, "delta")

    def test_candidates(self) -> None:
        """确认两组特征均含国家和格式, 并检查拟合与反读使用相同的输入顺序."""
        grid = plans(config("ecpm"))
        self.assertEqual(len(grid), 12)
        for plan in grid.values():
            self.assertTrue({"country", "ad_format"}.issubset(plan["features"]))
            self.assertNotIn("target_ecpm", plan["features"])

        # 单个小模型包含不同国家、广告格式和真实零价, 用反转的输入列顺序复核反读结果.
        frame = pd.DataFrame(
            {
                "country": ["JP", "US"] * 10,
                "ad_format": ["INTER", "REWARDED"] * 10,
                "ecpm_lag_1": np.arange(20),
                "target_ecpm": np.arange(20) * 1.2,
            }
        )
        model = fit(frame, ["country", "ad_format", "ecpm_lag_1"], "delta", {"iterations": 3})
        with TemporaryDirectory() as tmp:
            loaded = saved_model(Path(tmp), model)
            np.testing.assert_allclose(
                predict(model, frame, "delta"), predict(loaded, frame.iloc[:, ::-1], "delta")
            )
