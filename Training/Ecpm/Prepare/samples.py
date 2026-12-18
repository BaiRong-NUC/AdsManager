"""从一批经过原始校验的历史展示准备 19 项候选特征和按样本键对齐的切分."""

from pathlib import Path
from typing import Any

import numpy as np
import pandas as pd

from Training.Dataset.Impressions.validate import read_samples
from Training.Dataset.settings import ROOT, config, period_name
from Training.Ecpm.artifacts import digest, read_json, revision, stage, write_json
from Training.Ecpm.Prepare.splits import SPLITS, development, partition

CONFIG = config("features")
FIXED: list[str] = CONFIG["fixed"]
GAME: list[str] = CONFIG["game"]
ADS: list[str] = CONFIG["ads"]
ALL = FIXED + GAME + ADS


def load(period: str) -> pd.DataFrame:
    """按批次读取原始展示, 返回时间和样本键稳定排序的全量历史分析表."""
    frame, settings = read_samples(ROOT / "Data" / "Samples" / period_name(period))
    dates = [settings["target_date"]]
    if "first_date" in settings:
        dates.insert(0, settings["first_date"])
    if period != "-".join(dates):
        raise ValueError("样本目录和批次清单日期不一致.")
    frame = frame.sort_values(["event_timestamp", "sample_id"], ignore_index=True)

    # 历史消融沿用原始国家名称和类别占位符. 正式模型会按 SDK 词表统一地区代码.
    for name in FIXED:
        values = frame[name].fillna("").str.strip()
        missing = values.str.lower().isin(["", "(not set)", "unknown", "(none)", "null"])
        frame[name] = values.mask(missing, "缺失").astype(object)
    return frame


def countries(values: pd.Series) -> pd.Series:
    """将地区名称、别名和代码按 SDK 词表转为二字码, 无法确认时返回 UNKNOWN."""
    aliases = {name.casefold(): code for code, names in config("countries").items() for name in [code, *names]}
    # 只处理去重后的地区名, 避免逐行转换数百万个相同字符串.
    lookup = {value: aliases.get(value.strip().casefold(), "UNKNOWN") for value in values.dropna().unique()}
    return values.map(lookup).fillna("UNKNOWN")


def evaluation_mask(frame: pd.DataFrame, scope: dict[str, str]) -> pd.Series:
    """返回首测评估范围内的行标记, 仅用于核对样本数量和计算区域指标."""
    return (
        frame["platform"].eq(scope["platform"])
        & frame["country"].eq(scope["country"])
        & frame["ad_format"].eq(scope["ad_format"])
    )


def prepare(period: str, run: Path, settings: dict[str, Any]) -> None:
    """按批次和实验配置固定两套全量切分, 保存所有地区的两种广告样本及来源摘要."""
    allowed = set(GAME + ADS + ["country", "ad_format"])
    for features in settings["feature_sets"].values():
        if (
            len(set(features)) != len(features)
            or not {"country", "ad_format", "ecpm_lag_1"} <= set(features) <= allowed
        ):
            raise ValueError("模型需包含地区、格式、上次实收价, 其他输入应为无重复的 SDK 数值特征.")
    scope = settings["evaluation"]
    if scope["ad_format"] not in ("INTER", "REWARDED") or scope["country"] == "UNKNOWN":
        raise ValueError("请选择已知地区及一种支持的广告格式.")
    with stage(run / "Prepare") as folder:
        source = ROOT / "Data" / "Samples" / period_name(period)
        data = load(period)
        data["country"] = countries(data["country"])
        selected = evaluation_mask(data, scope)

        # 先隔离测试, 再做内部验证. 同一行可能同时属于时间和安装测试, 禁止跨视角相加.
        assignments = partition(data, settings["seed"])
        assignments.insert(0, "sample_id", data["sample_id"])
        dev = development(assignments)
        counts = {}
        for name in SPLITS:
            valid = assignments[name]
            test = assignments[f"test_{name}"]
            if not (dev & ~valid).any() or not (valid & selected).any() or not (test & selected).any():
                raise ValueError(f"{name}切分缺少训练、验证或测试样本.")
            counts[name] = {
                "train": int((dev & ~valid).sum()),
                "validation": int(valid.sum()),
                "test": int(test.sum()),
                "evaluation_test": int((test & selected).sum()),
            }

        # 两份文件各自留摘要, 清单记录原始文件、口径及完整实验配置, 下游直接读取本次快照.
        data.to_parquet(folder / "samples.parquet", index=False)
        assignments.to_parquet(folder / "splits.parquet", index=False)
        manifest = {
            "period": period,
            "revision": revision(),
            "settings": settings,
            "columns": CONFIG,
            "time_proxy": "ad_impression.event_timestamp",
            "evaluation_rows": int(selected.sum()),
            "evaluation_cold": int((selected & data["ecpm_lag_1"].isna()).sum()),
            "regions": int(data["country"].nunique()),
            "formats": data["ad_format"].value_counts().to_dict(),
            "source_sha256": digest(source / "samples.parquet"),
            "rows": len(data),
            "installs": int(data["user_key"].nunique()),
            "cold": int(data["ecpm_lag_1"].isna().sum()),
            "splits": counts,
            "samples_sha256": digest(folder / "samples.parquet"),
            "splits_sha256": digest(folder / "splits.parquet"),
        }
        write_json(folder / "manifest.json", manifest)
    print(
        f"{period} 共 {len(data):,} 条, 首测评估 {selected.sum():,} 条, 其中无历史 {manifest['evaluation_cold']:,} 条. {counts}"
    )


def prepared(run: Path) -> tuple[pd.DataFrame, dict[str, Any]]:
    """按运行目录校验两份输入并按 sample_id 对齐, 返回带切分标记的样本和实验配置."""
    folder = run / "Prepare"
    manifest = read_json(folder / "manifest.json")
    for name in ("samples", "splits"):
        if digest(folder / f"{name}.parquet") != manifest[f"{name}_sha256"]:
            raise ValueError(f"{name} 与准备阶段的摘要不一致.")
    data = pd.read_parquet(folder / "samples.parquet").set_index("sample_id")
    assignments = pd.read_parquet(folder / "splits.parquet").set_index("sample_id")
    # 即使两个 Parquet 的物理行顺序不同, 切分标记也只能跟随样本键.
    if len(data) != manifest["rows"] or len(assignments) != len(data):
        raise ValueError("样本与切分行数不一致.")
    data = data.join(assignments, validate="one_to_one")
    if any(data[name].dtype != np.dtype(bool) for name in assignments):
        raise ValueError("样本切分存在缺失或无效标记.")
    if ((data["时间"] | data["安装"]) & ~development(data)).any():
        raise ValueError("测试样本进入了内部验证集.")
    return data, manifest["settings"]
