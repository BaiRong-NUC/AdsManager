"""按实验编号保存各阶段产物, 读写只发生在本地."""

import hashlib
import json
import re
import subprocess
from collections.abc import Iterator
from contextlib import contextmanager
from pathlib import Path
from tempfile import TemporaryDirectory
from typing import Any

from Training.Dataset.settings import ROOT


def run_path(run_id: str) -> Path:
    """将命令行的实验编号限制为单个目录名, 返回本次实验的输出目录."""
    if not re.fullmatch(r"[a-zA-Z0-9][a-zA-Z0-9_-]{0,79}", run_id):
        raise ValueError("运行编号仅支持字母、数字、下划线和短横线, 首位须为字母或数字.")
    return ROOT / "Outputs" / "Ecpm" / run_id


@contextmanager
def stage(destination: Path) -> Iterator[Path]:
    """向调用方提供临时目录, 阶段完整成功后一次发布到目标路径, 拒绝覆盖已完成的实验."""
    if destination.exists():
        raise FileExistsError(f"{destination} 已完成, 请使用已有产物或新的 --run-id.")
    destination.parent.mkdir(parents=True, exist_ok=True)
    with TemporaryDirectory(dir=destination.parent) as temporary:
        folder = Path(temporary) / destination.name
        folder.mkdir()
        yield folder
        # 同一文件系统内重命名, 并发提交时只有首个完整目录可生效.
        folder.rename(destination)


def digest(path: Path) -> str:
    """按流计算给定文件的 SHA-256, 供下游核对输入批次和模型内容."""
    with path.open("rb") as source:
        return hashlib.file_digest(source, "sha256").hexdigest()


def revision() -> str:
    """记录本次执行所在的 Git 提交, 仅有源码副本时标明来源未知."""
    try:
        result = subprocess.run(
            ["git", "rev-parse", "HEAD"], cwd=ROOT, capture_output=True, text=True, check=True
        )
    except (FileNotFoundError, subprocess.CalledProcessError):
        return "unknown"
    return result.stdout.strip()


def write_json(path: Path, values: dict[str, Any]) -> None:
    """把指定清单写成标准 UTF-8 JSON, 拒绝把 NaN 和无穷大作为跨端数值."""
    text = json.dumps(values, indent=2, ensure_ascii=False, allow_nan=False)
    path.write_text(text + "\n", encoding="utf-8")


def read_json(path: Path) -> dict[str, Any]:
    """读取指定阶段的 JSON 清单, 缺少有效对象时终止当前阶段."""
    values = json.loads(path.read_text(encoding="utf-8"))
    if not isinstance(values, dict):
        raise TypeError(f"{path} 缺少清单对象.")
    return values
