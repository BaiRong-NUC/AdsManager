"""读取 AdsManager JSONL v1 和客户端日志, 保存跨游戏共用的事件口径."""

from __future__ import annotations

import json
import math
import re
from datetime import datetime
from typing import Any

Row = dict[str, Any]

# 顺序与 SDK 合同中的枚举一致. 未知格式与事件名原样保留, 便于查看新版日志.
FORMATS = {"INTER": "插屏", "REWARDED": "激励", "APPOPEN": "开屏", "BANNER": "横幅"}
REJECT = ("NoInventory", "FullScreenBusy", "FormatDisabled", "SdkNotReady")
LOAD_REASONS = ("Startup", "Preload", "Closed", "Expired", "DisplayFailed", "Retry", "LowerTier",
                "ProbeRecovery", "ProbeNormal")
SHOW_SOURCES = ("Unknown", "Base", "Normal", "Probe", "ProbeFallback", "ReusedProbe", "ProbeNormal")
OPPORTUNITY = {"ShowRequested", "ShowRejected", "ShowSubmitted", "ShowSucceeded", "ShowFailed", "ShowClosed"}
POINTS = {
    "ls_ad_decision": "选档摘要", "ls_ad_snapshot": "决策快照", "ls_ad_request": "加载请求",
    "ls_ad_load": "加载结果", "ls_ad_opportunity": "展示机会状态", "ls_fail_display": "展示失败详情",
    "ad_impression": "单次广告实收",
}
SUPPLEMENTAL_REVENUE = {
    "Ad_Impression_Revenue": "全屏与 Banner 逐笔补充",
    "Total_Ads_Revenue_001": "累计达标 · 默认 0.01 USD",
}


def text(value: Any) -> str:
    """将标量 value 转成可检索的文本, 缺失值和嵌套结构返回空串."""
    return str(value) if isinstance(value, (str, int, float)) and not isinstance(value, bool) else ""


def number(value: Any) -> int | float | None:
    """提取有效非负的数值 value, 保留真实的零并拒绝布尔标记."""
    if type(value) in (int, float) and 0 <= value < 1e300:
        return value
    return None


def fields(value: Any) -> Row:
    """取得 value 中的字段表, 允许旧版事件缺少选填对象."""
    return value if isinstance(value, dict) else {}


def enum_name(value: Any, names: tuple[str, ...]) -> str:
    """按 SDK 枚举顺序 names 还原数值 value, 兼容字符串形式及未来的值."""
    key = text(value)
    if key.isdecimal() and len(key) < 4 and int(key) < len(names):
        return names[int(key)]
    return key


def _finite_float(raw: str) -> float:
    """检查 JSON 浮点字面量 raw, 避免无穷值造成浏览器无法读取整份报告."""
    value = float(raw)
    if not math.isfinite(value):
        raise ValueError("无效的 JSON 数值.")
    return value


def decode_events(content: bytes) -> tuple[list[Row], int]:
    """按行解码 UTF-8 字节 content, 返回有效 SDK 事件和无效行数, 单行损坏不阻塞其他事件."""
    rows: list[Row] = []
    skipped = 0
    for line in content.splitlines():
        if not line.strip():
            continue
        try:
            event = json.loads(line.decode("utf-8-sig"), parse_float=_finite_float, parse_constant=_finite_float)
            # 只接受本地明细, 用会话和事件的完整键隔离不同游戏、进程与分卷.
            if not isinstance(event, dict) or type(event.get("SchemaVersion")) is not int or event["SchemaVersion"] != 1:
                raise ValueError("无法识别的协议版本.")
            for name in ("SessionId", "EventId", "EventType", "Format"):
                if not isinstance(event.get(name), str) or not event[name].strip():
                    raise ValueError("缺少事件标识.")
            if type(event.get("Sequence")) is not int or not 0 < event["Sequence"] < 2**53:
                raise ValueError("无效的事件顺序.")
            stamp = event.get("TimestampUtc")
            if type(stamp) is not int or not 0 <= stamp < 253402214400000:
                raise ValueError("无效的 UTC 毫秒时间戳.")
            if not isinstance(event.get("Data"), dict):
                raise TypeError("缺少事件字段.")
            # JSON 允许转义的孤立代理码. 在逐行阶段发现它们, 避免保存归档时整批失败.
            if b"\\u" in line:
                json.dumps(event, ensure_ascii=False).encode("utf-8")
            rows.append(event)
        except (TypeError, ValueError, RecursionError):
            skipped += 1
    return rows, skipped


