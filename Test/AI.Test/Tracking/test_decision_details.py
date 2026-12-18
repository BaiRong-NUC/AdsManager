"""模拟 BigQuery 导出结构, 离线验证 SDK 七个点位与训练决策的关联."""

import tempfile
import unittest
from pathlib import Path
from unittest.mock import Mock

import pyarrow.parquet as pq
from google.cloud import bigquery as bq

from Training.Dataset.Decisions.decision_details import KEYS, decision_rows, parameters
from Training.Dataset.Decisions.decision_snapshot import (
    MODEL_FIELDS,
    decode_snapshot,
    inventory_states,
    recent_shows,
)
from Training.Dataset.Decisions.decisions import download, prepare, query
from Training.Dataset.settings import config


def event(name: str, day: str = "20261214", /, **data):
    """把给定的 SDK 参数转成 GA4 单行事件, 时间相同以便检测对回调顺序的错误依赖."""
    kinds = {str: "string_value", int: "int_value", float: "double_value"}
    params = [{"key": key, "value": {kinds[type(value)]: value}} for key, value in data.items()]
    return {
        "event_name": name,
        "event_date": day,
        "event_timestamp": 1234567,
        "geo_country": "Brazil",
        "app_version": "2",
        "event_params": params,
    }


class Results(list):
    """模拟 BigQuery 按运行分组的分页结果."""

    @property
    def total_rows(self):
        """返回服务端报告的运行组数."""
        return len(self)


