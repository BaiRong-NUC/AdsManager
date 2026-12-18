"""模拟 BigQuery 导出结构, 离线验证 SDK 七个点位与训练决策的关联."""

import json
import subprocess
import tempfile
import unittest
from collections import Counter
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

    def test_sdk_replay(self):
        """从公开入口运行内置模型, 将本地收到的七种 Firebase 参数按 GA4 结构重放并反读 Parquet."""
        root = Path(__file__).resolve().parents[3]
        with tempfile.TemporaryDirectory() as directory:
            # 使用本次检出的 C# 源码和模型构建回放, 测试入口只装配模拟平台和内存接收器.
            source = Path(directory) / "events.json"
            replay = subprocess.run(
                [
                    "dotnet",
                    "run",
                    "--project",
                    "Test/Ads.Tests.csproj",
                    "-c",
                    "Release",
                    "--",
                    "--export-sdk-events",
                    str(source),
                ],
                cwd=root,
                # 保留完整的 .NET 断言输出, 由下方自带失败信息的断言检查退出状态.
                check=False,
                stdout=subprocess.PIPE,
                stderr=subprocess.STDOUT,
                encoding="utf-8",
                errors="replace",
                timeout=120,
            )
            self.assertEqual(replay.returncode, 0, replay.stdout)
            emitted = json.loads(source.read_text(encoding="utf-8"))
            self.assertEqual(
                Counter(item["name"] for item in emitted),
                {
                    "ls_ad_decision": 10,
                    "ls_ad_snapshot": 10,
                    "ls_ad_request": 15,
                    "ls_ad_load": 13,
                    "ls_ad_opportunity": 41,
                    "ls_fail_display": 3,
                    "ad_impression": 8,
                },
            )

            # 在模拟重传之前检查实际出口的唯一性与 SQL 白名单, 避免合并过程掩盖重复发送或漏选字段.
            sql, _, _ = prepare(self.settings)
            keys: set[tuple[str, str]] = set()
            events = []
            for item in emitted:
                name, data = item["name"], item["data"]
                key = (name, data[KEYS[name]])
                self.assertNotIn(key, keys)
                keys.add(key)
                self.assertIn(f"'{name}'", sql)
                for field in data:
                    self.assertIn(f"'{field}'", sql)
                events.append(event(name, **data))

            # 相同时间戳下先返回逆序的终态和收入, 再重复投递整批. 通过正式下载入口写入嵌套列.
            job = Mock()
            job.result.return_value = Results([self.group(events[::-1] + events)])
            path = Path(directory) / "decisions.parquet"
            self.assertEqual(download(job, self.settings, path), (10, 10))
            rows = pq.read_table(path).to_pylist()

        self.check_sdk_points(emitted, rows)
        self.check_sdk_probes(rows)

    def check_sdk_points(self, emitted, rows):
        """逐字段比较 SDK 原始记录与反读行, 包括缺失回调和每次展示的完整状态序列."""
        # 按原始完整 ID 逐笔对照. 最后两笔插屏备货还在途, 不能补造失败或把机会关联重复计入请求.
        loads = [load for row in rows for load in row["loads"]]
        shows = [show for row in rows for show in row["opportunities"]]
        actual = {
            "ls_ad_decision": [row["summary"] for row in rows],
            "ls_ad_request": [load["request"] for load in loads],
            "ls_ad_load": [load["result"] for load in loads if load["result"] is not None],
            "ls_ad_opportunity": [stage for show in shows for stage in show["stages"]],
            "ls_fail_display": [show["failure"] for show in shows if show["failure"] is not None],
            "ad_impression": [paid for show in shows for paid in show["revenues"]],
        }
        for name, points in actual.items():
            expected = [item["data"] for item in emitted if item["name"] == name]
            restored = [
                {field: value for field, value in point.items() if value is not None} for point in points
            ]
            self.assertCountEqual(restored, expected, name)
        self.assertEqual(len({row["decision_id"] for row in rows}), 10)
        self.assertEqual(len(shows), 12)

        # 所有快照都应在各自的决策行解出原始输入和库存. 确认同名摘要字段没有覆盖快照中的缺失项.
        snapshots = {
            item["data"]["decision_id"]: item["data"] for item in emitted if item["name"] == "ls_ad_snapshot"
        }
        for row in rows:
            source = snapshots[row["decision_id"]]
            snapshot = row["snapshot"]
            for field in ("model_version", "snapshot_version", "through_sequence", "input_status"):
                self.assertEqual(snapshot[field], source[field])
            for field in MODEL_FIELDS:
                if field not in ("country", "ad_format"):
                    self.assertEqual(snapshot["features"][field], source.get(field), field)
            self.assertEqual(snapshot["recent_shows"], recent_shows(source["recent_shows"]))
            self.assertEqual(
                (snapshot["inventory_before"], snapshot["inventory_adopted"]),
                inventory_states(source["inventory_state"]),
            )

    def check_sdk_probes(self, rows):
        """从两种格式的 Parquet 行复核预测、串行退档、跨轮库存和各自的收益与失败归属."""
        # 双格式实际经过 8、6.5、5.6 三次结算. 检查 19 项输入、两份库存、P/C/S 与 H、N 的预测来源.
        decisions = {row["decision_id"]: row for row in rows}
        probes = {row["summary"]["ad_format"]: row for row in rows if row["summary"]["is_probe"]}
        self.assertEqual(set(probes), {"INTER", "REWARDED"})
        for ad_format, row in probes.items():
            summary, snapshot = row["summary"], row["snapshot"]
            features = snapshot["features"]
            self.assertEqual(snapshot["model_version"], "ecpm-v1")
            self.assertEqual(list(features), list(MODEL_FIELDS))
            self.assertTrue(all(value is not None for value in features.values()))
            self.assertEqual(
                (features["country"], features["ad_format"], features["install_days"]), ("US", ad_format, 0)
            )
            self.assertEqual([features[f"ecpm_lag_{i}"] for i in (1, 2, 3)], [5.6, 6.5, 8.0])
            for inventory in (snapshot["inventory_before"], snapshot["inventory_adopted"]):
                self.assertEqual(len(inventory), 11)
                self.assertEqual(inventory[0]["state"], "Ready")
            self.assertAlmostEqual(summary["reference_ecpm"], 5.376059280999263)
            self.assertEqual((summary["ecpm_lag_1"], summary["probe_ecpm"]), (5.6, 7.0))
            high, normal = row["loads"]
            self.assertEqual([high["request"]["actual_tier"], normal["request"]["actual_tier"]], [3, 2])
            self.assertEqual(normal["request"]["load_reason"], "ProbeNormal")
            self.assertEqual(high["result"]["success"], 0)
            for load in row["loads"]:
                self.assertEqual(load["request"]["predicted_value"], summary["reference_ecpm"])

        # 插屏两档失败, 使用旧轮的 Base. 关闭后才到的 0.0052 必须属于原展示, 不能改写下一轮预测输入.
        inter = probes["INTER"]
        (fallback,) = inter["opportunities"]
        self.assertEqual(inter["loads"][1]["result"]["success"], 0)
        self.assertNotEqual(fallback["load_decision_id"], inter["decision_id"])
        self.assertIn(fallback["inventory_load"], decisions[fallback["load_decision_id"]]["loads"])
        self.assertEqual(fallback["inventory_load"]["request"]["actual_tier"], 1)
        self.assertEqual(fallback["stages"][1]["fallback_reason"], "LoadFailed")
        (paid,) = fallback["revenues"]
        self.assertEqual((paid["value"], paid["unit_id"], paid["flag"]), (0.0052, "round-i", "daily"))
        (pending,) = [row for row in rows if row["summary"]["last_probe_result"] == "Fallback"]
        self.assertIsNone(pending["summary"]["ecpm_lag_1"])
        self.assertEqual(pending["snapshot"]["features"]["ecpm_lag_1"], 5.6)
        self.assertFalse(pending["snapshot"]["recent_shows"][0]["settled"])

        # 激励忙碌点击与真正使用 N 的展示各自有独立的机会键. 零元已结算, 后续展示失败只有估值.
        rewarded = probes["REWARDED"]
        busy, shown = rewarded["opportunities"]
        self.assertEqual(busy["stages"][-1]["reject_reason"], "FullScreenBusy")
        self.assertIsNone(busy["failure"])
        self.assertEqual(shown["stages"][1]["is_first_opportunity"], 1)
        self.assertEqual(shown["inventory_load"], rewarded["loads"][1])
        self.assertEqual(shown["inventory_load"]["result"]["success"], 1)
        (zero,) = shown["revenues"]
        self.assertEqual((zero["value"], zero["reward_type"], zero["unit_id"]), (0.0, "revive", "round-r"))
        (recovered,) = [row for row in rows if row["summary"]["last_probe_result"] == "NormalFallback"]
        self.assertEqual(recovered["snapshot"]["recent_shows"][0]["source"], "ProbeNormal")
        self.assertEqual(recovered["snapshot"]["features"]["ecpm_lag_1"], 0.0)
        (failed,) = recovered["opportunities"]
        self.assertEqual((failed["failure"]["is_ready"], failed["failure"]["value"]), (1, 0.007))
        self.assertEqual(failed["revenues"], [])