# 兼容 adb -v epoch、threadtime、Unity 编辑器以及导出的纯文本日志.
EPOCH = re.compile(r"^\s*(\d{9,12}\.\d+)\s+\d+\s+\d+\s+([VDIWEF])\s+([^: ]+)")
THREAD_TIME = re.compile(r"^(?:\d{4}-)?\d\d-\d\d\s+\d\d:\d\d:\d\d\.(\d{3})\b")
LOG_HEADER = re.compile(r"(?:\s|^)([VDIWEF])(?:/|\s+)(Unity|FA|Adjust|AppLovinSdk|AndroidRuntime)\b", re.IGNORECASE)
SDK_TIME = re.compile(r"\[(\d{4}-\d{2}-\d{2} \d{2}:\d{2}:\d{2})\]")
SECRET = re.compile(r"(?i)\b(authorization|api[_-]?key|sdk[_-]?key|access[_-]?token|app[_-]?token|password|advertising[_-]?id|gaid|idfa)\b([\s\"']*[:=]\s*[\"']*)(?:Bearer\s+)?[^\s,;\"']+")
MAX_INIT_KEY = re.compile(r"(\[AppLovinSdkInitializationConfiguration\] Initializing with key:\s*)\S+")
MAX_REWARDED_INTER = re.compile(r"\[AppLovinSdk\]\s+Unknown ad format:\s*REWARDED_INTER\s*$")
MAX_RESUBSCRIBE = re.compile(r"\[AppLovinCommunicator\] Attempting to re-subscribe subscriber "
                             r"\(\d+\) to topic \(max_revenue_events\)\s*$")
# 仅识别原生组件的完整诊断. 文件为空、解析失败和写入失败有各自的错误, 不能归入首次缺少缓存.
MAX_POSTBACK_MISSING = re.compile(r"\[PersistentPostbackQueueSaveTask\]\s+Postbacks queue file does not exist\.\s*$")
MAX_VUNGLE_INLINE = re.compile(r"\[VungleMediationAdapter\]\s+Please use a Vungle inline placement ID "
                               r"in order to use Vungle adaptive ads\s*$")
# MAX Unity 9.7.1 的插屏回调既有 OnInterstitialLoadedEvent, 也有 OnInterstitialAdRevenuePaidEvent.
MAX_CALLBACK = re.compile(
    r"\[AppLovin MAX\] Invoking event: On(Interstitial|Rewarded|AppOpen|Banner)(?:Ad)?"
    r"(Loaded|LoadFailed|Displayed|FailedToDisplay|DisplayFailed|Hidden|Clicked|RevenuePaid|ReceivedReward)Event\b"
)
MAX_FORMAT = {"Interstitial": "INTER", "Rewarded": "REWARDED", "AppOpen": "APPOPEN", "Banner": "BANNER"}
MAX_STAGE = {"Loaded": "loaded", "LoadFailed": "load_failed", "Displayed": "shown", "FailedToDisplay": "failed",
             "DisplayFailed": "failed", "Hidden": "closed", "Clicked": "clicked", "RevenuePaid": "revenue",
             "ReceivedReward": "reward"}
MAX_BANNER_ACTION = re.compile(r"\[MaxUnityAdManager\] (Creating|Showing|Hiding|Destroying) BANNER with ad unit id\b")
MAX_BANNER_REFRESH = re.compile(r"\[MaxUnityAdManager\] (Starting|Stopping) BANNER auto refresh\b")
MAX_VIEW_STAGE = {"Creating": "created", "Showing": "shown", "Hiding": "hidden", "Destroying": "destroyed",
                  "Starting": "refresh_start", "Stopping": "refresh_stop"}
