"""管理观测线程、离线导入和本地归档. 同一时刻只有一个活动目标, 不同运行独立保存."""

from __future__ import annotations

import json
import os
import re
import threading
import time
import uuid
from collections import defaultdict
from datetime import datetime
from pathlib import Path

from analysis import analyze
from device import AndroidApp, DeviceError
from events import (
    FORMATS,
    POINTS,
    Row,
    decode_events,
    fields,
    log_record,
    redact_log,
    sdk_lines,
    text,
)

# Python 模块集中在 Scripts, Web 和 PowerShell 入口仍以 AdsMonitor 目录为基准.
DIRECTORY = Path(__file__).resolve().parents[1]
PROJECT = DIRECTORY.parent.parent if DIRECTORY.parent.name == "Tool" else DIRECTORY
ARCHIVE = PROJECT / "Log" / "AdsMonitor"
POLL_SECONDS = 2


def _json(data: object) -> str:
    """将 data 序列化为可重新导入的严格 UTF-8 JSON 字符串."""
    return json.dumps(data, ensure_ascii=False, allow_nan=False, separators=(",", ":"))


def _write(path: Path, content: str) -> None:
    """先写入同目录临时文件再替换 path, 保证中途退出仍能读取上一份完整内容 content."""
    temporary = path.with_suffix(path.suffix + ".tmp")
    temporary.write_text(content, encoding="utf-8")
    os.replace(temporary, path)


def _markdown(value: object) -> str:
    """转义外部输入 value 中可能影响 Markdown 表格或链接的字符."""
    return re.sub(r"([\\|<>\[\]_*\x60])", r"\\\1", str(value)).replace("\n", " ").replace("\r", " ")


def report(view: Row) -> str:
    """把 view 的完整聚合结果整理为可离线查看的 Markdown 报告."""
    meta = view["meta"]
    totals = view["metrics"]
    app = meta.get("package") or meta.get("label") or "本地日志"
    lines = ["# AdsManager 监测报告", "", f"**{_markdown(app)}**", "",
             f"设备 {_markdown(meta.get('model') or '未知')} · 版本 {_markdown(meta.get('version') or '未知')}", "",
             f"SDK 会话 {_markdown(meta['session'] or '未观测')} · {len(view['events'])} 条事件 · {len(view['logs'])} 条日志", "",
             "## 运行检查", ""]
    for check in view["checks"]:
        lines.append(f"- **{check['title']}**　{_markdown(check['detail'])}")
    if view["events"]:
        # 只使用已确认展示且已归属的全屏实收, 避免混入加载估值和 Banner.
        lines.extend(["", "## 全屏广告", "", "| 格式 | 发单 | 加载成功 | 机会 | 已展示 | 奖励 | 待结算 | 已结算 USD |",
                      "| --- | ---: | ---: | ---: | ---: | ---: | ---: | ---: |"])
        for fmt, values in [*view["formats"].items(), ("合计", totals)]:
            revenue = "—" if values["revenue"] is None else f"{values['revenue']:.8f}"
            lines.append(f"| {_markdown(FORMATS.get(fmt, fmt))} | {values['requests']} | {values['loaded']} | "
                         f"{values['opportunities']} | {values['shown']} | {values['rewards']} | {values['pending']} | {revenue} |")
    # 只列明确可观察的反馈, 全屏点位与 Banner 同名时通过口径列区分. 客户端投递单独核对.
    lines.extend(["", "## 客户端点位", "", "| 名称 | 口径 | 相关回调 | 本地可触发 | 客户端调用 |",
                  "| --- | --- | ---: | ---: | ---: |"])
    for item in [*view["points"], *view["revenuePoints"]]:
        title = "全屏单次广告实收" if item["name"] == "ad_impression" and not item.get("id") else item["title"]
        feedback = len(item["feedback"]) or "—"
        left = item["expected"] if item.get("expected") is not None else "—"
        right = item["seen"] if item["seen"] is not None else "—"
        lines.append(f"| {item['name']} | {title} | {feedback} | {left} | {right} |")
    lines.extend(["", "相关回调来自 MAX 或 AdsManager, 客户端调用只计明确的接收记录. 远程入库需在对应平台核对.", "",
                  "## 展示机会", "", "| 时间 | 格式 | 版位 | 结果 | ShowId | 收益 USD |",
                  "| --- | --- | --- | --- | --- | ---: |"])
    for show in view["shows"]:
        when = datetime.fromtimestamp(show["time"] / 1000).strftime("%Y-%m-%d %H:%M:%S")
        status = show["reject"] or show["error"] or show["status"]
        amount = "—" if show["paid"] is None else str(show["paid"])
        lines.append(f"| {when} | {_markdown(show['format'])} | {_markdown(show.get('placement', ''))} | "
                     f"{_markdown(status)} | {_markdown(show['id'])} | {amount} |")
    return "\n".join(lines) + "\n"


