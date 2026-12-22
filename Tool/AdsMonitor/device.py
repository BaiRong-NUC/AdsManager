"""通过 ADB 读取用户选择的 Android 包, 不依赖具体游戏工程或 Unity 工程目录."""

from __future__ import annotations

import os
import re
import shutil
import subprocess
import time
from collections import Counter
from pathlib import Path

from events import EPOCH, Row, decode_events, sdk_lines

PACKAGE = re.compile(r"[A-Za-z][A-Za-z0-9_]*(?:\.[A-Za-z][A-Za-z0-9_]*)+")
SERIAL = re.compile(r"[A-Za-z0-9_:.\[\]-]{1,200}")
VOLUME = re.compile(r"ads-\d{4}-\d{2}-\d{2}-\d{19}\.jsonl")
MAX_DEVICE_BYTES = 12 * 1024 * 1024  # SDK 默认保留 5 MiB, 额外容纳切卷时还未清理的旧文件.


class DeviceError(RuntimeError):
    """把 ADB 环境、授权、断开或目标进程问题转换为本地看板可展示的消息."""


def find_adb() -> str:
    """按环境变量、PATH、Android Studio 常用安装目录寻找 adb, 缺失时返回空串."""
    executable = "adb.exe" if os.name == "nt" else "adb"
    roots = [os.getenv("ANDROID_SDK_ROOT"), os.getenv("ANDROID_HOME"),
             str(Path.home() / "AppData/Local/Android/Sdk"), "D:/Android/Android SDK",
             str(Path.home() / "Android/Sdk"), str(Path.home() / "Library/Android/sdk")]
    candidates = [os.getenv("ADB_PATH"), shutil.which(executable)]
    candidates.extend(str(Path(root) / "platform-tools" / executable) for root in roots if root)
    return next((path for path in candidates if path and Path(path).is_file()), "")


def validate_target(serial: str, package: str = "") -> None:
    """限制设备 serial 和可选 package 的字符范围, 未经校验的输入不进入 Android Shell."""
    if not SERIAL.fullmatch(serial) or serial.startswith("-"):
        raise ValueError("请选择已授权的 Android 设备.")
    if package and (not PACKAGE.fullmatch(package) or len(package) > 255):
        raise ValueError("请填写完整的 Android 应用包名.")


def _command(*args: str, timeout: int = 10, optional: bool = False) -> bytes:
    """以独立参数 args 调用 adb, timeout 按秒计, optional 允许查询缺失, 返回原始字节."""
    adb = find_adb()
    if not adb:
        raise DeviceError("未找到 adb. 请设置 ADB_PATH 或 ANDROID_SDK_ROOT, 也可直接导入本地日志.")
    try:
        result = subprocess.run([adb, *args], check=False, capture_output=True, timeout=timeout,
                                creationflags=getattr(subprocess, "CREATE_NO_WINDOW", 0))
    except subprocess.TimeoutExpired as error:
        raise DeviceError("ADB 响应超时, 请检查手机连接和 USB 授权.") from error
    except OSError as error:
        raise DeviceError(f"无法启动 adb. {error}") from error
    if result.returncode:
        reason = result.stderr.decode("utf-8", errors="replace").strip()
        if optional and not re.search(r"offline|unauthorized|device .*not found|closed|error:|no devices", reason, re.IGNORECASE):
            return result.stdout
        raise DeviceError(reason[:240] or "设备命令失败, 请重新连接手机.")
    return result.stdout


def devices() -> list[Row]:
    """返回在线、待授权和离线设备, 用序列号区分多台同型号手机."""
    values = []
    for line in _command("devices", "-l").decode(errors="replace").splitlines():
        parts = line.split()
        if len(parts) < 2 or parts[1] not in {"device", "unauthorized", "offline", "recovery"}:
            continue
        serial, status = parts[:2]
        if SERIAL.fullmatch(serial):
            model = next((item[6:] for item in parts[2:] if item.startswith("model:")), serial)
            values.append({"serial": serial, "model": model.replace("_", " "), "status": status})
    return values


