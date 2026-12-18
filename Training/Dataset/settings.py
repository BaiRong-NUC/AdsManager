"""训练项目的路径、配置和 BigQuery 数据集名称校验. 导入时只访问本地文件."""

import re
from pathlib import Path
from typing import Any, Literal

import yaml

ROOT = Path(__file__).resolve().parents[1]


def config(name: Literal["dataset", "features", "countries", "ecpm"]) -> dict[str, Any]:
    """按配置名读取独立的 YAML 字典, 允许单次运行在内存中补充日期等参数."""
    path = ROOT / "Config" / f"{name}.yaml"
    values = yaml.safe_load(path.read_text(encoding="utf-8"))
    if not isinstance(values, dict) or not all(isinstance(key, str) for key in values):
        raise ValueError(f"{path.name} 需要使用字符串字段名的配置表.")
    return values


def dataset_name(dataset: str) -> str:
    """校验需要写入 SQL 表路径的项目与数据集名称, 返回可安全拼接的名称."""
    if not re.fullmatch(r"[a-z][a-z0-9-]+\.[A-Za-z0-9_]+", dataset):
        raise ValueError("数据集名称不合法.")
    return dataset


def period_name(period: str) -> str:
    """限制样本目录只使用单日或起止日, 避免读取其他运行目录."""
    if not re.fullmatch(r"[0-9]{8}(?:-[0-9]{8})?", period):
        raise ValueError("样本批次应为 YYYYMMDD 或 YYYYMMDD-YYYYMMDD.")
    return period
