"""按单个 SDK SessionId 核对决策、加载、展示与收益, 不把未结算或缺少证据解释为零."""

from __future__ import annotations

from collections import Counter, defaultdict
from decimal import Decimal
from statistics import median

from events import (
    FORMATS,
    LOAD_REASONS,
    POINTS,
    REJECT,
    SHOW_SOURCES,
    SUPPLEMENTAL_REVENUE,
    Row,
    enum_name,
    expected_points,
    fields,
    local_file_status,
    log_record,
    number,
    platform_status,
    text,
)


def _new_group(event: Row, index: int, key: str) -> Row:
    """按首个可见的 event 生成聚合行, index 用于定位原文, key 指明本类事件的主键."""
    data = event["Data"]
    return {"id": text(data.get(key)), "index": index, "time": event["TimestampUtc"],
            "format": event["Format"], "decision": text(data.get("DecisionId")),
            "source": text(data.get("LoadDecisionId")), "target": data.get("TargetTier"),
            "unit": text(data.get("AdUnitId")), "actual": data.get("ActualTier"), "events": []}


def _group(rows: list[Row], kinds: set[str], key: str) -> list[Row]:
    """把 rows 中 kinds 指定的阶段按 key 聚合, 缺少主键时逐条保留为独立证据."""
    groups: dict[tuple[str, str], Row] = {}
    for index, event in enumerate(rows):
        data = event["Data"]
        if event["EventType"] not in kinds or event["Format"] == "BANNER":
            continue
        identity = (event["Format"], text(data.get(key)) or f"?{index}")
        if identity not in groups:
            groups[identity] = _new_group(event, index, key)
        groups[identity]["events"].append(index)
    return list(groups.values())


def _loads(rows: list[Row]) -> list[Row]:
    """将 rows 的请求和结果按 LoadId 挂接, 最新过期或补货不会改写原加载结果."""
    groups = _group(rows, {"LoadRequested", "LoadSucceeded", "LoadFailed", "InventoryExpired"}, "LoadId")
    for group in groups:
        group.update(requested=False, status="pending", attempts=0, outcomes=0, expired=False)
        for index in group["events"]:
            event = rows[index]
            data = event["Data"]
            kind = event["EventType"]
            if kind == "LoadRequested":
                group["attempts"] += 1
                group.update(requested=True, reason=enum_name(data.get("LoadReason"), LOAD_REASONS),
                             parent=text(data.get("ParentLoadId")), retries=number(data.get("RetryCount")),
                             source=text(data.get("LoadDecisionId") or data.get("DecisionId")))
            elif kind == "InventoryExpired":
                group["expired"] = True
            else:
                group["outcomes"] += 1
                group.update(status="success" if kind == "LoadSucceeded" else "failed", result=index,
                             network=text(data.get("Network")), duration=number(data.get("LoadDurationMs")),
                             estimate=number(data.get("ValueUsd")), error=text(data.get("ErrorMessage")),
                             code=data.get("ErrorCode"))
    return groups


