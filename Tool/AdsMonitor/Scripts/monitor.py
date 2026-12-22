"""AdsManager 桌面观测工具入口. 浏览器只访问本机服务, 所有设备操作由本地 ADB 完成."""

from __future__ import annotations

import argparse
import gzip
import json
import os
import signal
import webbrowser
from http.client import HTTPConnection, HTTPException
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer
from pathlib import Path
from urllib.parse import parse_qs, urlsplit

from device import DeviceError, devices, find_adb, packages, validate_target
from events import Row, text
from sessions import ARCHIVE, DIRECTORY, Monitor, import_records, report

VERSION = "1.0.0"
HOST = "127.0.0.1"
PORT = 18766
# 前端限制原始文件总长 24 MiB. JSON 编码还需要容纳引号、反斜线和换行的转义.
MAX_INPUT = 64 * 1024 * 1024
STATIC = {
    "/": ("index.html", "text/html"),
    "/app.css": ("app.css", "text/css"),
    "/app.js": ("app.js", "text/javascript"),
    "/dashboard.js": ("dashboard.js", "text/javascript"),
    "/detail.js": ("detail.js", "text/javascript"),
    "/replay.js": ("replay.js", "text/javascript"),
    "/icons.js": ("icons.js", "text/javascript"),
}


def encode(value: object) -> bytes:
    """将响应 value 转成严格 JSON, 所有界面和报告统一使用 UTF-8."""
    return json.dumps(value, ensure_ascii=False, allow_nan=False, separators=(",", ":")).encode()


def export_file(view: Row, kind: str) -> tuple[bytes, str, str]:
    """根据快照 view 和 kind 输出文件内容、媒体类型与安全的下载文件名."""
    name = "AdsManager-" + view["meta"]["id"][:10]
    if kind == "markdown":
        return report(view).encode(), "text/markdown", name + ".md"
    if kind == "json":
        return encode(view), "application/json", name + ".json"
    if kind == "events":
        return b"".join(encode(row) + b"\n" for row in view["events"]), "application/x-ndjson", name + ".jsonl"
    if kind == "logs":
        return "\n".join(line["line"] for line in view["logs"]).encode(), "text/plain", name + ".log"
    raise ValueError("未知的报告格式.")


class LocalServer(ThreadingHTTPServer):
    """仅监听 IPv4 回环地址, 共享同一 ADB 控制器和归档目录."""

    # Windows 开启端口复用可能让第二次双击创建另一个监控线程.
    allow_reuse_address = os.name != "nt"

    def __init__(self, port: int, monitor: Monitor) -> None:
        """将本地端口 port 绑定到指定的 monitor 实例."""
        self.monitor = monitor
        super().__init__((HOST, port), Handler)


