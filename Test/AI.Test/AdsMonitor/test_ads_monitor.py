"""用两个虚拟游戏、内存 ADB 响应和本机服务回归 AdsManager 观测台. 测试完全离线."""

from __future__ import annotations

import json
import sys
import threading
import unittest
from http.client import HTTPConnection
from importlib import import_module
from pathlib import Path
from tempfile import TemporaryDirectory
from typing import Any
from unittest.mock import Mock, patch

# 按 start.ps1 执行 Scripts/monitor.py 时的路径导入, 测试结束后其他模块沿用原搜索路径.
ROOT = Path(__file__).resolve().parents[3]
TOOL = ROOT / "Tool" / "AdsMonitor"
SCRIPTS = TOOL / "Scripts"
sys.path.insert(0, str(SCRIPTS))
try:
    monitor = import_module("monitor")
    sessions = import_module("sessions")
    device = import_module("device")
    events = import_module("events")
    analysis = import_module("analysis")
finally:
    sys.path.pop(0)

Row = dict[str, Any]
FIRST = "a" * 32
SECOND = "b" * 32
PACKAGE = "studio.example.racing"
SERIAL = "emulator-9876"


def event(index: int, kind: str, session: str = FIRST, fmt: str = "REWARDED", **data: Any) -> Row:
    """按序号 index、事件 kind、会话 session、格式 fmt 和可选字段 data 生成 SDK v1 记录."""
    return {"SchemaVersion": 1, "SessionId": session, "EventId": f"{session}-E{index}", "Sequence": index,
            "TimestampUtc": 1797010101000 + index, "Format": fmt, "EventType": kind, "Data": data}


def volume(*rows: Row, name: str = "race.jsonl") -> Row:
    """把事件 rows 编成名为 name 的分卷, 采用与浏览器导入相同的文本结构."""
    return {"name": name, "content": "".join(json.dumps(row) + "\n" for row in rows)}


