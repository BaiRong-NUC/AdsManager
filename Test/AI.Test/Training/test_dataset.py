"""离线检查 BigQuery 恢复类型、月度扫描边界和跨日历史."""

import unittest
from unittest.mock import Mock

import pandas as pd
from google.cloud import bigquery as bq

from Training.Dataset.Impressions.generate import resume
from Training.Dataset.Impressions.month import set_range, window
from Training.Dataset.Impressions.validate import verify_history
from Training.Dataset.settings import config


class DatasetTests(unittest.TestCase):
    """只用本地任务替身与内存样本, 不初始化云端客户端."""

    def test_resume_requires_query(self) -> None:
        """非查询任务必须先被拒绝, 不能读取其不存在的 query 属性."""
        client = Mock()
        for kind in (bq.ExtractJob, bq.LoadJob, bq.CopyJob):
            client.get_job.return_value = Mock(spec=kind)
            with self.subTest(kind=kind), self.assertRaises(ValueError):
                resume(client, "job", "SELECT 1", [], reuse_salt=True)

    def test_month_query(self) -> None:
        """预热与目标期共享匿名盐, 两步恢复时均检查实际日期和格式."""
        settings, dates, params, history, main = window("20261215")
        self.assertEqual(settings["first_date"], "20261116")
        self.assertIn("`__PRIOR__`", main)
        self.assertNotIn("__DATASET__", history)

        # 先用模拟任务恢复预热期. 按名称修改参数后再用同一任务号会产生日期冲突.
        set_range(params, dates[-1], dates[30])
        client = Mock()
        job = Mock(spec=bq.QueryJob, query=history, query_parameters=params)
        client.get_job.return_value = job
        self.assertIs(resume(client, "job", history, params, reuse_salt=True), job)
        _, _, target, _, _ = window("20261215")
        set_range(target, dates[29], dates[0])
        with self.assertRaises(ValueError):
            resume(client, "job", history, target, reuse_salt=True)

    def test_daily_reset(self) -> None:
        """跨日时当天次数归零, 同格式的上一笔价格仍应可见."""
        settings = config("dataset")
        settings.update(first_date="20261213", target_date="20261214")
        fields = config("features")
        first = {
            **dict.fromkeys(fields["game"] + fields["ads"]),
            "event_date": "20261213",
            "user_key": "u",
            "ad_format": "INTER",
            "platform": "ANDROID",
            "sample_id": "a",
            "event_timestamp": 1000000,
            "active_days_7d": 1,
            "today_ad_count": 0,
            "target_ecpm": 3.0,
            "history_ad_count": 0,
        }
        second = dict(
            first,
            event_date="20261214",
            sample_id="b",
            event_timestamp=2000000,
            history_ad_count=1,
            ecpm_lag_1=3.0,
            ecpm_mean_3=3.0,
            ecpm_mean_10=3.0,
            ecpm_std_10=0.0,
            seconds_since_last_ad=1.0,
        )
        verify_history(pd.DataFrame([first, second]), fields, settings)

        # 只改下一日的滞后价, 验证校验器没有丢弃跨日窗口.
        second["ecpm_lag_1"] = 4.0
        with self.assertRaises(ValueError):
            verify_history(pd.DataFrame([first, second]), fields, settings)