def _shows(rows: list[Row]) -> tuple[list[Row], int]:
    """归并 rows 的展示机会及迟到回调, 返回逐次展示和被排除的重复或无效收益数量."""
    kinds = {"ShowRequested", "ShowRejected", "ShowSubmitted", "ShowSucceeded", "ShowClicked",
             "ShowFailed", "ShowClosed", "RewardReceived", "RevenuePaid"}
    groups = _group(rows, kinds, "ShowId")
    seen_revenue: set[str] = set()
    discarded = 0
    for group in groups:
        group.update(requested=False, submitted=False, displayed=False, clicks=0, rewards=0,
                     requests=0, confirmations=0, terminals=0, fallbackUsed=None,
                     status="pending", paid=None, placement="", waiting=None, duration=None,
                     network="", context={}, load="", reject="", error="", payments=0)
        for index in group["events"]:
            event = rows[index]
            data = event["Data"]
            kind = event["EventType"]
            # 展示机会和实际库存可能来自不同决策. 按两个键分别保留关联.
            for attr, name in (("placement", "Placement"), ("unit", "AdUnitId"), ("source", "LoadDecisionId"),
                               ("load", "LoadId"), ("network", "Network"), ("fallback", "FallbackReason")):
                if text(data.get(name)):
                    group[attr] = text(data[name])
            if data.get("ShowContext"):
                group["context"] = fields(data["ShowContext"])
            if data.get("ActualTier") is not None:
                group["actual"] = data["ActualTier"]
            if data.get("ShowSource") is not None:
                group["route"] = enum_name(data["ShowSource"], SHOW_SOURCES)
            if isinstance(data.get("IsFallback"), bool):
                group["fallbackUsed"] = data["IsFallback"]
            if number(data.get("ShowWaitMs")) is not None:
                group["waiting"] = data["ShowWaitMs"]
            if kind == "ShowRequested":
                group["requested"] = True
                group["requests"] += 1
            elif kind == "ShowSubmitted":
                group.update(submitted=True, status="submitted")
            elif kind == "ShowRejected":
                group["terminals"] += 1
                group.update(status="rejected", reject=enum_name(data.get("RejectReason"), REJECT))
            elif kind == "ShowSucceeded":
                group["confirmations"] += 1
                group.update(displayed=True, status="shown")
            elif kind == "ShowClicked":
                group["clicks"] += 1
            elif kind == "RewardReceived":
                group["rewards"] += 1
            elif kind in ("ShowClosed", "ShowFailed"):
                group["terminals"] += 1
                group.update(status="closed" if kind == "ShowClosed" else "failed", code=data.get("ErrorCode"),
                             error=text(data.get("ErrorMessage")), duration=number(data.get("ShowDurationMs")))
            elif kind == "RevenuePaid":
                # 同一展示仅结算一次. 收益缺少唯一标识时保留证据, 不推测其归属.
                key = text(data.get("RevenueId"))
                value = number(data.get("RevenueUsd"))
                if not key or key in seen_revenue or not group["id"] or group["payments"] or value is None:
                    discarded += 1
                    continue
                seen_revenue.add(key)
                group.update(paid=value, revenue=key, payments=1)
    return groups, discarded


def _decisions(rows: list[Row], loads: list[Row], shows: list[Row], evidence: list[Row]) -> list[Row]:
    """用 rows、加载 loads、展示 shows 和客户端证据 evidence 恢复选档及同键快照的覆盖情况."""
    count = Counter((entry["name"], entry["decision"]) for entry in evidence
                    if entry["name"] in ("ls_ad_decision", "ls_ad_snapshot") and entry["decision"])
    received_ids = {key for _, key in count}
    comparable = any(text(row["Data"].get("DecisionId")) in received_ids
                     for row in rows if row["EventType"] == "DecisionSelected")
    requested = Counter(item["source"] for item in loads if item["requested"] and item["source"])
    opportunities = Counter(item["decision"] for item in shows if item["requested"] and item["decision"])
    resolved: dict[str, bool | None] = {}
    for event in rows:
        if event["EventType"] == "DecisionResolved":
            resolved[text(event["Data"].get("DecisionId"))] = event["Data"].get("TargetAvailable")

    # 仅用完整 ID 与本地决策关联. 没有出口日志时保留未知状态.
    decisions = []
    for index, event in enumerate(rows):
        if event["EventType"] != "DecisionSelected" or event["Format"] == "BANNER":
            continue
        data = event["Data"]
        summary = fields(data.get("DecisionSummary"))
        row = _new_group(event, index, "DecisionId")
        key = row["id"]
        counts = (count["ls_ad_decision", key], count["ls_ad_snapshot", key])
        match = "unknown"
        if comparable and key:
            match = "paired" if counts == (1, 1) else ("duplicate" if max(counts) > 1 else "missing")
        row.update(predicted=number(data.get("PredictedEcpm")), reference=number(summary.get("ReferenceEcpm")),
                   probe=summary.get("IsProbe"), country=text(summary.get("DecisionCountry")),
                   model=text(summary.get("ModelVersion")), config=text(summary.get("ConfigVersion")),
                   reason=text(data.get("SelectionReason")), available=resolved.get(key),
                   loads=requested[key], shows=opportunities[key], pairing=match, receipts=counts)
        decisions.append(row)
    return decisions