class DecisionDetailsTests(unittest.TestCase):
    """覆盖直接查询、缺失快照、状态解码、跨轮实际库存与重复收益."""

    def setUp(self):
        """准备两天的导出, 第二天仅用于随访. 两次决策共享旧基准广告."""
        self.settings = dict(
            config("dataset"),
            source="intraday",
            start_date="20261214",
            target_date="20261214",
            through_date="20261215",
        )
        self.current = {"decision_id": "run-D2", "ad_format": "INTER"}
        self.snapshot = {
            "decision_id": "run-D2",
            "snapshot_version": 1,
            "input_status": "ready",
            "through_sequence": 5,
            "device_brand": "Brand",
            "history_ad_count": 3,
            "ecpm_lag_1": 5.6,
            "ecpm_lag_2": 6.5,
            "ecpm_lag_3": 8.0,
            "session_duration": 0,
            "inventory_state": "1001|2004",
            "recent_shows": "30000,2,1|120000,1,1|180000,2,1",
        }
        self.events = [
            event("ls_ad_decision", decision_id="run-D1", ad_format="INTER", decision_country="US"),
            event(
                "ls_ad_request", decision_id="run-D1", ad_format="INTER", ad_unique_id="run-L1", actual_tier=1
            ),
            event("ls_ad_load", ad_format="INTER", ad_unique_id="run-L1", success=1, value=0.06),
            event(
                "ls_ad_decision",
                **self.current,
                decision_country="JP",
                target_tier=3,
                ecpm_lag_1=5.6,
                ecpm_lag_2=6.5,
                ecpm_lag_3=8.0,
                selection_reason="PriceDecay",
                is_probe=1,
                reference_ecpm=6.0,
                normal_tier=2,
                probe_multiplier=1.25,
                probe_ecpm=7.0,
                probe_tier=3,
                probe_count_24h=0,
            ),
            event("ls_ad_snapshot", **self.snapshot),
            event(
                "ls_ad_request",
                **self.current,
                ad_unique_id="run-L2",
                actual_tier=3,
                predicted_value=6.0,
                request_time_ms=1700000000100,
                load_reason="Closed",
            ),
            event("ls_ad_load", ad_format="INTER", ad_unique_id="run-L2", success=0, code=204),
            event(
                "ls_ad_opportunity", **self.current, show_id="run-S1", event_id="run-E8", show_status="rejected"
            ),
            event("ls_fail_display", **self.current, show_id="run-S1", is_ready=0),
        ]

        # 新一轮先发生无库存拒绝, 随后复用旧基准. 状态乱序且收入跨日到达, 各键必须单独去重.
        self.show = dict(self.current, show_id="run-S2", load_decision_id="run-D1", ad_unique_id="run-L1")
        self.events.extend(
            [
                event(
                    "ls_ad_opportunity", **self.show, event_id="run-E10", show_status="displayed", is_fallback=1
                ),
                event(
                    "ls_ad_opportunity",
                    **self.current,
                    show_id="run-S2",
                    event_id="run-E9",
                    show_status="requested",
                ),
                event("ls_ad_decision", "20261215", decision_id="run-D3", ad_format="INTER"),
                event(
                    "ad_impression", "20261215", **self.show, revenue_id="run-R1", currency="USD", value=0.0052
                ),
            ]
        )

    def group(self, events):
        """为同一运行内的事件列表添加模拟的匿名安装键."""
        return {"user_key": "install", "events": events}

    def test_decision_join(self):
        """核对左连接、跨轮归属及快照特征, 重复交付不能扩大训练样本或金额."""
        rows = list(decision_rows(self.group(self.events * 2), "20261214"))
        self.assertEqual(len(rows), 2)
        self.assertIsNone(rows[0]["snapshot"])
        self.assertEqual(rows[0]["opportunities"], [])
        current = rows[1]

        # 同名的决策摘要历史值和平台观测地区不能填充或替换实际模型输入.
        features = current["snapshot"]["features"]
        contract = config("features")
        self.assertEqual(list(features), contract["fixed"] + contract["game"] + contract["ads"])
        self.assertEqual(
            (features["country"], features["ad_format"], current["geo_country"]), ("JP", "INTER", "Brazil")
        )
        self.assertEqual(features["ecpm_lag_1"], 5.6)
        self.assertEqual(features["session_duration"], 0)
        self.assertEqual(features["ecpm_lag_2"], 6.5)
        self.assertEqual(current["snapshot"]["inventory_before"][0]["state"], "Loading")
        self.assertEqual(current["snapshot"]["inventory_adopted"][0]["state"], "Ready")
        self.assertTrue(current["snapshot"]["inventory_adopted"][1]["disabled"])
        self.assertTrue(current["snapshot"]["recent_shows"][0]["settled"])

        # 发单失败和使用前一轮基准获得收入都属于本轮事实. 收益去重后只在展示决策出现一次.
        self.assertEqual(len(current["loads"]), 1)
        self.assertEqual(current["loads"][0]["result"]["success"], 0)
        rejected, shown = current["opportunities"]
        self.assertEqual(rejected["failure"]["is_ready"], 0)
        self.assertEqual(rejected["revenues"], [])
        self.assertEqual(shown["inventory_load"], rows[0]["loads"][0])
        self.assertEqual([stage["show_status"] for stage in shown["stages"]], ["requested", "displayed"])
        self.assertEqual([paid["value"] for paid in shown["revenues"]], [0.0052])

    def test_probe_normal(self):
        """同轮高档失败后原常规档成功, 两笔请求独立归并, 第二笔关联唯一实收."""
        # 两次请求的导出时间相同且结果先于请求到达, 不能依赖查询行顺序或按决策键去重加载.
        show = dict(self.current, show_id="run-S1", load_decision_id="run-D2", ad_unique_id="run-L3")
        events = self.events[:7] + [
            event("ls_ad_load", ad_format="INTER", ad_unique_id="run-L3", success=1),
            event(
                "ls_ad_request",
                **self.current,
                ad_unique_id="run-L3",
                actual_tier=2,
                predicted_value=6.0,
                load_reason="ProbeNormal",
                request_time_ms=1700000000200,
            ),
            event(
                "ls_ad_opportunity",
                **show,
                event_id="run-E9",
                show_status="displayed",
                actual_tier=2,
                is_fallback=0,
            ),
            event("ad_impression", **show, revenue_id="run-R1", currency="USD", value=0.0058),
        ]
        current = list(decision_rows(self.group(events * 2), "20261214"))[1]
        first, second = current["loads"]
        self.assertEqual((first["result"]["success"], second["result"]["success"]), (0, 1))
        self.assertEqual(second["request"]["load_reason"], "ProbeNormal")
        self.assertEqual(second["request"]["actual_tier"], current["summary"]["normal_tier"])
        self.assertEqual(
            (first["request"]["predicted_value"], second["request"]["predicted_value"]), (6.0, 6.0)
        )
        self.assertEqual(current["opportunities"][0]["inventory_load"], second)
        self.assertEqual([paid["value"] for paid in current["opportunities"][0]["revenues"]], [0.0058])

    def test_pending_price(self):
        """最新确认展示尚未结算时, 模型窗口仍有旧零价, 摘要末价和实际请求预测价必须留空."""
        # 快照只按自己的字段恢复, 不能用策略列补填缺失的历史.
        summary = event(
            "ls_ad_decision",
            **self.current,
            reference_ecpm=0.0,
            normal_tier=2,
            selection_reason="PendingRevenue",
            is_probe=0,
            ecpm_lag_2=12.0,
        )
        snapshot = event(
            "ls_ad_snapshot",
            decision_id="run-D2",
            input_status="ready",
            snapshot_version=1,
            through_sequence=5,
            history_ad_count=1,
            ecpm_lag_1=0.0,
            recent_shows="30000,2,0|120000,1,1",
        )
        request = event("ls_ad_request", **self.current, ad_unique_id="run-L2", actual_tier=2)
        row = next(decision_rows(self.group([summary, snapshot, request]), "20261214"))
        self.assertEqual(row["summary"]["reference_ecpm"], 0.0)
        self.assertNotIn("ecpm_lag_1", row["summary"])
        self.assertNotIn("predicted_value", row["loads"][0]["request"])
        self.assertEqual(row["snapshot"]["features"]["ecpm_lag_1"], 0.0)
        self.assertIsNone(row["snapshot"]["features"]["ecpm_lag_2"])
        self.assertFalse(row["snapshot"]["recent_shows"][0]["settled"])

    def test_missing_and_zero(self):
        """跳过推理、关闭统计、尚未加载、缺收益和真实零收益分别保持原语义."""
        skipped = {"snapshot_version": 1, "input_status": "skipped", "through_sequence": 0}
        for status in ("skipped", "input_error", "unavailable"):
            decoded = decode_snapshot(self.current, dict(skipped, input_status=status))
            if decoded is None:
                self.fail("已收到的快照必须保留输入状态.")
            self.assertIsNone(decoded["features"])
        partial = decode_snapshot(self.current, dict(skipped, input_status="no_statistics"))
        if partial is None or partial["features"] is None:
            self.fail("未开启统计时仍要保留固定输入.")
        self.assertIsNone(partial["features"]["history_ad_count"])
        self.assertIsNone(partial["recent_shows"])
        self.assertEqual(recent_shows("none"), [])
        self.assertEqual(inventory_states(None), (None, None))

        # 发单后尚无结果, 回调未到和实收零元不能混为同一种结果.
        events = self.events[:6] + self.events[7:-1]
        current = list(decision_rows(self.group(events), "20261214"))[1]
        self.assertIsNone(current["loads"][0]["result"])
        self.assertEqual(current["opportunities"][1]["revenues"], [])
        events.append(event("ad_impression", **self.show, revenue_id="run-R2", currency="USD", value=0.0))
        current = list(decision_rows(self.group(events), "20261214"))[1]
        self.assertEqual(current["opportunities"][1]["revenues"][0]["value"], 0.0)

    def test_decode_protocol(self):
        """拒绝截断、未知版本、非法来源、时间倒序和错误的统计口径."""
        before, after = inventory_states("0102102030|0001042020")
        if before is None or after is None:
            self.fail("完整库存串必须同时解出两个时点.")
        self.assertTrue(before[0]["can_request"] and before[1]["retrying"] and after[2]["disabled"])
        self.assertEqual(before[-1]["state"], "Reserved")
        shows = recent_shows("0,5,1|1,6,1")
        if shows is None:
            self.fail("合法来源应解码为对应的上探展示.")
        self.assertEqual([show["source"] for show in shows], ["ReusedProbe", "ProbeNormal"])
        for text in ("", "01", "01|0101", "01|09", "01|41", "01|01|01", "01" * 25 + "|" + "01" * 25):
            with self.subTest(text=text), self.assertRaises(ValueError):
                inventory_states(text)
        for text in ("1,7,1", "-1,1,1", "1,1,2", "3,1,0|2,2,1", "0,0,0|" * 3 + "0,0,0"):
            with self.subTest(text=text), self.assertRaises(ValueError):
                recent_shows(text)

        # 布尔值和浮点数即使等于 1 也不能冒充版本号. 时间与特征异常须报告对应决策.
        changes = [{"snapshot_version": value} for value in (0, 2, 1.0, "1", True, None)]
        changes += [
            {"through_sequence": -1},
            {"input_status": "invalid"},
            {"input_status": "no_statistics"},
            {"ecpm_lag_1": float("inf")},
            {"session_ad_count": 1.5},
            {"active_days_7d": 8},
        ]
        for change in changes:
            with self.subTest(change=change), self.assertRaises(ValueError):
                decode_snapshot(self.current, {**self.snapshot, **change})

    def test_conflicting_keys(self):
        """拒绝收益同键不同金额、跨格式错配、实际库存来源冲突和重复参数."""
        conflicts = [
            event("ad_impression", **self.show, revenue_id="run-R1", currency="USD", value=9.0),
            event("ls_ad_request", decision_id="run-D2", ad_format="REWARDED", ad_unique_id="run-L5"),
            event("ls_fail_display", **dict(self.show, load_decision_id="run-D2")),
        ]
        for item in conflicts:
            with self.subTest(item=item), self.assertRaises(ValueError):
                list(decision_rows(self.group(self.events + [item]), "20261214"))
        duplicate = event("ls_ad_snapshot", **self.snapshot)
        duplicate["event_params"] *= 2
        with self.assertRaises(ValueError):
            parameters(duplicate)

    def test_query_limits(self):
        """验证两种表源只取其一、跨日范围、匿名参数、默认预检与服务端费用上限."""
        sql, params, tables = prepare(self.settings)
        self.assertIn("events_intraday_*", sql)
        self.assertTrue(all(f"'{key}'" in sql for key in KEYS))
        self.assertTrue(all(f"'{key}'" in sql for key in MODEL_FIELDS if key != "country"))
        self.assertEqual(len(tables), 2)
        through = next(p for p in params if p.name == "through")
        if not isinstance(through, bq.ScalarQueryParameter):
            self.fail("随访截止日期必须是标量参数.")
        self.assertEqual(through.value, "20261215")
        self.assertIn("events_*", prepare(dict(self.settings, source="daily"))[0])
        with self.assertRaises(ValueError):
            prepare(dict(self.settings, dataset="invalid`"))
        with self.assertRaises(ValueError):
            prepare(dict(self.settings, through_date="20261213"))
        with self.assertRaises(ValueError):
            prepare(dict(self.settings, start_date="2026121"))

        # 预检与超限时均不能执行真实查询. 允许执行时, 客户端与服务端使用相同上限.
        client = Mock()
        limit = self.settings["max_gib"] * 2**30
        client.query.return_value.total_bytes_processed = limit + 1
        self.assertIsNone(query(client, self.settings, False))
        with self.assertRaises(ValueError):
            query(client, self.settings, True)
        self.assertEqual(client.query.call_count, 2)
        self.assertTrue(all(call.kwargs["job_config"].dry_run for call in client.query.call_args_list))
        client.query.return_value.total_bytes_processed = limit
        query(client, self.settings, True)
        self.assertEqual(client.get_table.call_count, 2)
        self.assertEqual(client.query.call_args.kwargs["job_config"].maximum_bytes_billed, limit)

    def test_parquet(self):
        """反读导出的嵌套 Parquet, 验证匹配率分母、合法零值和下载中断时的旧文件保护."""
        job = Mock()
        job.result.return_value = Results([self.group(self.events)])
        with tempfile.TemporaryDirectory() as directory:
            path = Path(directory) / "decisions.parquet"
            self.assertEqual(download(job, self.settings, path), (2, 1))
            first, second = pq.read_table(path).to_pylist()
            self.assertIsNone(first["snapshot"])
            self.assertEqual(second["snapshot"]["features"]["ecpm_lag_1"], 5.6)
            self.assertEqual(second["opportunities"][1]["revenues"][0]["value"], 0.0052)

            # 落盘后预测 P、最新实收 C 和判定价 S 必须能独立复核, 请求沿用 P.
            summary = second["summary"]
            request = second["loads"][0]["request"]
            self.assertEqual(
                (summary["selection_reason"], summary["is_probe"], summary["probe_count_24h"]),
                ("PriceDecay", 1, 0),
            )
            self.assertEqual((summary["normal_tier"], summary["probe_tier"], request["actual_tier"]), (2, 3, 3))
            self.assertEqual(
                (
                    summary["reference_ecpm"],
                    summary["ecpm_lag_1"],
                    summary["probe_ecpm"],
                    request["predicted_value"],
                    request["request_time_ms"],
                ),
                (6.0, 5.6, 7.0, 6.0, 1700000000100),
            )

            # 新一批返回空结果, 上一次已验证的样本仍然可读.
            job.result.return_value = Results()
            with self.assertRaises(ValueError):
                download(job, self.settings, path)
            self.assertEqual(pq.read_metadata(path).num_rows, 2)
