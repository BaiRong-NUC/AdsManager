"""离线校验样本契约和时间边界, 不访问 BigQuery."""

import unittest

import pandas as pd

from Training.Dataset.Impressions.generate import prepare
from Training.Dataset.Impressions.validate import verify_history
from Training.Dataset.settings import config


class SampleTests(unittest.TestCase):
    """覆盖冷启动、真实零价、同刻隔离及跨格式隔离."""

    def setUp(self):
        """仅构造一条无历史的展示, 后续用例各自扩展."""
        self.settings = config("dataset")
        self.fields = config("features")
        self.first: dict[str, object] = {
            **dict.fromkeys(self.fields["game"] + self.fields["ads"]),
            "user_key": "install",
            "sample_id": "first",
            "event_timestamp": 1000000,
            "event_date": self.settings["target_date"],
            "platform": self.settings["platform"],
            "ad_format": "INTER",
            "history_ad_count": 0,
            "today_ad_count": 0,
            "active_days_7d": 1,
            "target_ecpm": 0.0,
        }

    def test_contract(self):
        """平台与渠道不可进入模型, 日期包含目标日之前的 30 个日表."""
        inputs = self.fields["fixed"] + self.fields["game"] + self.fields["ads"]
        self.assertEqual(len(set(inputs)), 19)
        self.assertTrue(set(inputs).isdisjoint(self.fields["excluded"] + [self.fields["label"]]))
        sql, params = prepare(dict(self.settings, target_date="20261214", history_days=30))
        self.assertEqual(params[0].to_api_repr()["parameterValue"]["value"], "20261114")
        self.assertNotIn("__DATASET__", sql)

    def test_zero_and_format(self):
        """第一次价格为零, 第二次的历史均值应为零而不是空, 激励仍无历史."""
        second = dict(
            self.first,
            sample_id="second",
            event_timestamp=2000000,
            target_ecpm=8.0,
            ecpm_lag_1=0.0,
            ecpm_mean_3=0.0,
            ecpm_mean_10=0.0,
            ecpm_std_10=0.0,
            seconds_since_last_ad=1.0,
            history_ad_count=1,
            today_ad_count=1,
        )
        rewarded = dict(self.first, sample_id="rewarded", ad_format="REWARDED", event_timestamp=3000000)
        verify_history(pd.DataFrame([second, rewarded, self.first]), self.fields, self.settings)

        # 模拟错误地把本次真实价格当作最近一次价格, 校验必须拒绝.
        second["ecpm_lag_1"] = 8.0
        with self.assertRaises(ValueError):
            verify_history(pd.DataFrame([self.first, second]), self.fields, self.settings)

    def test_same_microsecond(self):
        """时间相同的两条目标不能把对方计为已知历史."""
        other = dict(self.first, sample_id="other", target_ecpm=1.0)
        verify_history(pd.DataFrame([self.first, other]), self.fields, self.settings)
        other["history_ad_count"] = 1
        with self.assertRaises(ValueError):
            verify_history(pd.DataFrame([self.first, other]), self.fields, self.settings)