MAX_UNIT = re.compile(r"\. Params?: ([a-fA-F0-9]{16})(?:,|$)")
MAX_LATENCY = re.compile(r"\blatency: (\d{1,12})(?=[,\]]|$)")
MAX_REVENUE = re.compile(r"\brevenue: (\d{1,16}(?:\.\d{1,32})?(?:[eE][+-]?\d{1,3})?)(?=[,\]]|$)")
MAX_CODE = re.compile(r"\bcode: ([a-zA-Z0-9_-]{1,48})(?=[,\]]|$)")
RECEIPT = re.compile(r"(?:^|\s)event=([a-zA-Z_][\w.]{0,99})(?=\s|,|$)")
FIREBASE_EVENT = re.compile(r"Logging event \(FE\):\s*(?:origin=[^,]+,\s*)?(?:name=)?([a-zA-Z_][\w]{0,39})(?=[\s,(]|$)")
PARAMETER = re.compile(r"\b(decision(?:_id)?|load|ad_unique_id|ad_format|format|show_id|event_id|revenue_id)=([^\s,}]*)")
SESSION_KEY = re.compile(r"^([a-fA-F0-9]{32})-[DLERS]\d+$")
CALLBACKS = {
    "展示反馈, format=": "shown", "收到收益回调, format=": "revenue",
    "平台展示失败, format=": "failed", "平台报告加载失败, format=": "load_failed",
    "安排加载重试, format=": "retry", "平台库存失效, format=": "expired",
    "MAX Banner 加载成功,": "banner_loaded", "MAX Banner 加载失败,": "banner_failed",
    "安排 Banner 网络重试,": "banner_retry",
}


def redact_log(line: str) -> str:
    """遮盖单行 line 中的常规凭据与 MAX 初始化时输出的 SDK Key, 供实时采集和旧归档共用."""
    return MAX_INIT_KEY.sub(r"\1[已隐藏]", SECRET.sub(r"\1\2[已隐藏]", line))


def _max_callback_line(line: str, match: re.Match[str]) -> str:
    """从匹配 match 的 MAX 日志 line 仅保留事件和允许的标量, 重导入同一行仍能还原相同结果."""
    # 原始 AdInfo、奖励内容或错误说明可能含有渠道参数和标识符. 单元只接受 MAX 的十六位 ID.
    header = line[:match.end()]
    unit = MAX_UNIT.match(line, match.end())
    if unit:
        header += ". Params: " + unit[1]

    # 仅在收益回调中读取金额, 其他阶段的 revenue 可能只是估值. 故障仅保留错误码和固定分类.
    if match[2] == "RevenuePaid":
        paid = MAX_REVENUE.search(line, match.end())
        if paid and number(float(paid[1])) is not None:
            header += ", revenue: " + paid[1]
    elif match[2] in {"LoadFailed", "DisplayFailed", "FailedToDisplay"}:
        code = MAX_CODE.search(line, match.end())
        if code:
            header += ", code: " + code[1]
        if "Unable to resolve host" in line or "reason=DNS" in line:
            header += ", reason=DNS"
    latency = MAX_LATENCY.search(line, match.end())
    if latency:
        header += ", latency: " + latency[1]
    return header


def sdk_lines(content: bytes) -> list[str]:
    """从日志字节 content 提取 SDK 与关联平台记录, 排除无关游戏输出并遮盖常见密钥."""
    selected = []
    for raw in content.decode("utf-8-sig", errors="replace").splitlines():
        line = raw.strip()
        header = LOG_HEADER.search(line)
        # Unity 的 MAX 回调与游戏调试信息共用标签. 采集时先裁剪, 即使参数里出现 SDK 前缀也不能落原文.
        if not header or header[2].lower() == "unity":
            callback = MAX_CALLBACK.search(line)
            if callback:
                line = _max_callback_line(line, callback)
            elif "[AdsManager]" not in line:
                continue
        selected.append(redact_log(line[:16384]))
    return selected