class LocalArchiveTests(unittest.TestCase):
    """验证离线导入时的会话隔离、文件还原、统计和诊断."""

    def setUp(self) -> None:
        """为每个场景分配独立的临时归档, 避免写入用户自己的历史."""
        folder = TemporaryDirectory()
        self.addCleanup(folder.cleanup)
        self.root = Path(folder.name)
        self.observer = sessions.Monitor(self.root)

    def test_split_merge_and_follow_original_ids(self) -> None:
        """两个游戏同批导入, 一轮有重复行、损坏尾行和跨轮复用库存, 只合并同一运行."""
        # 模拟日志先于 JSONL 选择, 第一轮两个分卷逆序, 第二轮广告格式和目标档都不同.
        first = event(1, "DecisionSelected", DecisionId=FIRST + "-D1", TargetTier=7)
        request = event(2, "LoadRequested", LoadId=FIRST + "-L2", LoadDecisionId=FIRST + "-D1")
        current = event(3, "DecisionSelected", DecisionId=FIRST + "-D3", TargetTier=3)
        show = event(4, "ShowRequested", DecisionId=FIRST + "-D3", LoadDecisionId=FIRST + "-D1",
                     ShowId=FIRST + "-S4", LoadId=FIRST + "-L2", Placement="RetryLap")
        other = event(1, "DecisionSelected", SECOND, "APPOPEN", DecisionId=SECOND + "-D1")
        bad = volume(first, request)
        bad["content"] += '{"Data":'
        log = {"name": "mixed.log", "content": f"[AdsManager] event=ls_ad_decision decision={FIRST}-D1\n"
               f"[AdsManager] event=ls_ad_snapshot decision={FIRST}-D1\n"
               f"[AdsManager] event=ls_ad_decision decision={SECOND}-D1"}
        files = [log, volume(request, current, show), bad, volume(other, name="words.jsonl")]
        result = sessions.import_records(self.root, files, {})

        # 重开归档后依据 SDK Sequence 恢复顺序, 旧库存只增加首次决策的发单数.
        self.assertEqual(2, len(result))
        views = {row["session"]: self.observer.snapshot(row["id"]) for row in result}
        view = views[FIRST]
        self.assertEqual([1, 2, 3, 4], [row["Sequence"] for row in view["events"]])
        self.assertEqual((1, 1), (view["duplicates"], view["invalid"]))
        self.assertEqual([1, 0], [row["loads"] for row in view["decisions"]])
        self.assertEqual([0, 1], [row["shows"] for row in view["decisions"]])
        self.assertEqual(["paired", "missing"], [row["pairing"] for row in view["decisions"]])
        self.assertEqual("missing", views[SECOND]["decisions"][0]["pairing"])
        self.assertEqual(["APPOPEN"], list(views[SECOND]["formats"]))
        self.assertEqual(2, len(self.observer.history()))

    def test_foreign_run_cannot_fill_a_missing_receipt(self) -> None:
        """即使同名日志含其他游戏的调用, 完整 ID 也优先于文件名."""
        files = [volume(event(1, "DecisionSelected", DecisionId=FIRST + "-D1")),
                 {"name": "race.log", "content": f"[AdsManager] event=ls_ad_snapshot decision={SECOND}-D1"}]
        first, other = sessions.import_records(self.root, files, {})
        # 同一批里的陌生调用可独立检查, 不把它补成第一轮的成功或失败证据.
        self.assertEqual((FIRST, 0), (first["session"], first["logs"]))
        self.assertEqual((SECOND, 1), (other["session"], other["logs"]))
        self.assertEqual("unknown", self.observer.snapshot(first["id"])["decisions"][0]["pairing"])

    def test_log_only_windows_encoding_and_privacy(self) -> None:
        """无手机且只有 PowerShell 文本时, 保留可见回调和故障, 收入及缺少的点位仍未知."""
        # 将 Unity 普通日志、模拟回调和错误混合, 另一个文件来自不同游戏.
        raw = ("I Unity : scene loaded\n[AdsManager] 展示反馈, format=INTER, id=unit, placement=Exit.\n"
               "[AdsManager] 收到收益回调, format=INTER, USD=0.30, api_key=privatevalue\n"
               "[AdsManager] [WARN] event=ls_ad_request 投递失败.\n")
        files = [{"name": "race.txt", "content": raw.encode("utf-16")},
                 {"name": "words.log", "content": "[AdsManager] 发起 MAX SDK 初始化."}]
        records = sessions.import_records(self.root, files, {})
        self.assertEqual(2, len(records))
        view = self.observer.snapshot(next(r["id"] for r in records if r["label"] == "race.txt"))
        self.assertEqual(3, len(view["logs"]))
        self.assertEqual({"shown": 1, "revenue": 1}, view["callbacks"])
        self.assertNotIn("privatevalue", json.dumps(view))
        self.assertIsNone(view["metrics"]["revenue"])
        self.assertTrue(all(p["seen"] is None and p["expected"] is None for p in view["points"]))

    def test_max_native_format_errors_keep_their_original_indices(self) -> None:
        """同一批原生格式错误只生成一项诊断, 逐条复盘和其他真实错误仍独立可查."""
        # 按真机顺序还原 Analytics 初始化、MAX 九条同类错误与一次 Banner 失败.
        prefix = "1797921953.616 24604 24604 E AppLovinSdk: [AppLovinSdk] Unknown ad format: "
        raw = ["I FA : App measurement initialized, version: 198006", *([prefix + "REWARDED_INTER"] * 9),
               "W Unity : [AdsManager] MAX Banner 加载失败, id=bn, code=NetworkError.",
               prefix + "REWARDED_INTER_OTHER", "E Unity : [AdsManager] [AppLovinSdk] Unknown ad format: REWARDED_INTER",
               "E AppLovinSdk: [AppLovinCommunicator] Attempting to re-subscribe subscriber (12) to topic (max_revenue_events)"]
        record = sessions.import_records(self.root, [{"name": "max.log", "content": "\n".join(raw)}], {})[0]
        view = self.observer.snapshot(record["id"])

        # 保留九条原始 E 级记录, 相似名称和游戏自身的错误不能混入 MAX 分组或伪造加载结果.
        self.assertEqual(raw, [line["line"] for line in view["logs"]])
        legacy = [i for i, line in enumerate(view["logs"]) if line["maxIssue"] == "REWARDED_INTER"]
        self.assertEqual(list(range(1, 10)), legacy)
        self.assertEqual(12, sum(line["level"] == "E" for line in view["logs"]))
        self.assertEqual({"banner_failed": 1}, view["callbacks"])
        checks = {entry["title"]: entry["detail"] for entry in view["checks"]}
        self.assertIn("9 条", checks["MAX 格式解析"])
        self.assertIn("1 次重复订阅", checks["MAX 收益订阅"])
        self.assertIn("2 条", checks["其他错误日志"])

        # 旧日志只有通用网络错误码, 不能推断具体的 DNS 故障或 Firebase 已接收业务事件.
        platforms = {item["name"]: item for item in view["platforms"]}
        self.assertEqual("Analytics 已初始化", platforms["Firebase"]["status"])
        self.assertFalse(view["receipts"])
        self.assertEqual(("网络错误", 10), (platforms["Banner"]["status"], platforms["Banner"]["index"]))

    def test_max_postback_cache_and_vungle_placement(self) -> None:
        """用同一进程的启动、加载与渠道反馈验证原生日志去向和证据索引."""
        # 首次启动缺少回传文件, 其后 MAX 就绪且 Banner 加载成功. 后来的渠道尺寸提示不能覆盖实际加载结果.
        queue = "1798117576.525 17599 18079 E AppLovinSdk: [PersistentPostbackQueueSaveTask] Postbacks queue file does not exist."
        placement = ("1798117680.094 17599 17599 E AppLovinSdk: [VungleMediationAdapter] "
                     "Please use a Vungle inline placement ID in order to use Vungle adaptive ads")
        lines = [queue, "I Unity : [AdsManager] MAX SDK 已就绪, country=US.",
                 "I Unity : [AdsManager] MAX Banner 加载成功, id=bn.", placement]
        archive = sessions.import_records(self.root, [{"name": "native.log", "content": "\n".join(lines)}], {})[0]
        view = self.observer.snapshot(archive["id"])
        checks = {item["title"]: item for item in view["checks"]}

        # 首条索引为 0 也可以直接回查. 归档重开及纯日志导出保留两个 E, 同一错误只解释一次.
        self.assertEqual(("quiet", 0), (checks["MAX 回传队列"]["tone"], checks["MAX 回传队列"]["log"]))
        self.assertEqual(("warn", 3), (checks["Vungle 自适应 Banner"]["tone"], checks["Vungle 自适应 Banner"]["log"]))
        self.assertNotIn("SDK 错误日志", checks)
        self.assertNotIn("其他错误日志", checks)
        self.assertEqual([queue, placement], [row["line"] for row in view["logs"] if row["level"] == "E"])
        self.assertEqual(lines, monitor.export_file(view, "logs")[0].decode().splitlines())
        self.assertEqual("BANNER", view["logs"][3]["format"])
        self.assertEqual("已加载", view["platforms"][-1]["status"])
        self.assertEqual({"banner_loaded": 1}, view["callbacks"])
        self.assertFalse(view["receipts"])
        self.assertFalse(view["loads"])

    def test_max_postback_repeated_and_unrelated_errors(self) -> None:
        """相似文本、写入异常和重复缺失的处理不同, 其他来源的错误保留原级别."""
        # 模拟原生文件缺失两次, 夹入真实写入错误、不同组件、级别和游戏转述, 最后一个诊断指向第二次缺失.
        prefix = "E AppLovinSdk: [PersistentPostbackQueueSaveTask] "
        missing = prefix + "Postbacks queue file does not exist."
        lines = [missing, prefix + "Failed to save postbacks queue file.", prefix + "Postbacks queue file has no content.",
                 missing.replace("E AppLovinSdk:", "E Unity : [AdsManager]"), missing.replace("Task]", "TaskOther]"),
                 missing.replace("E AppLovinSdk:", "F AppLovinSdk:"), missing + " Permission denied", missing]
        view = analysis.analyze([], lines)
        checks = {item["title"]: item for item in view["checks"]}

        # 多次缺失需要复核. 文件为空、无权限等其余错误仍计入异常, 不能伪造有广告加载或回调.
        self.assertEqual(("warn", 7), (checks["MAX 回传队列"]["tone"], checks["MAX 回传队列"]["log"]))
        self.assertIn("2 次", checks["MAX 回传队列"]["detail"])
        self.assertEqual("bad", checks["其他错误日志"]["tone"])
        self.assertIn("6 条", checks["其他错误日志"]["detail"])
        self.assertFalse(view["feedback"])

    def test_banner_network_diagnostic_and_recovery(self) -> None:
        """单独呈现 Banner 网络故障, 后续成功时状态和点击目标都切换到最新回调."""
        # 模拟新版适配器提供的脱敏原因. 失败之后排队本身不代表恢复.
        lines = ["W Unity : [AdsManager] MAX Banner 加载失败, id=bn, code=NetworkError, reason=DNS, latencyMs=40031.",
                 "I Unity : [AdsManager] 安排 Banner 网络重试, id=bn, attempt=1, delaySeconds=2."]
        view = analysis.analyze([], lines)
        state = next(item for item in view["platforms"] if item["name"] == "Banner")
        self.assertEqual(("DNS 解析失败", "bad", 0), (state["status"], state["tone"], state["index"]))

        # 重试实际加载成功才解除故障状态, 仍需独立的展示及收益证据.
        lines.append("I Unity : [AdsManager] MAX Banner 加载成功, id=bn.")
        recovered = analysis.analyze([], lines)
        state = next(item for item in recovered["platforms"] if item["name"] == "Banner")
        self.assertEqual(("已加载", "ok", 2), (state["status"], state["tone"], state["index"]))
        self.assertEqual({"banner_failed": 1, "banner_retry": 1, "banner_loaded": 1}, recovered["callbacks"])
        self.assertEqual(0, recovered["banner"])

    def test_banner_visibility_follows_the_view_not_late_revenue(self) -> None:
        """按真机顺序重放先首载、后显示、停止刷新、隐藏和迟到回调, 状态指向最近显隐指令."""
        # 视图创建后 MAX 先暂停刷新. 隐藏期间也能返回加载与收益, 不能推断此时已显示或已投递收入.
        manager = "D AppLovinSdk: [MaxUnityAdManager] "
        callback = "I Unity : Debug [AppLovin MAX] Invoking event: OnBannerAd"
        logs = [manager + 'Creating BANNER with ad unit id "bn"',
                manager + 'Stopping BANNER auto refresh for ad unit identifier "bn"',
                manager + 'Hiding BANNER with ad unit id "bn"',
                callback + "LoadedEvent. Params: bn, revenue: 0.1, latency: 42",
                callback + "RevenuePaidEvent. Params: bn, revenue: 0.1, latency: 42"]
        hidden = analysis.analyze([], logs)
        self.assertEqual(("已隐藏", 2), (hidden["platforms"][-1]["status"], hidden["platforms"][-1]["index"]))
        self.assertEqual([4], hidden["revenuePoints"][0]["feedback"])
        self.assertEqual(0, hidden["banner"])

        # 用截图中实际打印的两组操作. 刷新通知应保留原显隐行号, 便于从状态条直接定位.
        logs.extend([manager + 'Showing BANNER with ad unit id "bn"',
                     manager + 'Starting BANNER auto refresh for ad unit identifier "bn"'])
        shown = analysis.analyze([], logs)["platforms"][-1]
        self.assertEqual(("已显示", 5), (shown["status"], shown["index"]))
        logs.extend([logs[1], logs[2], logs[3], logs[4]])
        view = analysis.analyze([], logs)
        self.assertEqual(("已隐藏", 8), (view["platforms"][-1]["status"], view["platforms"][-1]["index"]))
        self.assertEqual([4, 10], view["feedback"]["banner_revenue"])
        self.assertFalse(view["receipts"])

    def test_banner_receipt_without_native_view_logs(self) -> None:
        """重放真机仅有客户端调用记录的情形, 收益可用于定位 Banner, 显隐和初始化各自保留原始证据."""
        # 隔离版从游戏入口启动, 记录了 Firebase 出口, 没有 MAX 原生视图或 FA 初始化日志.
        source = "I Unity : [AdsManager] [UnityFirebaseReporter.cs:101] Firebase event="
        decision = source + f"ls_ad_decision, ad_format=INTER, decision_id={FIRST}-D3, 客户端调用完成."
        banner = source + "ad_impression, ad_format=BANNER, 客户端调用完成."
        view = analysis.analyze([], [decision, banner])
        states = {item["name"]: item for item in view["platforms"]}
        self.assertEqual(("已见客户端调用", 0), (states["Firebase"]["status"], states["Firebase"]["index"]))
        self.assertEqual(("已见实收记录", 1), (states["Banner"]["status"], states["Banner"]["index"]))
        self.assertFalse(view["feedback"])
        self.assertEqual(1, view["banner"])

        # 单独出现 MAX 收益回调时只能确认平台反馈. 后续显隐、失败及初始化应优先, 迟到的实收不能清除故障.
        revenue = "I Unity : Debug [AppLovin MAX] Invoking event: OnBannerAdRevenuePaidEvent. Params: bn"
        native = analysis.analyze([], [revenue])
        self.assertEqual("已见收益回调", native["platforms"][-1]["status"])
        self.assertEqual(0, native["banner"])
        hidden = 'D AppLovinSdk: [MaxUnityAdManager] Hiding BANNER with ad unit id "bn"'
        lines = [decision, banner, "I FA : App measurement initialized", hidden, banner]
        observed = analysis.analyze([], lines)["platforms"]
        self.assertEqual("Analytics 已初始化", observed[1]["status"])
        self.assertEqual(("已隐藏", 3), (observed[-1]["status"], observed[-1]["index"]))
        lines.extend(["W Unity : [AdsManager] MAX Banner 加载失败, id=bn, code=NetworkError.", revenue, banner])
        self.assertEqual("网络错误", analysis.analyze([], lines)["platforms"][-1]["status"])

        # 失败的调用和其他格式的实收均不能证明 Banner 已收款.
        ignored = [banner.replace("客户端调用完成", "客户端调用失败"), banner.replace("BANNER", "INTER")]
        self.assertEqual("未观测", analysis.analyze([], ignored)["platforms"][-1]["status"])

    def test_unity_callback_allowlist_and_log_round_trip(self) -> None:
        """筛选 Unity MAX 明确回调, 敏感字段和加载估值不落盘, 完整报告重开仍保留回调时序."""
        prefix = "1797924139.539 32324 32719 I Unity : Debug [AppLovin MAX] Invoking event: "
        # 仅允许收益回调的金额, 含科学计数法. 失败保留代码和 DNS 分类, 丢弃原始响应、地址及自定义参数.
        payload = ". Params: 0123456789abcdef, [AdInfo adUnitIdentifier: bn, creativeIdentifier: private-secret, "
        raw = [prefix + "OnInterstitialLoadedEvent" + payload + "revenue: 12.34, latency: 165]",
               prefix + "OnBannerAdRevenuePaidEvent" + payload + "revenue: 5.4E-05, latency: 40]",
               prefix + 'OnBannerAdLoadFailedEvent. Params: bn, [ErrorInfo code: NetworkError, '
                        'message: Unable to resolve host "private-secret", latency: 40031]',
               prefix + "OnBannerAdReviewCreativeIdGeneratedEvent" + payload,
               "I Unity : private-secret"]
        record = sessions.import_records(self.root, [{"name": "app.log", "content": "\n".join(raw)}], {})[0]
        view = self.observer.snapshot(record["id"])
        saved = (self.root / record["id"] / "sdk.log").read_text(encoding="utf-8")
        self.assertNotIn("private-secret", saved)
        self.assertNotIn("12.34", saved)
        self.assertIn("5.4E-05", saved)
        self.assertEqual(["loaded", "revenue", "load_failed"], [entry["maxEvent"] for entry in view["logs"]])
        self.assertEqual("DNS 解析失败", view["platforms"][-1]["status"])

        # 从完整报告导入时再次执行白名单裁剪, 不重复附加字段也不能丢失原始金额.
        body, _, name = monitor.export_file(view, "json")
        copied = sessions.import_records(self.root, [{"name": name, "content": body}], {})[0]
        self.assertEqual(view["logs"], self.observer.snapshot(copied["id"])["logs"])

    def test_max_init_key_hidden_for_new_and_existing_logs(self) -> None:
        """模拟新版采集与旧版日志重开, 覆盖 MAX 初始化参数的特殊密钥写法."""
        # 先通过正式导入路径验证落盘前已遮盖密钥.
        raw = "D AppLovinSdk: [AppLovinSdkInitializationConfiguration] Initializing with key: sample-secret"
        record = sessions.import_records(self.root, [{"name": "max.log", "content": raw}], {})[0]
        log = self.root / record["id"] / "sdk.log"
        self.assertNotIn("sample-secret", log.read_text(encoding="utf-8"))

        # 用原始文本模拟历史文件, 页面和导出的日志都必须经过同一套脱敏规则.
        log.write_text(raw, encoding="utf-8")
        view = self.observer.snapshot(record["id"])
        self.assertIn("[已隐藏]", view["logs"][0]["line"])
        self.assertNotIn(b"sample-secret", monitor.export_file(view, "logs")[0])

    def test_json_export_round_trip_without_device(self) -> None:
        """导出后导入同一份完整报告, 只信任原始证据并重新计算统计."""
        row = event(1, "LoadRequested", LoadId=FIRST + "-L1")
        entry = {"name": "race.log", "content": f"[AdsManager] event=ls_ad_request load={FIRST}-L1"}
        result = sessions.import_records(self.root, [volume(row), entry], {"package": PACKAGE})[0]
        view = self.observer.snapshot(result["id"])
        # 模拟报告里的旧聚合值不再适用, 重新导入必须基于原始记录计算.
        view["metrics"]["requests"] = 999
        payload, _, name = monitor.export_file(view, "json")
        with patch.object(device, "_command", side_effect=AssertionError("离线导入不应访问设备.")):
            copy = sessions.import_records(self.root, [{"name": name, "content": payload}], {})[0]
        self.assertNotEqual(result["id"], copy["id"])
        self.assertEqual(PACKAGE, copy["package"])
        reloaded = self.observer.snapshot(copy["id"])
        self.assertEqual(1, reloaded["metrics"]["requests"])
        self.assertEqual(view["logs"], reloaded["logs"])
        for kind in ("events", "logs", "markdown"):
            self.assertTrue(monitor.export_file(reloaded, kind)[0])

    def test_rejects_invalid_files_and_isolates_damaged_history(self) -> None:
        """空文件、无效版本或受损索引不能损坏其他会话."""
        wrong = {**event(1, "LoadFailed"), "SchemaVersion": 2}
        for sample in (volume(wrong), {"name": "game.log", "content": "I Unity: hello"},
                       {"name": "game.json", "content": "{}"}):
            with self.assertRaises(ValueError):
                sessions.import_records(self.root, [sample], {})
        self.assertEqual([], self.observer.history())
        # 一个正常会话和一个损坏会话并存, 历史页仍能打开正常会话.
        sessions.import_records(self.root, [volume(event(1, "ShowClicked"))], {})
        broken = self.root / FIRST
        broken.mkdir()
        (broken / "meta.json").write_text("{}", encoding="utf-8")
        self.assertEqual(1, len(self.observer.history()))
        with self.assertRaises(ValueError):
            self.observer.snapshot("../example")

    def test_malformed_line_does_not_consume_good_neighbors(self) -> None:
        """跳过坏行、非有限数值和非法 Unicode, 未知的新事件仍可查看."""
        valid = volume(event(1, "NewFutureEvent"))["content"].encode()
        tail = volume(event(3, "LoadSucceeded"))["content"].encode()
        data = valid + b'{"broken":\n' + valid.replace(b'{}', b'{"ValueUsd":NaN}')
        data += valid.replace(b'{}', b'{"Name":"\\ud800"}') + tail
        rows, invalid = events.decode_events(data)
        self.assertEqual((2, 3), (len(rows), invalid))
        self.assertEqual("warn", analysis.analyze(rows, [], invalid)["checks"][0]["tone"])