class Session:
    """一次 SDK 运行的本地记录, 以 EventId 去重, 只把已写入部分展示给浏览器."""

    def __init__(self, root: Path, info: Row, source: str) -> None:
        """在 root 下分配独立会话, info 是设备或导入元数据, source 标识来源."""
        self.meta: Row = {**info, "id": uuid.uuid4().hex, "source": source,
                          "created": int(time.time() * 1000), "session": "", "closed": False,
                          "events": 0, "logs": 0, "invalid": 0, "duplicates": 0}
        self.path = root / self.meta["id"]
        self.rows: list[Row] = []
        self.lines: list[str] = []
        self.seen: set[str] = set()
        self.revision = 0
        self.last_signal = 0

    def append(self, rows: list[Row], lines: list[str], invalid: int = 0) -> None:
        """保存 rows 和已筛选的 lines, invalid 表示本批无效行数, 保留后续修复所需的原始键."""
        if self.meta["closed"] or not (rows or lines or invalid):
            return
        accepted = []
        for row in rows:
            if self.meta["session"] and self.meta["session"] != row["SessionId"]:
                raise ValueError("一个观测会话只允许一个 SDK SessionId.")
            self.meta["session"] = row["SessionId"]
            key = row["EventId"]
            if key in self.seen:
                self.meta["duplicates"] += 1
                continue
            self.seen.add(key)
            accepted.append(row)
        self.meta["invalid"] += invalid
        self.rows.extend(accepted)
        self.lines.extend(lines)
        self.meta.update(events=len(self.rows), logs=len(self.lines))
        # 时间范围只增量更新. 纯文本复盘尽量使用日志原时钟, 单独保留本机导入时间.
        stamps = [row["TimestampUtc"] for row in accepted]
        # 客户端输出可早于 JSONL 批量落盘. 停止监控时只为最近的广告回调等待剩余窗口.
        observed = [log_record(line) for line in lines]
        for entry in observed:
            # Banner 加载和重试只有客户端日志, 停止时无需为它们等待全屏 JSONL 分卷.
            full_screen_callback = entry["callback"] and entry["format"] != "BANNER"
            if entry["time"] and (full_screen_callback or entry["name"] in POINTS):
                self.last_signal = max(self.last_signal, entry["time"])
        if not self.rows:
            stamps = [entry["time"] for entry in observed if entry["time"] is not None]
        if stamps:
            if self.rows and len(self.rows) == len(accepted):
                self.meta["first"] = min(stamps)
                self.meta["last"] = max(stamps)
            else:
                self.meta["first"] = min(self.meta.get("first", stamps[0]), min(stamps))
                self.meta["last"] = max(self.meta.get("last", stamps[0]), max(stamps))
        self.revision += 1

        # 增量写入减少对持续运行游戏的影响, 意外关闭后可以从已写入内容恢复历史.
        self.path.mkdir(parents=True, exist_ok=True)
        if accepted:
            with (self.path / "events.jsonl").open("a", encoding="utf-8") as stream:
                for row in accepted:
                    stream.write(_json(row) + "\n")
        if lines:
            with (self.path / "sdk.log").open("a", encoding="utf-8") as stream:
                stream.write("\n".join(lines) + "\n")
        _write(self.path / "meta.json", _json(self.meta))

    def snapshot(self) -> Row:
        """返回本次运行的元数据、诊断与原始记录, 用于导出和界面显示."""
        view = analyze(self.rows, list(self.lines), self.meta["invalid"], self.meta["duplicates"])
        view["meta"] = dict(self.meta)
        return view

    def finish(self) -> None:
        """归档当前会话并生成摘要和可读报告, 空白等待状态不产生历史记录."""
        if self.meta["closed"] or not self.path.exists():
            return
        view = self.snapshot()
        view["meta"]["closed"] = True
        # 先保存两份证据, 结束时同时修复中途追加失败可能遗漏的部分.
        _write(self.path / "events.jsonl", "".join(_json(row) + "\n" for row in self.rows))
        _write(self.path / "sdk.log", "".join(line + "\n" for line in self.lines))
        _write(self.path / "report.md", report(view))
        _write(self.path / "summary.json", _json({k: v for k, v in view.items() if k not in {"events", "logs"}}))
        _write(self.path / "meta.json", _json(view["meta"]))
        self.meta = view["meta"]
        self.revision += 1