def log_record(line: str) -> Row:
    """从单条已筛选日志 line 解析时间、级别、平台、事件和关联标识, 返回可核对的证据."""
    header = LOG_HEADER.search(line)
    tag = header[2] if header else "Unity"
    level = header[1].upper() if header else "I"
    stamp = EPOCH.match(line)
    clock = SDK_TIME.search(line)
    when = None
    if stamp:
        when = round(float(stamp[1]) * 1000)
    elif clock:
        try:
            when = int(datetime.strptime(clock[1], "%Y-%m-%d %H:%M:%S").timestamp() * 1000)
            fraction = THREAD_TIME.match(line)
            if fraction:
                when += int(fraction[1])
        except (ValueError, OSError, OverflowError):
            when = None

    # 仅明确的接收记录可作投递证据. 业务文案中的事件名、失败告警都不计成功.
    if "[ERROR]" in line or "FATAL EXCEPTION" in line:
        level = "E"
    elif "[WARN]" in line:
        level = "W"
    sdk = "[AdsManager]" in line
    failed = re.search(r"(?:失败|跳过|拒绝|\b(?:failed|skipped|denied|dropped|error)\b)", line, re.IGNORECASE)
    receipt = RECEIPT.search(line) if sdk and level not in "WEF" and not failed else None
    # 部分游戏已有 Firebase 本地详细日志. 只认明确的前端记录, 区分平台消息和接收器输出.
    native = FIREBASE_EVENT.search(line) if not sdk and tag.upper() == "FA" and level not in "WEF" else None
    args = dict(PARAMETER.findall(line)) if sdk or native else {}
    callback = next((key for prefix, key in CALLBACKS.items() if prefix in line), "") if sdk else ""
    # 一个日志文件可能拼接多轮启动. 用 SDK 自带的完整关联键确定归属, 短标识只用于展示.
    sessions = {match[1] for value in args.values() if (match := SESSION_KEY.fullmatch(value))}
    name = receipt[1] if receipt else ""
    if native:
        # 补充收入没有全屏的关联键. 仅对明确的事件名和标量参数承认调用, 不用游戏普通日志补数.
        identified = len(sessions) == 1 or (native[1] == "ad_impression" and args.get("ad_format") == "BANNER")
        if (native[1] in POINTS and identified) or native[1] in SUPPLEMENTAL_REVENUE:
            name = native[1]
    # 仅原生 MAX 的 E 级原文参与分类. 保留日志与级别, 诊断本身不产生广告回调或收入.
    max_issue = ""
    if not sdk and tag == "AppLovinSdk" and level == "E":
        if MAX_REWARDED_INTER.search(line):
            max_issue = "REWARDED_INTER"
        elif MAX_RESUBSCRIBE.search(line):
            max_issue = "max_revenue_events"
        elif MAX_POSTBACK_MISSING.search(line):
            max_issue = "postback_queue_missing"
        elif MAX_VUNGLE_INLINE.search(line):
            max_issue = "vungle_inline_required"

    # 显隐指令、平台回调、AdsManager 业务反馈和 Firebase 调用分别保留. 单纯启动刷新不能确认为展示.
    ad_format = "BANNER" if callback.startswith("banner_") else args.get("ad_format", args.get("format", "")).upper()
    max_event = ""
    if not sdk and tag == "AppLovinSdk":
        # 自适应版位配置只影响 Vungle 的 Banner 尺寸, 当前 MAX 广告单元的成败仍由回调决定.
        if max_issue == "vungle_inline_required":
            ad_format = "BANNER"
        action = MAX_BANNER_ACTION.search(line) or MAX_BANNER_REFRESH.search(line)
        if action:
            ad_format = "BANNER"
            max_event = MAX_VIEW_STAGE[action[1]]
    elif not sdk and tag == "Unity":
        invoked = MAX_CALLBACK.search(line)
        if invoked:
            tag = "MAX Unity"
            ad_format = MAX_FORMAT[invoked[1]]
            max_event = MAX_STAGE[invoked[2]]
    return {
        "line": line, "time": when, "level": level, "tag": "AdsManager" if sdk else tag,
        "maxIssue": max_issue, "maxEvent": max_event,
        "callback": callback, "session": next(iter(sessions)) if len(sessions) == 1 else "",
        "name": name, "format": ad_format,
        "decision": args.get("decision_id", args.get("decision", "")),
        "load": args.get("ad_unique_id", args.get("load", "")), "show": args.get("show_id", ""),
        "event": args.get("event_id", ""), "revenue": args.get("revenue_id", ""),
    }