class AnalysisTests(unittest.TestCase):
    """验证 SDK 七点位和展示收益的本地统计约定."""

    def test_local_files_diagnosis_uses_runtime_evidence(self) -> None:
        """同版本正式包和观测包使用运行时配置区分, 旧包的 MAX 回调或普通日志不能代替实际开关."""
        # 旧包只有 MAX 就绪和收益, 明细开关未知. 无关组件打印的命令也不能充当 SDK 证据.
        ready = "I Unity : [AdsManager] [MaxSdkLifecycle.cs:140] MAX SDK 已就绪, country=US."
        instruction = "I Unity : [AdsManager] 调试请设置 Tracking.LocalFiles=True."
        legacy = analysis.analyze([], [ready, instruction])
        self.assertEqual("unknown", legacy["localFiles"])
        self.assertFalse(legacy["decisions"])

        # 正式包明确关闭时给出安装观测包的入口, 同进程重新初始化后采用最后一次实际配置.
        source = "I Unity : [AdsManager] [AdTrackingFactory.cs:112] 本地明细, Tracking.LocalFiles="
        disabled = source + "False."
        enabled = source + "True."
        release = analysis.analyze([], [disabled, ready])
        self.assertEqual("disabled", release["localFiles"])
        self.assertIn("已关闭", release["checks"][0]["detail"])
        monitor_view = analysis.analyze([], [disabled, enabled, ready])
        self.assertEqual("enabled", monitor_view["localFiles"])
        self.assertFalse(monitor_view["decisions"])

        # 已启用的记录仍然可能创建或写入失败. 真正收到分卷以后, 按原始决策显示, 保留异常线索.
        create_error = "W Unity : [AdsManager] 创建本地采集器失败, 继续初始化广告."
        write_error = "W Unity : [AdsManager] 事件记录不完整, dropped=2, 写入失败, directory=AdsTracking."
        for error in (create_error, write_error):
            failed = analysis.analyze([], [enabled, error])
            self.assertEqual("failed", failed["localFiles"])
            self.assertEqual("bad", failed["checks"][0]["tone"])
        rows = [event(1, "DecisionSelected", DecisionId=f"{FIRST}-D3", fmt="INTER")]
        recovered = analysis.analyze(rows, [enabled, write_error])
        self.assertEqual(1, len(recovered["decisions"]))
        self.assertTrue(any(item["title"] == "采集异常" for item in recovered["checks"]))

    def test_log_feedback_is_not_a_client_receipt(self) -> None:
        """全屏平台回调和主线程反馈错时到达, 同格式同阶段只统计一次, 未见投递记录时调用数保持未知."""
        # MAX 先发出展示和收益, Unity 主线程后续原样转发. 另一个格式只有 AdsManager 回调.
        prefix = "I Unity : Debug [AppLovin MAX] Invoking event: OnRewardedAd"
        logs = [prefix + stage + "Event." for stage in ("Loaded", "Displayed", "RevenuePaid", "Clicked", "ReceivedReward", "Hidden")]
        logs.extend(["[AdsManager] 收到收益回调, format=REWARDED, USD=0.0069.",
                     "[AdsManager] 展示反馈, format=REWARDED, id=rv.", "[AdsManager] 展示反馈, format=INTER, id=in."])
        view = analysis.analyze([], logs)
        points = {item["name"]: item for item in view["points"]}
        self.assertEqual([0], points["ls_ad_load"]["feedback"])
        self.assertEqual([1, 8], points["ls_ad_opportunity"]["feedback"])
        self.assertEqual([2], points["ad_impression"]["feedback"])
        self.assertEqual([4], view["feedback"]["reward"])
        self.assertTrue(all(p["seen"] is None and p["expected"] is None for p in view["points"]))
        self.assertIsNone(view["metrics"]["revenue"])
        self.assertFalse(view["receipts"])

    def test_banner_and_threshold_receipts_are_separate(self) -> None:
        """同名实收按格式归类, 补充收入逐笔记录, 达标事件只承认明确的客户端日志."""
        # 全屏单笔和 Banner 单笔都不足一美分. SDK 的补充点位与 FA 记录是两处观察, 不能重复计数.
        logs = [f"[AdsManager] event=ad_impression ad_format=REWARDED ad_unique_id={FIRST}-L1",
                "[AdsManager] event=ad_impression ad_format=BANNER",
                "[AdsManager] event=Ad_Impression_Revenue ad_format=REWARDED",
                "V FA : Logging event (FE): Ad_Impression_Revenue, Bundle[{ad_format=REWARDED}]",
                "V FA : Logging event (FE): Ad_Impression_Revenue, Bundle[{ad_format=BANNER}]",
                "V FA : Logging event (FE): Total_Ads_Revenue_001, Bundle[{currency=USD,value=0.011}]"]
        view = analysis.analyze([], logs)
        self.assertEqual([0], view["points"][-1]["logs"])
        self.assertEqual([[1], [2, 4], [5]], [item["logs"] for item in view["revenuePoints"]])
        self.assertEqual(1, view["banner"])
        self.assertEqual(2, view["receipts"]["ad_impression"])
        self.assertIsNone(view["metrics"]["revenue"])

        # 仅有实收或补充点位时, 既不猜历史余额也不推定阈值事件已发送.
        self.assertIsNone(analysis.analyze([], logs[:-1])["revenuePoints"][-1]["seen"])

    def test_partial_firebase_overlap_keeps_other_loads(self) -> None:
        """同名点位一笔被两端同时记录, 另一笔只有 FA, 仍按两条独立加载核对."""
        requests = [event(i, "LoadRequested", LoadId=f"{FIRST}-L{i}") for i in (1, 2)]
        logs = [f"V FA : Logging event (FE): ls_ad_request, Bundle[{{ad_unique_id={FIRST}-L{i}}}]" for i in (1, 2)]
        logs.append(f"[AdsManager] event=ls_ad_request load={FIRST}-L1")
        point = next(row for row in analysis.analyze(requests, logs)["points"] if row["name"] == "ls_ad_request")
        self.assertEqual((2, "paired", [1, 2]), (point["seen"], point["status"], point["logs"]))

    def test_default_reporter_receipts_use_the_real_event_keys(self) -> None:
        """用 UnityFirebaseReporter 的实际日志布局核对七点位, 验证同名 Banner 调用独立于全屏的配对."""
        # 先缺货被拒, 再用已加载的库存展示并获得收益. 机会用逐条 EventId, 失败和收入取不同的主键.
        decision = FIRST + "-D1"
        load = FIRST + "-L2"
        rejected = FIRST + "-S3"
        show = FIRST + "-S4"
        rows = [event(1, "DecisionSelected", DecisionId=decision), event(2, "LoadRequested", LoadId=load),
                event(3, "ShowRejected", ShowId=rejected, RejectReason="NoInventory"),
                event(4, "LoadSucceeded", LoadId=load), event(5, "ShowSucceeded", ShowId=show, LoadId=load),
                event(6, "RevenuePaid", ShowId=show, LoadId=load, RevenueId=FIRST + "-R5", RevenueUsd=0.006)]
        entries = [f"ls_ad_decision, ad_format=REWARDED, decision_id={decision}",
                   f"ls_ad_snapshot, decision_id={decision}", f"ls_ad_request, ad_unique_id={load}",
                   f"ls_fail_display, show_id={rejected}", f"ls_ad_opportunity, show_id={rejected}, event_id={FIRST}-E3",
                   f"ls_ad_load, ad_unique_id={load}", f"ls_ad_opportunity, show_id={show}, event_id={FIRST}-E5",
                   f"ad_impression, ad_format=REWARDED, ad_unique_id={load}, show_id={show}, revenue_id={FIRST}-R5",
                   "ad_impression, ad_format=BANNER"]
        source = "I Unity : [AdsManager] [2026-12-22 15:27:56] [UnityFirebaseReporter.cs:98] Firebase event="
        logs = events.sdk_lines("\n".join(source + entry + ", 客户端调用完成." for entry in entries).encode())
        view = analysis.analyze(rows, logs)

        # 完整标识在中文尾注之前结束, 逐条消费机会和收入, 额外的 Banner 不能把全屏判成重复.
        self.assertEqual(7, len(view["points"]))
        self.assertTrue(all(item["status"] == "paired" for item in view["points"]))
        self.assertEqual("paired", view["decisions"][0]["pairing"])
        self.assertEqual([7], view["points"][-1]["logs"])
        self.assertEqual([8], view["revenuePoints"][0]["logs"])

    def test_late_zero_pending_duplicate_and_unmatched(self) -> None:
        """先正常关闭, 再收到首笔零价和重复收益, 另两次分别实收和待结算."""
        rows = [event(1, "ShowSucceeded", ShowId="one"), event(2, "ShowClosed", ShowId="one"),
                event(3, "RevenuePaid", ShowId="one", RevenueId="r1", RevenueUsd=0),
                event(4, "RevenuePaid", ShowId="one", RevenueId="r2", RevenueUsd=1),
                event(5, "ShowSucceeded", ShowId="two", IsFallback=True),
                event(6, "RevenuePaid", ShowId="two", RevenueId="r3", RevenueUsd=0.01),
                event(7, "ShowSucceeded", ShowId="three"), event(8, "RewardReceived", ShowId="three"),
                event(9, "RewardReceived", ShowId="three"), event(10, "RevenueUnmatched", RevenueUsd=7),
                event(11, "RevenuePaid", ShowId="old", RevenueId="r4", RevenueUsd=10)]
        view = analysis.analyze(rows, [])
        metrics = view["metrics"]
        # 真实零价进入分母, 迟到且缺原展示及未归属不进入本轮实收. 重复奖励只计一次.
        self.assertEqual((2, 1, 1, 1), (metrics["settled"], metrics["zeros"], metrics["pending"], metrics["late"]))
        self.assertEqual((0.01, 5, 1, 1), (metrics["revenue"], metrics["ecpm"], metrics["rewards"], metrics["fallbacks"]))
        self.assertTrue(any(c["tone"] == "bad" and c["tab"] == "shows" for c in view["checks"]))

    def test_equal_counts_with_different_load_ids(self) -> None:
        """连续两次请求只收到第一笔的两份调用记录, 总数相等仍应定位第二笔."""
        rows = [event(i, "LoadRequested", LoadId=f"{FIRST}-L{i}") for i in (1, 2)]
        line = f"[AdsManager] event=ls_ad_request load={FIRST}-L1"
        view = analysis.analyze(rows, [line, line])
        point = next(item for item in view["points"] if item["name"] == "ls_ad_request")
        self.assertEqual((2, 2, [1], "different"), (point["expected"], point["seen"], point["missing"], point["status"]))

    def test_firebase_native_and_receiver_have_independent_evidence(self) -> None:
        """同一笔事件在 FA 和游戏接收器均打印时只计一次, 纯平台消息可独立使用."""
        request = event(1, "LoadRequested", LoadId=FIRST + "-L1")
        native = f"V FA : Logging event (FE): ls_ad_request, Bundle[{{ad_unique_id={FIRST}-L1, ad_format=INTER}}]"
        receiver = f"[AdsManager] event=ls_ad_request load={FIRST}-L1"
        for lines in ([native], [native, receiver]):
            view = analysis.analyze([request], lines)
            self.assertEqual(1, view["receipts"]["ls_ad_request"])
        self.assertFalse(events.log_record("V FA : Logging event (FE): ad_impression, Bundle[{}]")["name"])

    def test_show_failure_and_banner_boundary(self) -> None:
        """无库存和平台失败映射失败详情, 全屏忙只记机会, Banner 与补充收益独立."""
        rows = [event(1, "ShowRejected", ShowId="busy", RejectReason=1),
                event(2, "ShowRejected", ShowId="missing", RejectReason=0),
                event(3, "ShowFailed", ShowId="platform"), event(4, "ShowClicked", ShowId="click")]
        logs = ["[AdsManager] event=ad_impression format=BANNER", "[AdsManager] event=Ad_Impression_Revenue"]
        view = analysis.analyze(rows, logs)
        expected = {item["name"]: item["expected"] for item in view["points"]}
        self.assertEqual((3, 2, 0), (expected["ls_ad_opportunity"], expected["ls_fail_display"], expected["ad_impression"]))
        self.assertEqual(1, view["banner"])
        self.assertIsNone(view["metrics"]["revenue"])