def packages(serial: str) -> list[Row]:
    """列出 serial 指定设备上的用户应用, 仅按 SDK 日志目录是否存在排序."""
    validate_target(serial)
    raw = _command("-s", serial, "shell", "pm", "list", "packages", "-3").decode(errors="replace")
    apps = {line[8:].strip() for line in raw.splitlines() if line.startswith("package:")}
    # 目录提示只是快速选择依据. 未启动过的游戏也允许手工录入包名.
    listing = _command("-s", serial, "shell", "ls -d /sdcard/Android/data/*/files/AdsTracking",
                       optional=True).decode(errors="replace")
    known = set(re.findall(r"/Android/data/([^/\s]+)/files/AdsTracking", listing))
    return [{"package": app, "has_data": app in known} for app in sorted(apps, key=lambda x: (x not in known, x))
            if PACKAGE.fullmatch(app)]


def elapsed_seconds(value: str) -> int:
    """解析 Android ps 返回的 value, 支持分秒、时分秒和跨天的运行时长."""
    days, _, clock = value.rpartition("-")
    seconds = 0
    for part in clock.split(":"):
        seconds = seconds * 60 + int(part)
    return int(days or 0) * 86400 + seconds


class AndroidApp:
    """绑定一台已授权设备上的一个已安装包, 每次会话单独维护读取位置."""

    def __init__(self, serial: str, package: str) -> None:
        """按 serial 和 package 核对目标版本, 保留设备信息及应用专属目录."""
        validate_target(serial, package)
        if not package:
            raise ValueError("请选择或输入游戏包名.")
        target = next((d for d in devices() if d["serial"] == serial and d["status"] == "device"), None)
        if target is None:
            raise DeviceError("目标设备不可用, 请检查 USB 授权.")
        self.serial = serial
        self.package = package
        self.folder = f"/sdcard/Android/data/{package}/files/AdsTracking"
        info = self.shell("dumpsys", "package", package)
        version = re.search(r"\bversionName=(\S+)", info)
        code = re.search(r"\bversionCode=(\d+)", info)
        if not code:
            raise DeviceError("目标包未安装或当前用户不可访问, 请确认包名.")
        self.info = {"package": package, "serial": serial, "model": target["model"],
                     "version": version[1] if version else "", "code": code[1]}
        self.previous_session = ""
        self.reset("")

    def shell(self, *args: str, optional: bool = False) -> str:
        """在绑定设备上执行指定的固定查询 args, optional 表示允许空结果, 返回 UTF-8 文本."""
        return _command("-s", self.serial, "shell", *args, optional=optional).decode(errors="replace").strip()

    def process(self) -> str:
        """读取精确包名对应的主进程 PID, 未启动时返回空串."""
        pids = self.shell("pidof", self.package, optional=True).split()
        return next((pid for pid in pids if pid.isdecimal()), "")

    def reset(self, pid: str) -> None:
        """切换到 pid 对应的进程并清空旧游标, 只从本次进程启动时刻开始读取."""
        self.offsets: dict[str, int] = {}
        self.remainders: dict[str, bytes] = {}
        self.last_lines: Counter[str] = Counter()
        self.start_second = 0
        self.clock_offset = 0.0
        self.cursor = "0.000"
        self.pid = ""
        if not pid:
            return
        # 读取手机自己的时钟及进程时长, 避免手机与电脑有时差时误读上轮日志.
        now = self.shell("date", "+%s")
        ps = self.shell("ps", "-p", pid, "-o", "PID,ETIME,NAME", optional=True)
        current = next((line.split() for line in ps.splitlines() if line.split()[:1] == [pid]), [])
        if not now.isdigit():
            raise DeviceError("无法读取手机时钟.")
        self.clock_offset = int(now) - time.monotonic()
        if len(current) >= 2 and re.fullmatch(r"(?:\d+-)?\d+(?::\d+){1,2}", current[1]):
            self.start_second = int(now) - elapsed_seconds(current[1]) - 1
        else:
            # 旧版 ps 无法提供进程开始时间. 仅跟踪新写入内容, 旧数据可从设备历史读取.
            self.start_second = int(now) - 1
        self.cursor = f"{self.start_second}.000"
        self.pid = pid

    def flush_delay(self, latest_ms: int) -> float:
        """按设备时钟估算 latest_ms 这条回调还可能等待的落盘秒数, 旧记录立即返回零."""
        if not self.pid or not self.clock_offset or not latest_ms:
            return 0.0
        # SDK 的 AdJsonLinesSink 首条入队后最多等待 10 秒, date +%s 只有整秒精度.
        remaining = latest_ms / 1000 + 10 - (time.monotonic() + self.clock_offset)
        return max(0.0, min(11.0, remaining))

    def volumes(self) -> list[tuple[str, int, int]]:
        """按卷名列出该包专属的 SDK 文件、大小和修改时间, 过滤未知名称和过大文件."""
        raw = self.shell(f"stat -c '%Y %s %n' {self.folder}/ads-*.jsonl", optional=True)
        files = []
        for line in raw.splitlines():
            parts = line.split(maxsplit=2)
            if len(parts) != 3 or not parts[0].isdecimal() or not parts[1].isdecimal():
                continue
            name = parts[2].rsplit("/", 1)[-1]
            if VOLUME.fullmatch(name):
                files.append((name, int(parts[1]), int(parts[0])))
        if sum(size for _, size, _ in files) > MAX_DEVICE_BYTES:
            raise DeviceError("设备日志超出单次读取上限, 请分批导入 JSONL 文件.")
        return sorted(files)

    def changes(self) -> tuple[list[Row], int]:
        """按字节游标读取新增完整行, 返回结构化事件和损坏行数, 半行留待下次轮询."""
        result: list[Row] = []
        invalid = 0
        # 同一轮要么全部交付, 要么下次重读. 第二个分卷断连时不能提前提交第一个分卷的游标.
        offsets = self.offsets.copy()
        remainders = self.remainders.copy()
        for name, size, modified in self.volumes():
            if modified < self.start_second:
                continue
            offset = offsets.get(name, 0)
            if size == offset:
                continue
            if size < offset:
                offset = 0
                remainders.pop(name, None)
            raw = _command("-s", self.serial, "exec-out", "tail", "-c", f"+{offset + 1}",
                           f"{self.folder}/{name}", timeout=15)
            if raw.startswith((b"tail:", b"/system/bin/sh:")):
                raise DeviceError("设备拒绝读取 AdsTracking, 请确认该包已开启本地记录.")
            # 读写并发时 tail 可能带回 stat 后才写入的内容, 以实际读取的字节数推进.
            offsets[name] = offset + len(raw)
            data = remainders.pop(name, b"") + raw
            completed, _, partial = data.rpartition(b"\n")
            remainders[name] = partial
            rows, skipped = decode_events(completed)
            invalid += skipped
            result.extend(row for row in rows if row["TimestampUtc"] >= self.start_second * 1000
                          and row["SessionId"] != self.previous_session)
        self.offsets = offsets
        self.remainders = remainders
        return result, invalid

    def logs(self) -> list[str]:
        """读取当前进程的 Logcat 增量, 在同毫秒边界按出现次数消除重复, 保留真实重复调用."""
        if not self.pid:
            return []
        raw = _command("-s", self.serial, "logcat", "-d", "-v", "epoch", f"--pid={self.pid}",
                       "-T", self.cursor, "Unity:V", "FA:V", "Adjust:V", "AppLovinSdk:V", "AndroidRuntime:E", "*:S")
        result = []
        boundary: Counter[str] = Counter()
        latest = self.cursor
        for line in raw.decode("utf-8", errors="replace").splitlines():
            stamp = EPOCH.match(line)
            if not stamp or line.split(maxsplit=2)[1] != self.pid or float(stamp[1]) < float(self.cursor):
                continue
            if float(stamp[1]) > float(latest):
                latest = stamp[1]
                boundary.clear()
            if stamp[1] == latest:
                boundary[line] += 1
                if stamp[1] == self.cursor and boundary[line] <= self.last_lines[line]:
                    continue
            result.append(line)
        if boundary:
            self.cursor = latest
            self.last_lines = boundary
        return sdk_lines("\n".join(result).encode("utf-8"))

    def restart(self) -> None:
        """仅在用户点击重启后解析该包的桌面入口并重启, 保留已有应用数据."""
        response = self.shell("cmd", "package", "resolve-activity", "--brief", "-a", "android.intent.action.MAIN",
                              "-c", "android.intent.category.LAUNCHER", self.package)
        component = next((line.strip() for line in response.splitlines() if line.startswith(self.package + "/")), "")
        if not re.fullmatch(re.escape(self.package) + r"/[\w.]+", component):
            raise DeviceError("没有找到可启动的游戏入口, 请手动打开游戏.")
        result = self.shell("am", "start", "-S", "-n", component)
        if "Error" in result or "Exception" in result:
            raise DeviceError("Android 启动目标失败, 请手动打开游戏.")
