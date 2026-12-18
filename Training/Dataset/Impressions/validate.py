"""按安装和广告格式复算价格窗口, 对单日与月度原始 Parquet 使用同一套校验."""

import csv
import json
from pathlib import Path
from typing import Any

import numpy as np
import pandas as pd

from Training.Dataset.settings import ROOT, config


def verify_history(frame: pd.DataFrame, fields: dict[str, Any], settings: dict[str, Any]) -> None:
    """从同格式的已结算展示核对日期、计数和历史价格, 同一微秒的展示共享前一批历史."""
    if frame.empty or frame["sample_id"].isna().any() or not frame["sample_id"].is_unique:
        raise ValueError("样本为空或样本标识缺失、重复.")
    first = settings.get("first_date", settings["target_date"])
    dates = pd.date_range(first, settings["target_date"]).strftime("%Y%m%d")
    if len(dates) > settings["history_days"] + 1:
        raise ValueError("批次长度超出可从当前历史窗口复核的范围.")
    if not frame["event_date"].isin(dates).all() or not frame["platform"].eq(settings["platform"]).all():
        raise ValueError("展示日期或平台超出本批范围.")
    if not frame["ad_format"].isin(settings["formats"]).all() or frame["user_key"].isna().any():
        raise ValueError("广告格式或安装键无效.")

    # 对整列校验取值范围, 避免将几百万行转为 Python 字典后多次排序.
    for name in fields["game"] + fields["ads"] + [fields["label"]]:
        values = frame[name].to_numpy(dtype=float, na_value=np.nan)
        if np.isinf(values).any() or (values < 0).any():
            raise ValueError(f"{name} 含负数或非有限值.")
    required = [fields["label"], "event_timestamp", "active_days_7d", "history_ad_count", "today_ad_count"]
    if frame[required].isna().any().any() or frame["active_days_7d"].max() > 7:
        raise ValueError("标签、时间、历史计数或活跃天数错误.")

    # 先按安装、格式和展示时间排列. 每个位置分别记录同格式、同日和同微秒的起始下标.
    keys = ["user_key", "ad_format", "event_timestamp"]
    ordered = frame.sort_values(keys, ignore_index=True)
    times = ordered["event_timestamp"].to_numpy(dtype=np.int64)
    days = ordered["event_date"].to_numpy(dtype=np.int64)
    count = ordered["history_ad_count"].to_numpy(dtype=np.int64)
    positions = np.arange(len(ordered))
    stream = ~ordered.duplicated(keys[:2]).to_numpy()
    day = stream | (days != np.roll(days, 1))
    batch = stream | (times != np.roll(times, 1))
    start = np.maximum.accumulate(np.where(stream, positions, 0))
    day_start = np.maximum.accumulate(np.where(day, positions, 0))
    batch_start = np.maximum.accumulate(np.where(batch, positions, 0))
    if np.any(~stream & (days < np.roll(days, 1))):
        raise ValueError("同一安装和格式的属性日倒退.")

    # 日内有效价格数按整批增加, 换日允许预热数据移出滚动窗口. 展示数还包含缺少有效价格的展示.
    prior = batch_start - start
    today = batch_start - day_start
    if np.any(count < prior) or np.any(count != count[day_start] + today):
        raise ValueError("有效价格历史计数不连续.")
    # 每次跨日只会移除超出窗口的预热价格, 已导出的历史无法凭空增加.
    warmup = count - prior
    if np.any(~stream & (warmup > np.roll(warmup, 1))):
        raise ValueError("跨日后出现未知来源的历史价格.")
    if np.any(ordered["today_ad_count"].to_numpy() < today):
        raise ValueError("当日展示数少于此前已结算样本数.")
    seconds = ordered["seconds_since_last_ad"].to_numpy(dtype=float, na_value=np.nan)
    if np.any((count > 0) & ~(seconds > 0)):
        raise ValueError("存在历史时, 展示间隔必须为正.")
    if np.any((prior > 0) & (seconds > (times - times[batch_start - 1]) / 1e6)):
        raise ValueError("展示间隔超过上一笔可见实收的间隔.")

    # 首笔价格可以为零. 没有导出同微秒内部序号时, 只跳过涉及顺序歧义的价格对比.
    prices = ordered[fields["label"]].to_numpy(dtype=float)
    tied = ordered.duplicated(keys, keep=False).to_numpy()
    lags = ordered[["ecpm_lag_1", "ecpm_lag_2", "ecpm_lag_3"]].to_numpy(dtype=float, na_value=np.nan)
    for step in range(1, 4):
        past = np.maximum(batch_start - step, 0)
        known = (prior >= step) & ~tied[past]
        values = lags[:, step - 1]
        if np.any(np.isfinite(values) != (count >= step)) or np.any(values[known] != prices[past[known]]):
            raise ValueError(f"第 {step} 笔历史价格缺失或顺序错误.")

    # 预热期未导出完整长窗口时只校验实际可见部分. 按块复算总体标准差以限制峰值内存.
    short = np.nansum(lags, axis=1) / np.clip(count, 1, 3)
    short[count == 0] = np.nan
    check_window(ordered, "ecpm_mean_3", positions, short)
    for name in ("ecpm_mean_10", "ecpm_std_10"):
        if np.any(ordered[name].notna().to_numpy() != (count > 0)):
            raise ValueError(f"{name} 的缺失位置错误.")
    few = positions[(count > 0) & (count <= 3)]
    check_window(ordered, "ecpm_mean_10", few, short[few])
    check_window(ordered, "ecpm_std_10", few, np.nanstd(lags[few], axis=1))
    full = positions[prior >= 10]
    for offset in range(0, len(full), 100000):
        rows = full[offset : offset + 100000]
        indices = batch_start[rows, None] - np.arange(1, 11)
        clear = ~tied[indices].any(axis=1)
        window = prices[indices[clear]]
        check_window(ordered, "ecpm_mean_10", rows[clear], window.mean(axis=1))
        check_window(ordered, "ecpm_std_10", rows[clear], window.std(axis=1))