def _read_meta(folder: Path) -> Row:
    """校验 folder 内的会话标识, 返回可显示的元数据."""
    meta = json.loads((folder / "meta.json").read_text(encoding="utf-8"))
    if not isinstance(meta, dict) or meta.get("id") != folder.name or type(meta.get("created")) is not int:
        raise ValueError("会话索引已损坏.")
    return meta


def open_session(root: Path, key: str) -> Row:
    """只在指定归档 root 内按随机标识 key 读取既有记录并重新计算检查结果."""
    if not re.fullmatch(r"[0-9a-f]{32}", key):
        raise ValueError("无效的会话编号.")
    folder = (root / key).resolve()
    if folder.parent != root.resolve() or not (folder / "meta.json").is_file():
        raise ValueError("未找到这次观测记录.")
    meta = _read_meta(folder)
    data = folder / "events.jsonl"
    logfile = folder / "sdk.log"
    rows, skipped = decode_events(data.read_bytes()) if data.exists() else ([], 0)
    # 旧版归档可能含有 MAX 初始化密钥. 读取时补做脱敏, 不改动原文件或日志索引.
    lines = [redact_log(line) for line in logfile.read_text(encoding="utf-8").splitlines()] if logfile.exists() else []
    # 意外退出时文件可能领先于索引, 回放用当前确实能读取的记录数.
    meta.update(events=len(rows), logs=len(lines))
    view = analyze(rows, lines, skipped + meta.get("invalid", 0), meta.get("duplicates", 0))
    view["meta"] = meta
    return view


def _link_logs(logs: list[tuple[str, list[str]]], names: dict[str, set[str]],
               ids: set[str], labels: dict[str, str]) -> dict[str, list[str]]:
    """按完整键、同名文件 names 和 JSONL 会话 ids 归组 logs, 补齐来源 labels 后返回各组日志."""
    linked: dict[str, list[str]] = defaultdict(list)
    for index, (name, lines) in enumerate(logs):
        # 优先信任 SDK 自身的关联键. 合并多次启动的日志中, 无法归属的行保留为独立记录.
        keys = [log_record(line)["session"] for line in lines]
        explicit = set(filter(None, keys))
        possible = explicit or names.get(Path(name).stem.casefold()) or (ids if len(logs) == 1 else set())
        fallback = next(iter(possible)) if len(possible) == 1 else f"log:{index}"
        for line, key in zip(lines, keys, strict=True):
            target = key or fallback
            labels.setdefault(target, name[:180])
            linked[target].append(line)
    return linked


def _read_report(content: bytes) -> tuple[list[Row], list[str], Row, int]:
    """从完整 JSON 报告 content 取原始事件、日志、展示用元数据和坏行数, 聚合结果由本机重新计算."""
    document = fields(json.loads(content))
    meta = fields(document.get("meta"))
    events = document.get("events")
    logs = document.get("logs")
    if not re.fullmatch(r"[0-9a-f]{32}", text(meta.get("id"))) or not isinstance(events, list) or not isinstance(logs, list):
        raise ValueError("仅支持观测台导出的完整 JSON 数据. SDK 分卷请使用 .jsonl 后缀.")

    # 重新执行单行校验和日志筛选. 忽略报告原始路径、汇总、状态和目录 ID.
    rows, invalid = decode_events(b"\n".join(_json(row).encode("utf-8") for row in events))
    lines = sdk_lines("\n".join(text(fields(line).get("line")) for line in logs).encode("utf-8"))
    if not rows and not lines:
        raise ValueError("该报告中没有可回放的 SDK 记录.")
    if len({row["SessionId"] for row in rows}) > 1:
        raise ValueError("完整报告中包含多次运行, 请按 JSONL 导入原始事件.")
    info = {key: text(meta[key])[:255] for key in ("model", "version", "code", "package", "pid") if key in meta}
    for value in info.values():
        value.encode("utf-8")
    return rows, lines, info, invalid


