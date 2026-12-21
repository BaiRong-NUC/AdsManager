"""验证样本配对、SDK 档位边界和验证集选型."""

import json
import unittest

import numpy as np
import pandas as pd

from Training.Dataset.settings import ROOT, config
from Training.Ecpm.Evaluate.metrics import choose, metrics, score_split
from Training.Ecpm.Evaluate.segments import histories
from Training.Ecpm.Evaluate.tiers import tier_metrics, tiers
from Training.Ecpm.Train.targets import resolve, restore


class EvaluationTests(unittest.TestCase):
    """用固定价格检查模型评价口径, 真实的零价和缺失值分别断言."""

    def test_fallback(self) -> None:
        """无历史走 Base, 收益待结算或模型异常时只使用已知实收, 真实零值有效."""
        self.assertEqual(resolve(None, 7.0), (None, "base"))
        self.assertEqual(resolve(None, None, pending=True), (None, "base"))
        self.assertEqual(resolve(0.0, 7.0, pending=True), (0.0, "last_settled"))
        self.assertEqual(resolve(7.0, 0.0), (0.0, "model"))
        self.assertEqual(resolve(7.0, 6.0), (6.0, "model"))

        # 模拟模型缺失、异常输出及反变换越界, 不能把无效结果映射成最低梯度.
        for value in (None, float("nan"), float("inf"), -1.0):
            self.assertEqual(resolve(7.0, value), (7.0, "last_settled"))
        overflow = restore(np.array([1000.0]), np.array([7.0]), "log")
        self.assertEqual(resolve(7.0, float(overflow[0])), (7.0, "last_settled"))

    def test_boundaries(self) -> None:
        """每个分界的前一个浮点数仍属低档, 正好相等则进入高档."""
        edges = config("ecpm")["boundaries"]
        # 与 C# 模型回归共用同一交付样本. 前两笔是零价与固定对照价, 之后依次为全部价格分界.
        sample_path = ROOT.parent / "Test/AI.Test/Decision/EcpmExamples.json"
        sample = json.loads(sample_path.read_text(encoding="utf-8"))
        self.assertEqual(sample["prices"], [0.0, 7.0, *edges])
        self.assertEqual(tiers(np.asarray(sample["prices"]), edges).tolist(), sample["tiers"])

        # 用各分界左邻的浮点数和等值样本验证档位方向, 同时区分无预测与真实零价.
        self.assertEqual(tiers(np.array([np.nan, 0.0, 7.0]), edges).tolist(), [1, 2, 3])
        self.assertEqual(tiers(np.nextafter(edges, 0.0), edges).tolist(), list(range(2, 11)))
        self.assertEqual(tiers(np.asarray(edges), edges).tolist(), list(range(3, 12)))

        # 构造两次高估, 其中一次跨两档. 以所有有价格的样本作为指标分母.
        result = tier_metrics(np.array([7.0, 7.0, 7.0]), np.array([7.0, 11.0, 16.0]), edges)
        self.assertEqual(result, {"hit": 1 / 3, "over": 2 / 3, "over_two": 1 / 3})

    def test_selection(self) -> None:
        """两种验证平均误差相同, 选择严重高估更少的候选, 缺失任一验证则拒绝选型."""
        frame = pd.DataFrame(
            {
                "split": ["时间", "安装"] * 2,
                "model": ["a", "a", "b", "b"],
                "segment": "priced",
                "mae": [2.0, 3.0, 3.0, 2.0],
                "over_two": [0.2, 0.1, 0.1, 0.1],
            }
        )
        self.assertEqual(choose(frame, ["a", "b"]), "b")
        with self.assertRaises(ValueError):
            choose(frame.iloc[:-1], ["a", "b"])

    def test_alignment(self) -> None:
        """反序预测按键恢复顺序, 无价格使用 Base, 连跌样本仅依据历史标记."""
        frame = pd.DataFrame(
            {
                "platform": "ANDROID",
                "country": "US",
                "ad_format": "INTER",
                "user_key": "u",
                "history_ad_count": [0, 1, 3],
                "ecpm_lag_1": [np.nan, 0.0, 8.0],
                "ecpm_lag_2": [np.nan, np.nan, 9.0],
                "ecpm_lag_3": [np.nan, np.nan, 10.0],
                "target_ecpm": [1.0, 0.0, 8.0],
            },
            index=["a", "b", "c"],
        )
        prices = frame[["ecpm_lag_1"]].iloc[::-1]
        scores = score_split(frame, prices, "时间", config("ecpm"))
        self.assertEqual(histories(frame)["decline"].tolist(), [False, False, True])
        self.assertEqual(scores["n"][scores["segment"].eq("cold")].item(), 1)
        self.assertEqual(scores["mae"][scores["segment"].eq("priced")].item(), 0.0)
        with self.assertRaises(ValueError):
            score_split(frame, prices.iloc[1:], "时间", config("ecpm"))

        # 总额为零时相对偏差没有定义, 保留可评价的绝对误差.
        zeros = metrics(pd.Series([0.0, 0.0]), pd.Series([1.0, 1.0]))
        self.assertTrue(np.isnan(zeros["bias"]))
        self.assertEqual(zeros["mae"], 1.0)