def _metrics(loads: list[Row], shows: list[Row], decisions: list[Row]) -> Row:
    """统计 loads 的明确终态、shows 的确认展示与决策 decisions, 以已结算展示计算实收 eCPM."""
    requests = [item for item in loads if item["requested"]]
    confirmed = [item for item in shows if item["displayed"]]
    # 已知归属的迟到收益可能来自更早的会话. 单独标记, 不混入本会话确认展示的分母.
    prices = [Decimal(str(item["paid"])) for item in confirmed if item["paid"] is not None]
    total = sum(prices, Decimal(0))
    durations = [item["duration"] for item in requests if item.get("duration") is not None]
    return {
        "decisions": len(decisions), "probes": sum(d["probe"] is True for d in decisions),
        "paired": sum(d["pairing"] == "paired" for d in decisions),
        "requests": len(requests), "loaded": sum(x["status"] == "success" for x in requests),
        "load_failed": sum(x["status"] == "failed" for x in requests),
        "inflight": sum(x["status"] == "pending" for x in requests),
        "load_median": median(durations) if durations else None,
        "opportunities": sum(x["requested"] for x in shows), "shown": len(confirmed),
        "fallbacks": sum(x["fallbackUsed"] is True for x in confirmed),
        "rejected": sum(x["status"] == "rejected" for x in shows),
        "show_failed": sum(x["status"] == "failed" for x in shows),
        "closed": sum(x["status"] == "closed" for x in shows), "clicks": sum(x["clicks"] for x in shows),
        "rewards": sum(x["rewards"] > 0 for x in shows), "settled": len(prices),
        "revenue": float(total) if prices else None, "ecpm": float(total * 1000 / len(prices)) if prices else None,
        "pending": len(confirmed) - len(prices), "zeros": prices.count(Decimal(0)),
        "late": sum(x["paid"] is not None and not x["displayed"] for x in shows),
    }


def _feedback(logs: list[Row]) -> dict[str, list[int]]:
    """从 logs 按广告格式和阶段选取平台或 SDK 的反馈行号, 单独保留原始来源和点位投递证据."""
    # MAX 的原生回调可早于 Unity 主线程数十秒. 不靠时间差猜配, 同格式同阶段优先用 MAX 完整回调源.
    native = {(line["format"], line["maxEvent"]) for line in logs if line["maxEvent"]}
    groups: dict[str, list[int]] = defaultdict(list)
    sdk_banner = {"banner_loaded": "loaded", "banner_failed": "load_failed", "banner_retry": "retry"}
    for index, line in enumerate(logs):
        fmt = line["format"]
        stage = line["maxEvent"]
        if not stage and line["callback"]:
            stage = sdk_banner.get(line["callback"], line["callback"])
            if (fmt, stage) in native:
                continue
        if not stage:
            continue

        # Banner 的原生显隐是视图操作. 它和刷新、加载、收益都独立于全屏展示次数.
        if fmt == "BANNER":
            stage = "banner_failed" if stage == "load_failed" else "banner_" + stage
        line["feedback"] = stage
        groups[stage].append(index)
    return dict(groups)


def _point_summary(rows: list[Row], logs: list[Row], feedback: dict[str, list[int]]) -> list[Row]:
    """从 rows 和 logs 生成七点位核对表, feedback 仅作为关联阶段的独立证据, 不参与配对."""
    expected: dict[str, list[int]] = defaultdict(list)
    received: dict[str, list[int]] = defaultdict(list)
    for index, event in enumerate(rows):
        for name in expected_points(event):
            expected[name].append(index)
    for index, entry in enumerate(logs):
        if entry["name"] in POINTS and entry["format"] != "BANNER":
            received[entry["name"]].append(index)

    # 每种机会状态共用 ShowId, 逐次核对须采用独立 EventId. 收益可用原库存 LoadId 串联.
    keys = {"ls_ad_decision": ("DecisionId", "decision"), "ls_ad_snapshot": ("DecisionId", "decision"),
            "ls_ad_request": ("LoadId", "load"), "ls_ad_load": ("LoadId", "load"),
            "ls_ad_opportunity": ("EventId", "event"), "ls_fail_display": ("ShowId", "show"),
            "ad_impression": ("LoadId", "load")}
    # 展示回调只说明已展示这一阶段. 一次机会还可以有请求、提交、关闭等多条实际 Firebase 事件.
    related = {"ls_ad_load": sorted(feedback.get("loaded", []) + feedback.get("load_failed", [])),
               "ls_ad_opportunity": feedback.get("shown", []), "ls_fail_display": feedback.get("failed", []),
               "ad_impression": feedback.get("revenue", [])}
    points = []
    for key, title in POINTS.items():
        indexes = expected.get(key, [])
        traces = received.get(key, [])
        local_key, log_key = keys[key]
        local = [text(rows[i]["EventId"] if local_key == "EventId" else rows[i]["Data"].get(local_key)) for i in indexes]
        remote = [logs[i][log_key] for i in traces]
        missing = []
        status = "unknown"
        if rows and received:
            if not indexes and not traces:
                status = "unused"
            elif all(local) and all(remote):
                # 逐笔消费已见调用. 同一 ID 打两次且另一笔缺失时, 总条数相同也能定位差异.
                remaining = Counter(remote)
                for index, identity in zip(indexes, local, strict=True):
                    if remaining[identity]:
                        remaining[identity] -= 1
                    else:
                        missing.append(index)
                status = "different" if missing or any(remaining.values()) else "paired"
            else:
                status = "equal" if len(indexes) == len(traces) else "different"
        points.append({"name": key, "title": title, "expected": len(indexes) if rows else None,
                       "seen": len(traces) if traces or (rows and received) else None, "status": status,
                       "events": indexes, "logs": traces, "missing": missing, "feedback": related.get(key, [])})
    return points


