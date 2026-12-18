"""按一次 SDK 运行还原 BigQuery 的七个点位, 以正式决策为主表关联实际加载和展示."""

import math
import re
from collections import defaultdict

from Training.Dataset.Decisions.decision_snapshot import decode_snapshot

# 一个事件只选用自己的业务键. 加载请求与终态、决策与快照即使同键也各自保留.
KEYS = {
    "ls_ad_decision": "decision_id",
    "ls_ad_snapshot": "decision_id",
    "ls_ad_request": "ad_unique_id",
    "ls_ad_load": "ad_unique_id",
    "ls_ad_opportunity": "event_id",
    "ls_fail_display": "show_id",
    "ad_impression": "revenue_id",
}


def parameters(event):
    """把一条 GA4 事件的参数数组还原为标量字典, 真实零和未设置的值分开处理."""
    result = {}
    for param in event["event_params"]:
        key = param["key"]
        value = param["value"]
        # Firebase 分别写入字符串、整数和浮点字段. 一条事件的同名参数不能相互覆盖.
        values = [
            value.get(kind)
            for kind in ("string_value", "int_value", "double_value", "float_value")
            if value.get(kind) is not None
        ]
        if len(values) > 1 or key in result:
            raise ValueError(f"{event['event_name']} 的 {key} 参数存在歧义.")
        if values:
            result[key] = values[0]
    return result


def index_events(events):
    """按各自的协议键消除重传, 保留首次导出的时间、地区和版本供核对."""
    indexed = {name: {} for name in KEYS}
    for event in events:
        name = event["event_name"]
        data = parameters(event)
        key = data.get(KEYS[name])
        # 原游戏的 ad_impression 可能与新 SDK 同时出现在查询范围, 只有 SDK 收益有唯一计收键.
        if not isinstance(key, str) or not key.strip():
            if name == "ad_impression":
                continue
            raise ValueError(f"{name} 缺少 {KEYS[name]}.")

        # 同键的业务内容必须一致. 重传的导出时间、参数顺序或平台观测地区可以不同.
        previous = indexed[name].get(key)
        if previous is not None:
            if previous["data"] != data:
                raise ValueError(f"{name} 同键内容冲突, {KEYS[name]}={key}.")
            continue
        indexed[name][key] = {
            "data": data,
            "event_date": event["event_date"],
            "event_timestamp": event["event_timestamp"],
            "geo_country": event.get("geo_country"),
            "app_version": event.get("app_version"),
        }
    return indexed


def consistent(points, field):
    """返回同一链条内已知且一致的字段值, 缺失时保留空值, 冲突时终止错误归属."""
    values = {point[field] for point in points if point.get(field) is not None}
    if len(values) > 1:
        raise ValueError(f"同一链条的 {field} 不一致.")
    return next(iter(values), None)


def id_order(key):
    """按 SDK 标识末尾的递增数字排序, 完整键仍用于去重和关联."""
    suffix = re.search(r"[0-9]+$", key)
    return (int(suffix.group()) if suffix else 0, key)


def collect_loads(indexed):
    """按完整加载 ID 合并请求与可选终态, 允许请求和终态分别缺失."""
    requests = indexed["ls_ad_request"]
    results = indexed["ls_ad_load"]
    loads = {}
    for key in requests.keys() | results.keys():
        # 每个真实请求独立保留, 重试的父键不作为合并键.
        request = requests.get(key, {}).get("data")
        result = results.get(key, {}).get("data")
        points = [point for point in (request, result) if point]
        consistent(points, "ad_unit_name")
        loads[key] = {
            "ad_unique_id": key,
            "ad_format": consistent(points, "ad_format"),
            "request": request,
            "result": result,
        }
    return loads


def collect_shows(indexed, loads):
    """按 show_id 合并各阶段、失败与已去重的收益, 实际库存按原加载 ID 单独追溯."""
    stages = defaultdict(list)
    revenues = defaultdict(list)
    failures = indexed["ls_fail_display"]
    for item in indexed["ls_ad_opportunity"].values():
        stage = item["data"]
        stages[stage["show_id"]].append(stage)
    for item in indexed["ad_impression"].values():
        # 只接受 SDK 已归属的单次美元实收, 不能拿平台估值或缺失回调补零.
        paid = item["data"]
        amount = paid.get("value")
        if (
            paid.get("currency") != "USD"
            or type(amount) not in (int, float)
            or not math.isfinite(amount)
            or amount < 0
        ):
            raise ValueError(f"无效美元收益, revenue_id={paid['revenue_id']}.")
        revenues[paid["show_id"]].append(paid)

    # 即使部分阶段漏报, 仍保留可通过其他点位归属的机会. 迟到收益按原展示归属.
    for show_id in stages.keys() | failures.keys() | revenues.keys():
        states = sorted(stages[show_id], key=lambda item: id_order(item["event_id"]))
        failure = failures.get(show_id, {}).get("data")
        points = states + revenues[show_id]
        if failure:
            points.append(failure)
        load_id = consistent(points, "ad_unique_id")
        origin = consistent(points, "load_decision_id")
        actual = loads.get(load_id)
        if actual:
            # 展示决策和发单决策可以不同. 缺少来源键时只保留已知事实.
            consistent(points + [actual], "ad_format")
            source = (actual["request"] or {}).get("decision_id")
            if source and origin and source != origin:
                raise ValueError(f"实际库存来源冲突, show_id={show_id}.")
        yield {
            "show_id": show_id,
            "decision_id": consistent(points, "decision_id"),
            "ad_format": consistent(points, "ad_format"),
            "load_decision_id": origin,
            "ad_unique_id": load_id,
            "inventory_load": actual,
            "stages": states,
            "failure": failure,
            "revenues": revenues[show_id],
        }


def decision_rows(group, target_date):
    """将单次运行的导出事件按决策左关联, 随访日期只提供结果, 返回一轮一行的迭代器."""
    indexed = index_events(group["events"])
    loads = collect_loads(indexed)
    issued = defaultdict(list)
    opportunities = defaultdict(list)
    for load in loads.values():
        if load["request"]:
            issued[load["request"].get("decision_id")].append(load)
    for show in collect_shows(indexed, loads):
        opportunities[show["decision_id"]].append(show)

    # 始终从正式决策出发, 不要求存在快照、发单、展示或收入. 避免多张明细表直接连接造成重复.
    for key, item in indexed["ls_ad_decision"].items():
        if item["event_date"] > target_date:
            continue
        decision = item["data"]
        consistent([decision, *issued[key], *opportunities[key]], "ad_format")
        snapshot = indexed["ls_ad_snapshot"].get(key, {}).get("data")
        try:
            decoded = decode_snapshot(decision, snapshot)
        except ValueError as error:
            raise ValueError(f"decision_id={key}, {error}") from error

        # 保留事后明细用于下一阶段构建标签. 同毫秒按 SDK 完整标识的递增编号排序.
        issued[key].sort(key=lambda load: id_order(load["ad_unique_id"]))
        opportunities[key].sort(key=lambda show: id_order(show["show_id"]))
        yield {
            "user_key": group["user_key"],
            "decision_id": key,
            "event_date": item["event_date"],
            "event_timestamp": item["event_timestamp"],
            "app_version": item["app_version"],
            "geo_country": item["geo_country"],
            "summary": decision,
            "snapshot": decoded,
            "loads": issued[key],
            "opportunities": opportunities[key],
        }