def check_window(frame: pd.DataFrame, field: str, indices: np.ndarray, expected: np.ndarray) -> None:
    """对齐可复算的窗口位置, 允许 SQL 的 NUMERIC 标准差与浮点复算之间的舍入差异."""
    actual = frame[field].to_numpy(dtype=float, na_value=np.nan)[indices]
    if not np.allclose(actual, expected, atol=1e-7, rtol=1e-9, equal_nan=True):
        raise ValueError(f"{field} 与历史价格窗口不一致.")


def read_samples(directory: Path) -> tuple[pd.DataFrame, dict[str, Any]]:
    """读取原始展示及其清单, 核对配置、字段顺序、行数和可见历史后返回整批样本."""
    settings = json.loads((directory / "manifest.json").read_text(encoding="utf-8"))
    fields = config("features")
    features = fields["fixed"] + fields["game"] + fields["ads"]
    columns = fields["metadata"] + fields["excluded"] + features + [fields["label"]]
    frame = pd.read_parquet(directory / "samples.parquet")
    if settings["columns"] != fields or len(set(features)) != 19 or list(frame.columns) != columns:
        raise ValueError("输入特征、字段顺序或标签与配置不一致.")
    if len(frame) != settings["rows"]:
        raise ValueError("样本行数与批次清单不一致.")
    if "first_date" in settings:
        dates = pd.date_range(settings["first_date"], settings["target_date"]).strftime("%Y%m%d")
        if set(frame["event_date"].unique()) != set(dates):
            raise ValueError("月度样本日期与清单区间不一致.")
    verify_history(frame, fields, settings)
    return frame, settings


def preview_cell(value: object) -> object:
    """只对预览表中的公式前缀转义, 原始 Parquet 的值保持原样."""
    if isinstance(value, str) and value.lstrip().startswith(("=", "+", "-", "@")):
        return "'" + value
    return value