def local_file_status(logs: list[Row]) -> str:
    """从本轮 logs 倒查 SDK 采用的明细开关或写入异常, 旧包缺少明确配置时保持未知."""
    # 同一进程可能重新初始化, 只采信最新一次明确反馈. 历史分卷存在与当前开关相互独立.
    for entry in reversed(logs):
        if entry["tag"] != "AdsManager":
            continue
        message = entry["line"]
        if "创建本地采集器失败," in message or "事件记录不完整, dropped=" in message:
            return "failed"
        if message.endswith("本地明细, Tracking.LocalFiles=False."):
            return "disabled"
        if message.endswith("本地明细, Tracking.LocalFiles=True."):
            return "enabled"
    return "unknown"


def _banner_status(logs: list[Row]) -> Row:
    """按 logs 顺序跟踪视图的显隐和最近加载结果, 返回可回查的状态及证据行号."""
    state: Row = {"name": "Banner", "status": "未观测", "tone": "quiet", "index": None}
    visibility: tuple[str, str, int] | None = None
    for index, entry in enumerate(logs):
        message = entry["line"]
        stage = entry["maxEvent"] if entry["format"] == "BANNER" else ""

        # MAX 的创建和销毁是新的可见性边界. 兼容游戏以 banner=shown/hidden 输出的旧日志.
        if stage in ("created", "destroyed"):
            visibility = None
            state.update(status="已创建" if stage == "created" else "已销毁", tone="quiet", index=index)
        elif stage in ("shown", "hidden", "closed") or "banner=shown" in message or "banner=hidden" in message:
            shown = stage == "shown" or "banner=shown" in message
            visibility = ("已显示", "ok", index) if shown else ("已隐藏", "quiet", index)
            state.update(status=visibility[0], tone=visibility[1], index=index)
        elif stage in ("refresh_start", "refresh_stop") and visibility is None and state["tone"] != "bad":
            state.update(status="自动刷新中" if stage == "refresh_start" else "已停刷新", tone="quiet", index=index)

        # 预加载和自动刷新都可能在隐藏后返回. 成功可解除网络故障, 不能替代最后一次显隐指令.
        elif stage == "loaded" or entry["callback"] == "banner_loaded":
            if visibility is None:
                state.update(status="已加载", tone="ok", index=index)
            else:
                state.update(status=visibility[0], tone=visibility[1], index=visibility[2])
        elif stage == "load_failed" or entry["callback"] == "banner_failed":
            code = re.search(r"\bcode(?:=|: )(\w+)", message)
            status = {"NetworkError": "网络错误", "NetworkTimeout": "请求超时", "NoNetwork": "设备离线",
                      "NoFill": "无填充"}.get(code[1] if code else "", "加载失败")
            if "reason=DNS" in message:
                status = "DNS 解析失败"
            state.update(status=status, tone="bad", index=index)
        elif entry["tag"] == "AdsManager" and "Banner" in message and "失败" in message:
            state.update(status="异常", tone="bad", index=index)
        # 缺少原生视图日志时仍可定位单笔收益. 隐藏、销毁后也可能收到迟到收入, 因此只补空状态.
        elif state["index"] is None and entry["format"] == "BANNER":
            if stage == "revenue":
                state.update(status="已见收益回调", tone="ok", index=index)
            elif entry["name"] == "ad_impression":
                state.update(status="已见实收记录", tone="ok", index=index)
    return state