class DeviceTests(unittest.TestCase):
    """用固定命令响应覆盖目标选择、游标、断开重试和进程切换."""

    def setUp(self) -> None:
        """模拟两款游戏和一个被授权的设备, 阻止真实 ADB 访问."""
        fake = patch.object(device, "_command")
        self.command = fake.start()
        self.addCleanup(fake.stop)
        self.command.side_effect = [f"{SERIAL} device model:Test_Device\n".encode(), b"versionCode=7 versionName=1.2"]
        self.app = device.AndroidApp(SERIAL, PACKAGE)
        self.command.reset_mock(side_effect=True)

    def test_only_selected_package_and_launcher(self) -> None:
        """已记录的游戏优先, 仅允许重启本包的启动入口."""
        self.command.side_effect = [f"package:abc.def\npackage:{PACKAGE}\n".encode(),
                                    f"/sdcard/Android/data/{PACKAGE}/files/AdsTracking".encode()]
        self.assertEqual({"package": PACKAGE, "has_data": True}, device.packages(SERIAL)[0])
        with self.assertRaises(ValueError):
            device.validate_target(SERIAL, "com.demo game")
        # 系统返回其他包时应拒绝重启. 返回正确入口后再核实没有清理应用数据的命令.
        self.command.side_effect = [b"other.game/.Main", f"{PACKAGE}/.Main".encode(), b"Starting"]
        with self.assertRaises(device.DeviceError):
            self.app.restart()
        self.app.restart()
        self.assertEqual(("-s", SERIAL, "shell", "am", "start", "-S", "-n", PACKAGE + "/.Main"), self.command.call_args.args)
        self.assertEqual(93784, device.elapsed_seconds("1-02:03:04"))

    def test_logcat_overlap_pid_and_repeated_lines(self) -> None:
        """同毫秒的重复调用按次数保留, 忽略轮询重叠和其他进程."""
        self.app.pid = "70"
        raw = b"1797010101.001 70 700 I Unity : [AdsManager] event=ls_ad_load\n"
        other = raw.replace(b" 70 ", b" 80 ")
        self.command.side_effect = [raw + other, raw * 2, raw * 2]
        self.assertEqual(1, len(self.app.logs()))
        self.assertEqual(1, len(self.app.logs()))
        self.assertEqual([], self.app.logs())
        self.assertIn("--pid=70", self.command.call_args.args)

    def test_byte_cursor_handles_disconnect_and_partial_utf8(self) -> None:
        """第二卷传输中断后重读首卷, 多字节字符拆分时只交付完整行."""
        first = (json.dumps(event(1, "ShowRequested", Placement="结算"), ensure_ascii=False) + "\n").encode()
        second = volume(event(2, "ShowClosed"))["content"].encode()
        cut = first.index("结".encode()) + 1
        sizes = [("first", cut, 1), ("second", len(second), 1)]
        with patch.object(self.app, "volumes", return_value=sizes):
            self.command.side_effect = [first[:cut], device.DeviceError("USB 断开."), first[:cut], second, first[cut:]]
            with self.assertRaises(device.DeviceError):
                self.app.changes()
            self.assertEqual({}, self.app.offsets)
            # 恢复时仅第二卷已有整行, 第一卷到第三轮末尾才补齐.
            self.assertEqual([2], [item["Sequence"] for item in self.app.changes()[0]])
            sizes[0] = ("first", len(first), 1)
            rows, invalid = self.app.changes()
            self.assertEqual((1, 0, "结算"), (len(rows), invalid, rows[0]["Data"]["Placement"]))
            self.assertEqual(([], 0), self.app.changes())

    def test_pid_rotation_captures_tail_and_never_launches_game(self) -> None:
        """等待游戏启动, 退出前补入末行, 新 PID 独立归档. 监控本身不会主动启动应用."""
        with TemporaryDirectory() as directory:
            observer = sessions.Monitor(Path(directory))
            self.app.process = Mock(side_effect=["", "90", "91", ""])
            self.app.changes = Mock(side_effect=[([event(1, "LoadRequested", LoadId="l")], 0),
                                                 ([event(2, "LoadSucceeded", LoadId="l")], 0),
                                                 ([event(1, "ShowRequested", SECOND, ShowId="s")], 0), ([], 0)])
            self.app.logs = Mock(return_value=[])
            self.command.side_effect = [b"1797010101", b"90 00:01", b"1797010102", b"91 00:01"]
            observer._poll(self.app)
            self.assertEqual("waiting", observer.status()["state"])
            observer._poll(self.app)
            observer._poll(self.app)
            observer._poll(self.app)
            entries = observer.history()
            self.assertEqual({FIRST: 2, SECOND: 1}, {row["session"]: row["events"] for row in entries})
            self.assertTrue(all(row["closed"] for row in entries))
            self.assertTrue(all("am" not in call.args for call in self.command.call_args_list))
            self.assertTrue(observer.status()["saved"])

    def test_device_history_reuses_only_identical_snapshots(self) -> None:
        """重复读取同一游戏的相同分卷时复用归档, 新事件出现后保留两份可比较的记录."""
        with TemporaryDirectory() as directory, patch.object(sessions, "AndroidApp", return_value=self.app):
            observer = sessions.Monitor(Path(directory))
            request = event(1, "LoadRequested", LoadId="a")
            success = event(2, "LoadSucceeded", LoadId="a")
            # 先读取两次同一个文件, 再追加一条结果. 第二次不能创建多余的历史记录.
            self.app.changes = Mock(side_effect=[([request], 0), ([request], 0), ([request, success], 0)])
            old = observer.load_device(SERIAL, PACKAGE)[0]
            self.assertEqual(old, observer.load_device(SERIAL, PACKAGE)[0])
            latest = observer.load_device(SERIAL, PACKAGE)[0]
            self.assertNotEqual(old["id"], latest["id"])
            self.assertEqual(2, len(observer.history()))
            self.assertEqual(1, observer.snapshot(latest["id"])["metrics"]["loaded"])

    def test_wait_for_sdk_buffer_before_archiving(self) -> None:
        """模拟刚收到展示反馈就点击停止, 等待 SDK 在剩余时间内写入完整记录."""
        with TemporaryDirectory() as directory, patch.object(sessions.time, "sleep") as pause:
            observer = sessions.Monitor(Path(directory))
            self.app.pid = "90"
            self.app.process = Mock(return_value="90")
            self.app.changes = Mock(return_value=([event(1, "ShowSucceeded", ShowId="s")], 0))
            self.app.logs = Mock(return_value=[])
            # 模拟当前设备时间比回调晚两秒, 只等 SDK 十秒写入窗口的剩余八秒.
            self.app.clock_offset = 1797010000.0
            observer._receive(self.app, [], ["1797010101.000 90 90 I Unity : [AdsManager] 展示反馈, format=INTER"], 0)
            with patch.object(device.time, "monotonic", return_value=103.0):
                observer._flush_tail(self.app)
                observer._flush_tail(self.app)
            pause.assert_called_once_with(8.0)
            self.assertEqual(1, observer.snapshot(observer.status()["id"])["metrics"]["shown"])

    def test_control_loop_reconnect_and_final_save(self) -> None:
        """一次掉线后恢复同一目标, 正在监控时禁止切换或重启其他包, 停止时读取最后增量."""
        with TemporaryDirectory() as directory, patch.object(sessions, "AndroidApp", return_value=self.app), \
                patch.object(sessions, "POLL_SECONDS", 0.01):
            observer = sessions.Monitor(Path(directory))
            self.app.pid = "75"
            connected = threading.Event()
            self.app.process = Mock(side_effect=[device.DeviceError("断开"), "75"])
            self.app.changes = Mock(return_value=([event(1, "LoadRequested", LoadId="l")], 0))
            def receive() -> list[str]:
                """首次恢复时通知测试线程, 将后续查询切回正常响应并返回初始化证据."""
                self.app.process = Mock(return_value="75")
                self.app.changes = Mock(return_value=([], 0))
                self.app.logs = Mock(return_value=[])
                connected.set()
                return ["[AdsManager] 发起 MAX SDK 初始化."]

            self.app.logs = receive
            observer.start(SERIAL, PACKAGE)
            try:
                self.assertTrue(connected.wait(3))
                with self.assertRaises(ValueError):
                    observer.start(SERIAL, "another.puzzle")
                with self.assertRaises(ValueError):
                    observer.restart(SERIAL, "another.puzzle")
                self.app.changes = Mock(return_value=([event(2, "LoadSucceeded", LoadId="l")], 0))
            finally:
                observer.stop()
            self.assertFalse(observer.status()["active"])
            archived = observer.snapshot(observer.status()["saved"])
            self.assertEqual(1, archived["metrics"]["loaded"])
            self.assertTrue(archived["meta"]["closed"])