class Handler(BaseHTTPRequestHandler):
    """提供固定静态文件、目标选择、会话控制和报告导出接口."""

    @property
    def local_server(self) -> LocalServer:
        """核对框架注入的服务, 返回持有设备和归档状态的本机服务."""
        if not isinstance(self.server, LocalServer):
            raise TypeError("观测台服务类型不正确.")
        return self.server

    def log_message(self, format: str, *args: object) -> None:
        """忽略轮询的逐次访问日志, format 与 args 沿用标准库接口."""

    def reply(self, payload: bytes, mime: str = "application/json", code: int = 200, filename: str = "") -> None:
        """发送 payload 并设置 mime、状态 code 与可选下载文件名 filename."""
        self.send_response(code)
        self.send_header("Content-Type", mime + "; charset=utf-8")
        self.send_header("Cache-Control", "no-store")
        self.send_header("X-Content-Type-Options", "nosniff")
        self.send_header("Content-Security-Policy", "default-src 'self'; style-src 'self' 'unsafe-inline'; "
                         "object-src 'none'; frame-ancestors 'none'; base-uri 'none'; form-action 'none'")
        if filename:
            self.send_header("Content-Disposition", f'attachment; filename="{filename}"')
        if len(payload) > 32768 and "gzip" in self.headers.get("Accept-Encoding", ""):
            payload = gzip.compress(payload, compresslevel=2)
            self.send_header("Content-Encoding", "gzip")
        self.send_header("Content-Length", str(len(payload)))
        self.end_headers()
        self.wfile.write(payload)

    def handle_call(self, write: bool) -> None:
        """按 write 选择读写请求, 核对本机来源并把单次 ADB 或文件错误反馈到界面."""
        host = self.headers.get("Host", "")
        port = self.local_server.server_port
        origin = self.headers.get("Origin")
        if host not in {f"{HOST}:{port}", f"localhost:{port}"} or (origin and origin != f"http://{host}"):
            self.reply(encode({"error": "仅允许本地页面访问."}), code=403)
            return
        try:
            target = urlsplit(self.path)
            if write:
                if self.headers.get_content_type() != "application/json" or self.headers.get("X-AdsMonitor") != "1":
                    raise ValueError("请从观测台页面发起操作.")
                size = int(self.headers.get("Content-Length", "0"))
                if not 0 < size <= MAX_INPUT:
                    raise ValueError("一次导入的内容过大, 请分批导入.")
                body = json.loads(self.rfile.read(size))
                if not isinstance(body, dict):
                    raise ValueError("请求参数格式错误.")
                self.reply(encode(self.action(target.path, body)))
            else:
                params = {key: values[0] for key, values in parse_qs(target.query).items()}
                self.read_view(target.path, params)
        except (BrokenPipeError, ConnectionResetError, ConnectionAbortedError):
            return
        except (TypeError, ValueError, OSError, DeviceError, RecursionError) as error:
            self.reply(encode({"error": str(error)}), code=400)

    def read_view(self, path: str, query: dict[str, str]) -> None:
        """根据固定 path 与参数 query 读取静态资源、设备信息或单个会话."""
        monitor = self.local_server.monitor
        if path in STATIC:
            filename, mime = STATIC[path]
            self.reply((DIRECTORY / "Web" / filename).read_bytes(), mime)
            return
        if path == "/api/info":
            data = {"tool": "AdsManager Monitor", "version": VERSION, "adb": find_adb()}
        elif path == "/api/devices":
            data = devices()
        elif path == "/api/packages":
            data = packages(query.get("serial", ""))
        elif path == "/api/status":
            data = monitor.status()
        elif path == "/api/history":
            data = monitor.history()
        elif path == "/api/session":
            data = monitor.snapshot(query.get("id", ""))
        elif path == "/api/export":
            payload, mime, filename = export_file(monitor.snapshot(query.get("id", "")), query.get("kind", ""))
            self.reply(payload, mime, filename=filename)
            return
        else:
            self.reply(encode({"error": "未找到该资源."}), code=404)
            return
        self.reply(encode(data))

    def action(self, path: str, body: Row) -> object:
        """执行页面明确选择的 path 操作, 从 body 取设备、包名或用户选择的文件内容, 返回结果."""
        monitor = self.local_server.monitor
        serial = text(body.get("serial"))
        package = text(body.get("package")).strip()
        if path == "/api/start":
            monitor.start(serial, package)
        elif path == "/api/stop":
            monitor.stop()
        elif path == "/api/restart":
            monitor.restart(serial, package)
        elif path == "/api/device-history":
            return monitor.load_device(serial, package)
        elif path == "/api/import":
            files = body.get("files")
            if not isinstance(files, list) or not 1 <= len(files) <= 128:
                raise ValueError("请选择 1 至 128 个日志文件.")
            for item in files:
                if not isinstance(item, dict) or not isinstance(item.get("content"), str):
                    raise TypeError("文件内容格式错误.")
                if not text(item.get("name")).lower().endswith((".jsonl", ".log", ".txt", ".json")):
                    raise ValueError("仅支持 JSONL、LOG、TXT 和观测台完整 JSON 文件.")
                if len(item["name"]) > 512 or "\x00" in item["name"]:
                    raise ValueError("无法识别的文件名.")
                item["name"].encode("utf-8")
            # 离线标签由用户自行填写, 与当前监控的手机和包名完全独立.
            if package:
                validate_target("local", package)
            return import_records(monitor.root, files, {"package": package})
        elif path == "/api/folder":
            if os.name != "nt":
                raise ValueError(f"日志目录为 {monitor.root}")
            monitor.root.mkdir(parents=True, exist_ok=True)
            os.startfile(str(monitor.root))
        else:
            raise ValueError("未知操作.")
        return monitor.status()

    def do_GET(self) -> None:
        """处理本地浏览器的只读查询."""
        self.handle_call(False)

    def do_POST(self) -> None:
        """处理本地浏览器发起的操作."""
        self.handle_call(True)


def running(port: int) -> bool:
    """检测 port 是否已经运行本工具, 避免重复双击时打开其他服务."""
    connection = HTTPConnection(HOST, port, timeout=2)
    try:
        connection.request("GET", "/api/info")
        result = connection.getresponse()
        return result.status == 200 and json.loads(result.read(4096)).get("tool") == "AdsManager Monitor"
    except (OSError, ValueError, AttributeError, HTTPException):
        return False
    finally:
        connection.close()


def main() -> None:
    """解析本地端口和浏览器选项, 启动服务并在控制台退出时保存活动记录."""
    parser = argparse.ArgumentParser(description="AdsManager SDK 观测台")
    parser.add_argument("--port", default=PORT, type=int, help="本机监听端口")
    parser.add_argument("--no-browser", action="store_true", help="仅启动本机服务")
    parser.add_argument("--archive", type=Path, default=ARCHIVE, help="本机观测记录目录")
    options = parser.parse_args()
    if not 1 <= options.port <= 65535:
        parser.error("端口范围应为 1 到 65535.")
    url = f"http://{HOST}:{options.port}/"
    monitor = Monitor(options.archive)
    try:
        server = LocalServer(options.port, monitor)
    except OSError as error:
        if not running(options.port):
            parser.error(f"端口 {options.port} 无法使用, 请通过 --port 指定其他端口. {error}")
        print(f"观测台已启动 {url}")
        if not options.no_browser:
            webbrowser.open(url)
        return

    print(f"AdsManager SDK 观测台  {url}\n记录目录  {monitor.root}\n按 Ctrl+C 停止服务.", flush=True)
    if not options.no_browser:
        webbrowser.open(url)
    signal.signal(signal.SIGTERM, signal.default_int_handler)
    try:
        server.serve_forever()
    except KeyboardInterrupt:
        print("正在保存观测记录…", flush=True)
    finally:
        server.server_close()
        monitor.stop()


if __name__ == "__main__":
    main()