def platform_status(logs: list[Row]) -> list[Row]:
    """从 logs 读取明确的初始化反馈和异常, 保留证据索引, 没有可验证回调时返回未知."""
    states = {name: {"name": name, "status": "未观测", "tone": "quiet", "index": None}
              for name in ("MAX", "Firebase", "Adjust")}
    production = any(line["tag"] == "Adjust" and "PRODUCTION: Adjust is running in Production mode" in line["line"]
                     for line in logs)
    for index, entry in enumerate(logs):
        message = entry["line"]
        status = "异常"
        tone = "bad"
        if "MAX SDK 已就绪" in message:
            country = re.search(r"country=([A-Z]+)", message)
            name, status, tone = "MAX", "已就绪" + (f" · {country[1]}" if country else ""), "ok"
        elif "发起 MAX SDK 初始化" in message:
            name, status, tone = "MAX", "初始化中", "warn"
        elif "firebase_local_available" in message:
            name, status, tone = "Firebase", "本地模拟就绪", "ok"
        elif "Firebase 依赖检查迟到成功" in message:
            name, status, tone = "Firebase", "已就绪", "ok"
        elif (entry["tag"].upper() == "FA" and entry["level"] == "I" and "App measurement initialized" in message
              and states["Firebase"]["index"] is None):
            # 原生 FA 只能证明 Analytics 初始化, Unity 依赖就绪与事件投递分别由后续证据判定.
            name, status, tone = "Firebase", "Analytics 已初始化", "ok"
        elif entry["tag"].upper() == "FA" and entry["name"]:
            name, status, tone = "Firebase", "已见客户端事件", "ok"
        elif "归因平台初始化调用完成" in message:
            name, status, tone = "Adjust", "已调用初始化" + (" · 生产模式" if production else ""), "ok"
        elif "Firebase 依赖检查" in message and ("失败" in message or "超时" in message):
            name = "Firebase"
        elif "归因平台初始化失败" in message or "Adjust 初始化步骤异常" in message:
            name = "Adjust"
        elif "MaxSdkLifecycle.cs" in message and entry["level"] in "WEF":
            name = "MAX"
        else:
            continue
        states[name].update(status=status, tone=tone, index=index)

    # 某些设备缺少 FA 初始化日志. 只在没有更直接的状态时引用默认出口的调用完成记录.
    firebase = states["Firebase"]
    if firebase["index"] is None:
        for index, entry in enumerate(logs):
            if (entry["tag"] == "AdsManager" and entry["name"] and "Firebase event=" in entry["line"]
                    and "客户端调用完成" in entry["line"]):
                firebase.update(status="已见客户端调用", tone="ok", index=index)
                break
    return [*states.values(), _banner_status(logs)]


def expected_points(event: Row) -> tuple[str, ...]:
    """按 FirebaseEventSink 的触发条件返回本地 event 可对应的默认全屏点位名."""
    data = event["Data"]
    kind = event["EventType"]
    if event["Format"] == "BANNER":
        return ()
    if kind == "DecisionSelected" and text(data.get("DecisionId")).strip():
        return "ls_ad_decision", "ls_ad_snapshot"
    if kind == "LoadRequested":
        return ("ls_ad_request",)
    if kind in ("LoadSucceeded", "LoadFailed"):
        return ("ls_ad_load",)
    if kind in OPPORTUNITY and text(data.get("ShowId")).strip():
        # 全屏忙和格式停用只记机会. 仅无库存和提交后失败额外映射失败详情.
        reason = enum_name(data.get("RejectReason"), REJECT)
        if kind == "ShowFailed" or (kind == "ShowRejected" and reason == "NoInventory"):
            return "ls_fail_display", "ls_ad_opportunity"
        return ("ls_ad_opportunity",)
    if kind == "RevenuePaid" and number(data.get("RevenueUsd")) is not None:
        return ("ad_impression",)
    return ()