def import_records(root: Path, files: list[Row], info: Row, source: str = "import") -> list[Row]:
    """解析 files 中的多分卷或日志, 按运行标识建档到 root, 用 info 和 source 标注来源并返回列表."""
    sessions: dict[str, list[Row]] = defaultdict(list)
    names: dict[str, set[str]] = defaultdict(set)
    labels: dict[str, str] = {}
    reports: dict[str, Row] = {}
    logs: list[tuple[str, list[str]]] = []
    invalid_by_id: dict[str, int] = defaultdict(int)
    unassigned = 0
    for index, item in enumerate(files):
        name = Path(item["name"]).name
        content = item["content"]
        if isinstance(content, str):
            content = content.encode("utf-8")
        # 旧版 PowerShell 的重定向常为带 BOM 的 UTF-16, 统一后再按行处理.
        if content.startswith((b"\xff\xfe", b"\xfe\xff")):
            content = content.decode("utf-16").encode("utf-8")
        content = content.removeprefix(b"\xef\xbb\xbf")
        if name.lower().endswith(".json"):
            rows, lines, details, invalid = _read_report(content)
            # 完整报告的日志来自同一次导出, 没有 JSONL 时也保留独立文件身份.
            key = rows[0]["SessionId"] if rows else f"log:report{index}"
            if key in reports:
                raise ValueError("同一次运行选择了多份完整报告, 请保留其中一份.")
            reports[key] = {"details": details, "lines": lines}
            sessions[key].extend(rows)
            labels[key] = name[:180]
            invalid_by_id[key] += invalid
        elif name.lower().endswith(".jsonl") or (content.lstrip().startswith(b"{") and b'"SchemaVersion"' in content):
            rows, invalid = decode_events(content)
            in_file = {row["SessionId"] for row in rows}
            if len(in_file) == 1:
                invalid_by_id[next(iter(in_file))] += invalid
            else:
                unassigned += invalid
            for row in rows:
                sessions[row["SessionId"]].append(row)
                labels.setdefault(row["SessionId"], name[:180])
                names[Path(name).stem.casefold()].add(row["SessionId"])
        else:
            logs.append((name, sdk_lines(content)))
    if not sessions and not any(lines for _, lines in logs):
        raise ValueError("未找到 AdsManager JSONL v1 事件或 SDK 日志. 请检查所选文件.")

    # 纯日志也可单独回放. 无法确认归属时保留文件名, 避免把其他游戏的调用算成本次成功.
    linked = _link_logs(logs, names, set(sessions) - set(reports), labels)
    for sid in linked:
        sessions.setdefault(sid, [])
    if len(sessions) > 128:
        raise ValueError("一次最多导入 128 个会话, 请按游戏或时间分批选择.")
    result = []
    for sid, items in sessions.items():
        original = reports.get(sid, {})
        details = {**info, **original.get("details", {}), "label": labels[sid]}
        if info.get("package"):
            details["package"] = info["package"]
        archive = Session(root, details, source)
        if not items and not sid.startswith("log:"):
            archive.meta["session"] = sid
        if unassigned:
            archive.meta["unassigned"] = unassigned
        archive.append(items, original.get("lines", []) + linked.get(sid, []), invalid_by_id[sid])
        archive.finish()
        result.append(archive.meta)
    return sorted(result, key=lambda row: (bool(row["events"]), row.get("last", 0)), reverse=True)