class LocalServiceTests(unittest.TestCase):
    """用真实回环地址覆盖导入、导出和本机请求边界, 不接触外部服务."""

    def test_project_entry_and_archive_paths(self) -> None:
        """从工具根目录运行 PowerShell 入口, 模块、静态资源及默认归档分别按各自目录定位."""
        # 入口从 Scripts 导入所有同级模块, 不依赖调用者当前的工作目录.
        for module in (monitor, sessions, device, events, analysis):
            module_file = module.__file__
            if module_file is None:
                self.fail(f"{module.__name__} 缺少实际脚本路径.")
            self.assertEqual(SCRIPTS, Path(module_file).resolve().parent)
        self.assertIn("Scripts/monitor.py", (TOOL / "start.ps1").read_text(encoding="utf-8-sig"))
        self.assertFalse([item.name for item in TOOL.iterdir() if item.is_file() and item.suffix != ".ps1"])

        # Web 仍从工具根目录查找, 归档写回项目的 Log/AdsMonitor.
        self.assertEqual(TOOL, sessions.DIRECTORY)
        self.assertEqual(ROOT / "Log" / "AdsMonitor", sessions.ARCHIVE)
        for filename, _ in monitor.STATIC.values():
            self.assertTrue((sessions.DIRECTORY / "Web" / filename).is_file(), filename)
        # 三个常用入口由 Windows PowerShell 5.1 直接读取, UTF-8 BOM 保证中文路径与消息正确.
        for name in ("start.ps1", "build-release.ps1", "install-aab.ps1", "Android/Common.ps1"):
            self.assertTrue((TOOL / name).read_bytes().startswith(b"\xef\xbb\xbf"), name)
        self.assertTrue((TOOL / "Android/AndroidRelease.cs").is_file())

    def test_import_without_adb_and_reject_cross_origin(self) -> None:
        """在无 ADB 的环境走浏览器正常导入接口, 仅允许本机页面操作."""
        with TemporaryDirectory() as directory, patch.object(device, "_command", side_effect=AssertionError("访问设备.")):
            observer = sessions.Monitor(Path(directory))
            server = monitor.LocalServer(0, observer)
            worker = threading.Thread(target=server.serve_forever, args=(0.02,))
            worker.start()
            connection = HTTPConnection("127.0.0.1", server.server_port, timeout=4)
            try:
                # 服务只绑定回环地址. 外站即使提交有效数据也不能创建记录.
                self.assertEqual("127.0.0.1", server.server_address[0])
                body = json.dumps({"files": [volume(event(1, "DecisionSelected", DecisionId="d"))], "package": PACKAGE})
                headers = {"X-AdsMonitor": "1", "Content-Type": "application/json"}
                connection.request("POST", "/api/import", body, {**headers, "Origin": "https://example.invalid"})
                denied = connection.getresponse()
                denied.read()
                self.assertEqual(403, denied.status)
                self.assertEqual([], observer.history())

                # 无设备也能新建并下载同一运行, 重复打开工具时能识别既有服务.
                self.assertTrue(monitor.running(server.server_port))
                connection.request("POST", "/api/import", body, headers)
                reply = connection.getresponse()
                self.assertEqual(200, reply.status)
                record = json.loads(reply.read())[0]
                connection.request("GET", f"/api/export?id={record['id']}&kind=json")
                download = connection.getresponse()
                self.assertEqual(PACKAGE, json.loads(download.read())["meta"]["package"])
                self.assertTrue(download.getheader("Content-Disposition"))
            finally:
                connection.close()
                server.shutdown()
                worker.join(timeout=3)
                server.server_close()
