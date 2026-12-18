"""解码 ls_ad_snapshot v1, 仅使用本轮决策前已知的模型输入."""

import math
import re

# 预测输入顺序与 features.yaml 一致. 类型和分组也用于检查正式导出值及写入 Parquet.
CATEGORIES = ("country", "device_brand", "os_version", "language", "ad_format")
GAME_COUNTS = ("install_days", "active_days_7d", "session_duration", "play_time_today")
AD_VALUES = (
    "ecpm_lag_1",
    "ecpm_lag_2",
    "ecpm_lag_3",
    "ecpm_mean_3",
    "ecpm_mean_10",
    "ecpm_std_10",
    "seconds_since_last_ad",
)
AD_COUNTS = ("session_ad_count", "today_ad_count", "history_ad_count")
MODEL_FIELDS = CATEGORIES + GAME_COUNTS + AD_VALUES + AD_COUNTS
STATES = ("Idle", "Loading", "Ready", "Reserved")
SOURCES = ("Unknown", "Base", "Normal", "Probe", "ProbeFallback", "ReusedProbe", "ProbeNormal")


def inventory_states(text):
    """把库存字符串解为预测前与采用时两份档位列表, 未上报时两个时点均未知."""
    if text is None:
        return None, None

    # 两段的档位必须一一对应, 禁止将截断内容或未知版本按完整库存读取.
    if not isinstance(text, str) or not re.fullmatch(r"(?:[0-3][0-7]){1,24}\|(?:[0-3][0-7]){1,24}", text):
        raise ValueError("inventory_state 状态或长度异常.")
    before, adopted = text.split("|")
    if len(before) != len(adopted):
        raise ValueError("inventory_state 两个时点的档位数量不一致.")

    # Base 是第 1 档. 可请求、退避与禁用是独立标记, 不从 Idle 推断可发单.
    result = []
    for part in (before, adopted):
        tiers = []
        for offset in range(0, len(part), 2):
            flags = int(part[offset + 1], 16)
            tiers.append(
                {
                    "tier": offset // 2 + 1,
                    "state": STATES[int(part[offset])],
                    "can_request": bool(flags & 1),
                    "retrying": bool(flags & 2),
                    "disabled": bool(flags & 4),
                }
            )
        result.append(tiers)
    return tuple(result)


def recent_shows(text):
    """把近期展示串解为最新在前的窗口, 区分未知、已知无展示和未结算."""
    if text is None:
        return None
    if text == "none":
        return []
    if not isinstance(text, str) or len(text.split("|")) > 3:
        raise ValueError("recent_shows 窗口异常.")

    # 每条保留真实间隔和结算标志, 同毫秒展示仍按 SDK 的确认顺序排列.
    shows = []
    for entry in text.split("|"):
        if not re.fullmatch(r"[0-9]{1,19},[0-6],[01]", entry):
            raise ValueError("recent_shows 编码异常.")
        age, source, settled = map(int, entry.split(","))
        if age > 2**63 - 1 or (shows and age < shows[-1]["age_ms"]):
            raise ValueError("recent_shows 时间异常.")
        shows.append({"age_ms": age, "source": SOURCES[source], "settled": bool(settled)})
    return shows


def model_features(decision, snapshot):
    """恢复正式交付的输入, 在写入 Arrow 前拒绝会被静默截断的计数和越界值."""
    # 本轮确认展示的实收与模型读取的结算窗口可能不同. ecpm_lag_1/2/3 只读快照, 不使用策略字段补空.
    features = {name: snapshot.get(name) for name in MODEL_FIELDS}
    features["country"] = decision.get("decision_country")
    features["ad_format"] = decision["ad_format"]

    # SDK 按整秒和整数记录游戏计时与计数, 展示间隔和价格允许小数.
    for name in GAME_COUNTS + AD_COUNTS:
        value = features[name]
        if value is not None and (type(value) is not int or value < 0):
            raise ValueError(f"{name} 不是非负整数.")
    if features["active_days_7d"] is not None and features["active_days_7d"] > 7:
        raise ValueError("active_days_7d 超过七天.")
    for name in AD_VALUES:
        value = features[name]
        if value is not None and (type(value) not in (int, float) or not math.isfinite(value) or value < 0):
            raise ValueError(f"{name} 不是有效的非负数值.")
    return features


def decode_snapshot(decision, snapshot):
    """按同键决策和已展开的快照还原 19 项实际输入, 缺少快照时保留空关联."""
    if snapshot is None:
        return None

    # 不能根据后续的加载、展示、收益推断当时缺失的信息.
    version = snapshot.get("snapshot_version")
    status = snapshot.get("input_status")
    sequence = snapshot.get("through_sequence")
    if type(version) is not int or version != 1:
        raise ValueError("需要整数 snapshot_version=1.")
    if status not in ("ready", "no_statistics", "skipped", "input_error", "unavailable"):
        raise ValueError("input_status 未知.")
    if (sequence is not None or status != "unavailable") and (type(sequence) is not int or sequence < 0):
        raise ValueError("through_sequence 缺失或非法.")

    # 统计不可用时禁止补造历史. 跳过推理或输入构造失败时保留空输入.
    features = None
    if status in ("ready", "no_statistics"):
        features = model_features(decision, snapshot)
        if status == "no_statistics" and any(features[name] is not None for name in AD_VALUES + AD_COUNTS):
            raise ValueError("关闭统计时出现历史特征.")

    # 两个库存时点保持独立, 近期展示只取预测前的状态.
    before, adopted = inventory_states(snapshot.get("inventory_state"))
    return {
        "snapshot_version": version,
        "model_version": snapshot.get("model_version"),
        "input_status": status,
        "through_sequence": sequence,
        "features": features,
        "inventory_before": before,
        "inventory_adopted": adopted,
        "recent_shows": recent_shows(snapshot.get("recent_shows")),
    }