def _revenue_points(logs: list[Row], feedback: dict[str, list[int]]) -> list[Row]:
    """按 logs 的明确调用记录列出 Banner 与补充收入, feedback 中的 Banner 收益只展示回调次数."""
    # 仅全屏有 JSONL 关联键. 补充点位与标准实收同源, 不再相加, 也不从已见回调反推历史余额.
    groups = {"banner": "Banner 单次广告实收", **SUPPLEMENTAL_REVENUE}
    result = []
    for key, title in groups.items():
        banner = key == "banner"
        name = "ad_impression" if banner else key
        traces = [i for i, entry in enumerate(logs) if entry["name"] == name and (not banner or entry["format"] == "BANNER")]
        result.append({"id": key, "name": name, "title": title, "seen": len(traces) if traces else None,
                       "logs": traces, "feedback": feedback.get("banner_revenue", []) if banner else []})
    return result


def _diagnose(rows: list[Row], logs: list[Row], loads: list[Row], shows: list[Row], decisions: list[Row],
              metrics: Row, points: list[Row], invalid: int, discarded: int, duplicates: int, local_files: str) -> list[Row]:
    """按单次运行的原始记录、聚合结果与读取质量给出可定位的检查项, 区分业务失败和关联错误."""
    checks = []

    def add(title: str, detail: str, state: str, tab: str, issue: str = "") -> None:
        """添加标题 title、说明 detail、级别 state 和目标页面 tab, 指定 issue 时定位对应的原生日志."""
        check: Row = {"title": title, "detail": detail, "tone": state, "tab": tab}
        # 使用与详情页相同的本次会话日志序号. 同类记录有多条时, 点击检查项先查看最近一条.
        if issue:
            check["log"] = next((i for i in reversed(range(len(logs))) if logs[i]["maxIssue"] == issue), None)
        checks.append(check)

    if not rows:
        # 同一版本的两种构建可以互相覆盖. 初始化反馈和真正落盘的事件分别核对.
        details = {
            "disabled": "SDK 已关闭本地明细. 查看决策请安装带 -LocalFiles 的观测包.",
            "enabled": "SDK 已开启本地明细, 尚未读到本轮 AdsTracking 分卷.",
            "failed": "SDK 报告本地明细记录失败, 请查看客户端日志.",
            "unknown": "当前只有日志, 完整决策需要 AdsTracking 分卷.",
        }
        add("本地明细", details[local_files], "bad" if local_files == "failed" else "quiet", "logs")
        callbacks = Counter(entry["callback"] for entry in logs)
        if callbacks["load_failed"] or callbacks["retry"]:
            add("加载反馈", f"{callbacks['load_failed']} 条失败 · {callbacks['retry']} 条重试安排", "warn", "logs")
        if callbacks["failed"]:
            add("展示失败", f"{callbacks['failed']} 条平台展示失败日志.", "warn", "logs")
    else:
        # 同一个 SessionId 的分卷可能缺头、缺尾. 可见片段的缺口与重复行单独标记.
        sequences = {item["Sequence"] for item in rows}
        missing = max(sequences) - len(sequences)
        repeated = len(rows) - len(sequences)
        if missing or repeated or duplicates or invalid:
            add("事件完整性", f"缺少 {missing} 个序号, 序号冲突 {repeated} 条, 重复行 {duplicates} 条, 无效行 {invalid} 条.",
                "warn", "events")
        else:
            add("事件完整性", f"{len(rows)} 条记录, 事件序号连续.", "ok", "events")

        # 同一决策必须有且仅有一个摘要和一个快照. 真正有对端证据才提示缺失.
        paired = metrics["paired"]
        comparable = sum(d["pairing"] != "unknown" for d in decisions)
        distinct = {d["id"] for d in decisions if d["id"]}
        if len(distinct) != len(decisions):
            add("决策与快照", "决策标识为空或重复, 请核对原始决策.", "bad", "points")
        elif not comparable:
            add("决策与快照", f"本地 {len(decisions)} 次选档, 缺少可比的客户端事件 ID.", "quiet", "points")
        else:
            add("决策与快照", f"{paired} / {comparable} 组摘要和快照按相同 ID 配对.",
                "ok" if paired == comparable else "warn", "points")

        duplicate_load = sum(item["attempts"] > 1 or item["outcomes"] > 1 or not item["id"] for item in loads)
        incomplete = sum(not item["requested"] for item in loads)
        if duplicate_load or incomplete:
            add("加载关联", f"{duplicate_load} 组标识或结果冲突, {incomplete} 组缺原请求.",
                "bad" if duplicate_load else "warn", "loads")
        elif metrics["requests"]:
            add("加载关联", f"{metrics['loaded']} 成功 · {metrics['load_failed']} 失败 · {metrics['inflight']} 在途",
                "warn" if metrics["load_failed"] else "ok", "loads")

        conflicts = sum(max(x["rewards"], x["requests"], x["confirmations"], x["terminals"]) > 1 or not x["id"] for x in shows)
        if conflicts:
            add("展示与发奖", f"{conflicts} 组标识缺失、重复请求、终态冲突或重复发奖.", "bad", "shows")
        elif shows:
            add("展示与发奖", f"{metrics['shown']} 展示 · {metrics['rejected']} 拦截 · {metrics['show_failed']} 失败 · {metrics['rewards']} 奖励",
                "warn" if metrics["show_failed"] else "ok", "shows")
        unmatched = sum(item["EventType"] == "RevenueUnmatched" for item in rows)
        if discarded or unmatched or metrics["late"]:
            add("收益归属", f"{discarded} 条无效或重复, {unmatched} 条未归属, {metrics['late']} 条缺原展示.", "warn", "shows")
        elif metrics["shown"]:
            add("收益归属", f"{metrics['settled']} 笔已结算 · {metrics['pending']} 笔待结算 · {metrics['zeros']} 笔零收入",
                "ok" if not metrics["pending"] else "quiet", "shows")
        difference = [p["name"] for p in points if p["status"] == "different"]
        if difference:
            add("点位核对差异", "、".join(difference), "warn", "points")

    if any("事件投递失败, sink=" in line["line"] or
           (rows and "事件记录不完整, dropped=" in line["line"]) for line in logs):
        add("采集异常", "SDK 报告明细丢弃或接收器投递失败.", "bad", "logs")
    # 按原生错误含义列出次数, 其他 E/F 日志单列. 每条只计入一项, 原始级别和索引均保留.
    errors = Counter(line["maxIssue"] for line in logs if line["level"] in ("E", "F"))
    if errors["REWARDED_INTER"]:
        add("MAX 格式解析", f"REWARDED_INTER · {errors['REWARDED_INTER']} 条, 加载结果以回调为准.", "warn", "logs")
    if errors["max_revenue_events"]:
        add("MAX 收益订阅", f"max_revenue_events · {errors['max_revenue_events']} 次重复订阅.", "warn", "logs")
    # MAX 13.7.1 读取历史回传队列时, 文件不存在会返回空列表. 首次缺失单列说明, 同一轮多次缺失提示排查.
    missing_queue = errors["postback_queue_missing"]
    if missing_queue == 1:
        add("MAX 回传队列", "未找到历史缓存文件, MAX 从空队列继续.", "quiet", "logs", "postback_queue_missing")
    elif missing_queue > 1:
        add("MAX 回传队列", f"本轮 {missing_queue} 次缺少缓存文件, 请检查清理记录和文件读写错误.",
            "warn", "logs", "postback_queue_missing")
    # Vungle 7.8.1.0 在版位类型不匹配时回退到固定尺寸. 不把这一条渠道提示计为整次加载失败.
    if errors["vungle_inline_required"]:
        add("Vungle 自适应 Banner", f"{errors['vungle_inline_required']} 次回退到固定尺寸, 请核对 Inline 版位.",
            "warn", "logs", "vungle_inline_required")
    if errors[""]:
        title = "其他错误日志" if len(errors) > 1 else "SDK 错误日志"
        add(title, f"观察到 {errors['']} 条错误, 可查看原始调用信息.", "bad", "logs")
    return checks