def validate(directory: Path) -> None:
    """校验单日或月度样本并输出固定抽样预览、格式分布、缺失率与质量报告."""
    frame, settings = read_samples(directory)
    fields = settings["columns"]
    preview = ROOT / "Data" / "Preview" / directory.name
    preview.mkdir(parents=True, exist_ok=True)
    selected = frame.sort_values("sample_id").sample(
        n=min(len(frame), settings["preview_rows"]), random_state=42
    )
    with (preview / "samples_preview.csv").open("w", newline="", encoding="utf-8-sig") as output:
        writer = csv.writer(output)
        writer.writerow(frame.columns)
        for row in selected.itertuples(index=False, name=None):
            writer.writerow([preview_cell(value) if pd.notna(value) else None for value in row])

    # 汇总只包含分组统计. 价格、历史缺失和会话异常各自保留原始数量.
    report = [
        f"# {directory.name} · 广告训练样本质量",
        "",
        f"有效样本 {len(frame):,} 条, 安装 {frame['user_key'].nunique():,} 个, 预览 {len(selected):,} 条.",
        f"回溯 {settings['history_days']} 天, 历史可能截断 {frame['history_truncated'].sum():,} 条.",
        "使用展示时刻近似决策时刻, 按属性日复核当天计数. 同微秒记录共享历史.",
        "",
        "## 价格分布 (美元 eCPM)",
        "",
        "|格式|数量|零收益|均价|P50|P75|P90|P99|",
        "|---|---:|---:|---:|---:|---:|---:|---:|",
    ]
    all_prices = frame["target_ecpm"].to_numpy(dtype=float)
    for ad_format in settings["formats"]:
        prices = all_prices[frame["ad_format"].eq(ad_format).to_numpy(dtype=bool)]
        if not len(prices):
            report.append(f"|{ad_format}|0|—|—|—|—|—|—|")
            continue
        cuts = np.quantile(prices, [0.5, 0.75, 0.9, 0.99], method="inverted_cdf")
        quantiles = "|".join(f"{value:.4f}" for value in cuts)
        report.append(f"|{ad_format}|{len(prices)}|{(prices == 0).sum()}|{prices.mean():.4f}|{quantiles}|")
    report.extend(
        [
            "",
            "## 需复核的样本",
            "",
            f"- eCPM 超过 1000 美元 {frame[fields['label']].gt(1000).sum()} 条.",
            f"- 同格式展示间隔不足 1 秒 {frame['seconds_since_last_ad'].lt(1).sum()} 条.",
            f"- 会话时长超过 24 小时 {frame['session_duration'].gt(86400).sum()} 条.",
            "",
            "## 输入缺失",
            "",
            "|字段|缺失数|缺失率|",
            "|---|---:|---:|",
        ]
    )
    for key in fields["fixed"] + fields["game"] + fields["ads"]:
        column = frame[key]
        missing = column.isna()
        if key in fields["fixed"]:
            missing |= column.str.strip().str.lower().isin(["", "null", "unknown", "(not set)", "(none)"])
        report.append(f"|{key}|{missing.sum()}|{missing.mean():.2%}|")

    # 单日与月度的报告按目录隔离, 避免月度结果覆盖最后一个目标日的报告.
    history = pd.cut(frame["history_ad_count"], [-1, 0, 3, 10, np.inf], labels=["0", "1-3", "4-10", "11+"])
    report.extend(["", "## 历史笔数", ""])
    report.extend(f"- {key} {count}" for key, count in history.value_counts(sort=False).items())
    report.extend(["", "## 国家与地区", "", "|地区|样本数|", "|---|---:|"])
    report.extend(f"|{key}|{count}|" for key, count in frame["country"].fillna("未知").value_counts().items())
    destination = ROOT / "Reports" / directory.name / "dataset_quality.md"
    destination.parent.mkdir(parents=True, exist_ok=True)
    destination.write_text("\n".join(report) + "\n", encoding="utf8")
    print(f"验证通过, {destination}")