class Monitor:
    """协调 ADB 轮询、浏览器操作与归档, 只允许同时监控一个设备和包名."""

    def __init__(self, root: Path = ARCHIVE) -> None:
        """指定独立日志根目录 root, 创建状态锁和可中断的轮询控制器."""
        self.root = root.resolve()
        self.lock = threading.RLock()
        self.control = threading.Lock()
        self.read_lock = threading.Lock()
        self.halt = threading.Event()
        self.worker: threading.Thread | None = None
        self.app: AndroidApp | None = None
        self.current: Session | None = None
        self.last_saved = ""
        self.note = ""
        self.state = "idle"
        self.updated = 0

    def status(self) -> Row:
        """返回轻量状态, 浏览器仅在会话编号或版本变化时获取完整明细."""
        with self.lock:
            current = self.current
            return {"active": self.worker is not None, "state": self.state, "note": self.note,
                    "target": self.app.info if self.app else None, "pid": self.app.pid if self.app else "",
                    "id": current.meta["id"] if current else "", "revision": current.revision if current else 0,
                    "saved": self.last_saved, "updated": self.updated, "root": str(self.root)}

    def history(self) -> list[Row]:
        """返回可恢复的历史列表, 单个目录损坏不会阻止其他会话打开."""
        rows = []
        for path in self.root.glob("*/meta.json"):
            if not re.fullmatch(r"[0-9a-f]{32}", path.parent.name):
                continue
            try:
                rows.append(_read_meta(path.parent))
            except (ValueError, OSError, RecursionError):
                continue
        return sorted(rows, key=lambda row: (row["created"], row.get("last", 0)), reverse=True)

    def snapshot(self, key: str) -> Row:
        """按 key 返回活动快照或已存档的单个运行, 查看历史不会切换设备."""
        with self.lock:
            if self.current and self.current.meta["id"] == key:
                return self.current.snapshot()
        return open_session(self.root, key)

    def start(self, serial: str, package: str) -> None:
        """绑定 serial 和 package 并异步监测, 允许先开始监控再启动游戏."""
        with self.control:
            if self.worker:
                raise ValueError("请先停止当前监控再切换游戏.")
            target = AndroidApp(serial, package)
            with self.lock:
                self.app = target
                self.current = None
                self.last_saved = ""
                self.halt.clear()
                self.state = "connecting"
                self.note = "正在连接游戏进程…"
                self.updated = 0
                self.worker = threading.Thread(target=self._loop, args=(target,), daemon=True)
                self.worker.start()

    def _finish_current(self) -> None:
        """在状态锁内保存已有数据并记住最近一次可回放的会话, 空等待不覆盖它."""
        if self.current:
            self.current.finish()
            if self.current.meta["closed"]:
                self.last_saved = self.current.meta["id"]
            self.current = None

    def _receive(self, app: AndroidApp, rows: list[Row], lines: list[str], invalid: int) -> None:
        """按 app 的运行周期分发 rows 和 lines, 记录 invalid 行数, SDK 重新初始化时另建会话."""
        with self.lock:
            groups: dict[str, list[Row]] = defaultdict(list)
            for row in rows:
                groups[row["SessionId"]].append(row)
            # 先归属有明确标识的记录. 启动阶段仅收到 Logcat 时仍可等待 JSONL 补齐.
            if self.current is None:
                self.current = Session(self.root, {**app.info, "pid": app.pid}, "live")
            pending = [(line, log_record(line)["session"]) for line in lines]
            for sid, batch in groups.items():
                if self.current.meta["session"] and sid != self.current.meta["session"]:
                    previous = self.current.meta["session"]
                    self.current.append([], [line for line, key in pending if key == previous])
                    pending = [(line, key) for line, key in pending if key != previous]
                    self._finish_current()
                    self.current = Session(self.root, {**app.info, "pid": app.pid}, "live")
                self.current.append(batch, [])
            self.current.append([], [line for line, _ in pending], invalid)
            self.state = "watching"
            self.updated = int(time.time() * 1000)
            if self.current.rows:
                self.note = ""
            elif self.current.lines:
                self.note = "已收到进程日志. SDK 明细通常在 10 秒内写入, 仅日志模式可查看平台回调. 完整核对需开启 Tracking.LocalFiles."
            else:
                self.note = "已连接进程, 等待游戏产生 SDK 事件."

    def _collect(self, app: AndroidApp, ending: bool = False) -> None:
        """读取 app 的两种证据. ending 表示旧 PID 已结束, 只接收属于旧运行的尾部记录."""
        # 两种证据相互独立. 一个来源暂时不可读时仍保留另一个来源的完整数据.
        errors = []
        rows: list[Row] = []
        invalid = 0
        try:
            rows, invalid = app.changes()
        except DeviceError as error:
            errors.append(str(error))
        try:
            lines = app.logs()
        except DeviceError as error:
            lines = []
            errors.append(str(error))
        if ending and self.current and self.current.meta["session"]:
            rows = [row for row in rows if row["SessionId"] == self.current.meta["session"]]
        self._receive(app, rows, lines, invalid)
        if errors:
            with self.lock:
                self.note = " · ".join(errors)
                self.state = "partial"

    def _poll(self, app: AndroidApp) -> None:
        """为 app 执行一次轮询. PID 改变时先收取旧进程在退出前刷盘的最后一批."""
        pid = app.process()
        if pid != app.pid:
            if app.pid and self.current:
                self._collect(app, ending=True)
            previous_id = self.current.meta["session"] if self.current else ""
            with self.lock:
                self._finish_current()
            app.reset(pid)
            # 秒级进程时长有取整误差, 快速重启后排除刚归档的会话.
            if previous_id:
                app.previous_session = previous_id
        if not pid:
            with self.lock:
                self.state = "waiting"
                self.note = "等待游戏启动, 也可点击上方的重启应用."
            return
        self._collect(app)

    def _flush_tail(self, app: AndroidApp) -> None:
        """停止时等现有 app 的最后一批事件写入, 只读当前进程, 等待长度由 SDK 的批量间隔决定."""
        current = self.current
        if not current or self.state != "watching" or not current.last_signal:
            return
        if current.rows and current.last_signal <= current.meta["last"]:
            return
        delay = app.flush_delay(current.last_signal)
        if not delay:
            return
        # 冻结截止点, 期间产生的新回调不会无限延长停止过程. 只收已启动会话的尾部.
        with self.lock:
            self.state = "saving"
            self.note = "正在等待 SDK 最后一批事件写入设备…"
        time.sleep(delay)
        self._collect(app, ending=app.process() != app.pid)

    def _loop(self, app: AndroidApp) -> None:
        """持续读取 app 的增量. USB 短暂断开后等待原设备恢复, 停止时再取最后一批."""
        while True:
            stopping = self.halt.is_set()
            try:
                with self.read_lock:
                    self._poll(app)
                    if stopping:
                        self._flush_tail(app)
            except (DeviceError, OSError, ValueError) as error:
                with self.lock:
                    self.note = str(error)
                    self.state = "disconnected"
            if stopping:
                return
            self.halt.wait(POLL_SECONDS)

    def stop(self) -> None:
        """等待最后一次读取完成后生成报告, 不终止手机应用或清除原始日志."""
        with self.control:
            if not self.worker:
                return
            self.halt.set()
            self.worker.join(timeout=45)
            if self.worker.is_alive():
                raise DeviceError("设备仍在响应, 稍后再次点击停止以完成归档.")
            with self.lock:
                self._finish_current()
                self.worker = None
                self.app = None
                self.state = "idle"
                self.note = ""

    def restart(self, serial: str, package: str) -> None:
        """用户明确要求时核实 serial 和 package 与活动会话一致, 避免重启其他游戏."""
        with self.control:
            if not self.worker or not self.app or (serial, package) != (self.app.serial, self.app.package):
                raise ValueError("当前应用与监测目标不一致, 请检查设备和包名.")
            # 与轮询互斥, 防止把启动之后的日志写回旧进程. 重启前读出已完成的增量.
            with self.read_lock:
                if self.app.pid:
                    self._collect(self.app)
                self.app.restart()

    def load_device(self, serial: str, package: str) -> list[Row]:
        """读取设备 serial 中 package 的 SDK 分卷并分会话归档, 不启动该游戏."""
        with self.control:
            if self.worker:
                raise ValueError("请先停止当前监控再读取设备历史.")
            app = AndroidApp(serial, package)
            rows, invalid = app.changes()
            if not rows:
                raise ValueError("没有找到可读的 AdsTracking 明细. 请确认应用已运行并开启 Tracking.LocalFiles.")
            # 历史分卷没有可靠版本标识, 保留包名与设备, 避免将当前安装版本反推到旧运行.
            info = {"package": package, "serial": serial, "model": app.info["model"]}
            by_session: dict[str, list[Row]] = defaultdict(list)
            for row in rows:
                by_session[row["SessionId"]].append(row)
            # 同一设备上未变化的分卷重复读取时复用原归档. 若末尾新增事件则保留两个时间点.
            existing = {}
            for previous in self.history():
                if (previous.get("source") == "device" and previous.get("closed")
                        and previous.get("serial") == serial and previous.get("package") == package):
                    existing.setdefault(previous["session"], previous)
            result = []
            for sid, group in by_session.items():
                old = existing.get(sid)
                if old and old["events"] == len(group) and old["invalid"] == invalid:
                    file = self.root / old["id"] / "events.jsonl"
                    if file.is_file() and decode_events(file.read_bytes()) == (group, 0):
                        result.append(old)
                        continue
                snapshot = Session(self.root, info, "device")
                snapshot.append(group, [], invalid if len(by_session) == 1 else 0)
                snapshot.finish()
                result.append(snapshot.meta)
            return sorted(result, key=lambda item: item.get("last", 0), reverse=True)