def analyze(rows: list[Row], lines: list[str], invalid: int = 0, duplicates: int = 0) -> Row:
    """从同一会话的去重行 rows 与日志 lines 构建看板, invalid 和 duplicates 记录原文件质量."""
    # SDK 用 Sequence 标识采集顺序. 收益可能迟到, 不能仅根据时间戳推断回调关系.
    ordered = sorted(rows, key=lambda item: item["Sequence"])
    logs = [log_record(line) for line in lines]
    if rows:
        # 进程重新初始化时, 历史分卷和 Logcat 可能跨越两次运行. 仅比较本轮的明确调用.
        logs = [log for log in logs if not log["session"] or log["session"] == rows[0]["SessionId"]]
    loads = _loads(ordered)
    shows, discarded = _shows(ordered)
    # 若接收器与 FA 同时记录同类点位, 优先按接收器核对. 两个观察位置不能相加.
    # 按每笔实际 ID 去重. 只有部分调用同时出现在两端时, 其他仅由 FA 记录的调用依然可见.
    def receipt_key(line: Row) -> tuple[str, bool, str]:
        """返回日志 line 的点位、是否 Banner 及最具体的关联键, 缺键时只能按同类记录的次数匹配."""
        identity = line["event"] or line["revenue"] or line["show"] or line["load"] or line["decision"]
        return line["name"], line["format"] == "BANNER", identity

    traced = Counter(receipt_key(r) for r in logs if r["name"] and r["tag"] == "AdsManager")
    for log in logs:
        if log["tag"].upper() == "FA" and log["name"] and traced[receipt_key(log)]:
            traced[receipt_key(log)] -= 1
            log["name"] = ""
    decisions = _decisions(ordered, loads, shows, logs)
    metrics = _metrics(loads, shows, decisions)
    feedback = _feedback(logs)
    points = _point_summary(ordered, logs, feedback)
    revenue_points = _revenue_points(logs, feedback)
    local_files = local_file_status(logs)
    checks = _diagnose(ordered, logs, loads, shows, decisions, metrics, points, invalid, discarded, duplicates, local_files)

    # 动态构建实际出现过的格式, 单格式游戏无需提供其他格式的配置.
    by_format: dict[str, Row] = {}
    formats = dict.fromkeys(event["Format"] for event in ordered if event["Format"] != "BANNER")
    for fmt in sorted(formats, key=lambda name: list(FORMATS).index(name) if name in FORMATS else len(FORMATS)):
        by_format[fmt] = _metrics([r for r in loads if r["format"] == fmt],
                                  [r for r in shows if r["format"] == fmt],
                                  [r for r in decisions if r["format"] == fmt])
    # 单独列出 Banner 和其他业务证据, 不将 Taichi 补充点位重复累计为标准收入.
    receipts: dict[str, int] = defaultdict(int)
    for entry in logs:
        if entry["name"]:
            receipts[entry["name"]] += 1
    return {"metrics": metrics, "formats": by_format, "decisions": decisions, "loads": loads,
            "callbacks": Counter(line["callback"] for line in logs if line["callback"]),
            "feedback": feedback, "revenuePoints": revenue_points,
            "shows": shows, "points": points, "checks": checks, "platforms": platform_status(logs), "localFiles": local_files,
            "receipts": receipts, "events": ordered, "logs": logs, "invalid": invalid, "duplicates": duplicates,
            "test": any(fields(r["Data"].get("Adopted")).get("IsTest") is True for r in ordered),
            "banner": len(revenue_points[0]["logs"])}
