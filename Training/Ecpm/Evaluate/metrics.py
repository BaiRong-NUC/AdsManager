"""对同一批展示计算价格误差和按安装配对重采样的置信区间."""

from typing import Any

import numpy as np
import pandas as pd

from Training.Ecpm.Evaluate.segments import histories
from Training.Ecpm.Evaluate.tiers import tier_metrics
from Training.Ecpm.Prepare.samples import evaluation_mask
from Training.Ecpm.Prepare.splits import SEED, SPLITS
from Training.Ecpm.Train.baselines import HISTORY


def metrics(target: pd.Series, pred: pd.Series) -> dict[str, float]:
    """按样本键比较实际与预测价格, 返回误差、总额偏差、秩相关和分位校准误差."""
    if target.empty or not target.index.equals(pred.index):
        raise ValueError("价格指标需要按样本键对齐的非空序列.")
    if not np.isfinite(target.to_numpy(dtype=float)).all() or not np.isfinite(pred.to_numpy(dtype=float)).all():
        raise ValueError("请先单列缺少价格的样本.")
    error = pred - target
    variance = float(((target - target.mean()) ** 2).sum())
    total = float(target.sum())
    # 常数标签和全零收入没有可定义的相对指标. 只有一个预测值时将全体视为一个校准组.
    varying = pred.nunique() > 1
    calibration = abs(float(error.mean()))
    if varying:
        bins = pd.qcut(pred, 10, duplicates="drop")
        calibration = float(error.groupby(bins, observed=True).sum().abs().sum()) / len(error)
    return {
        "n": len(target),
        "mae": float(error.abs().mean()),
        "rmse": float(np.sqrt((error**2).mean())),
        "r2": 1 - float((error**2).sum()) / variance if variance else np.nan,
        "rho": float(target.rank().corr(pred.rank())) if varying and variance else np.nan,
        "bias": float(error.sum()) / total if total else np.nan,
        "calibration": calibration,
    }


def score_split(
    valid: pd.DataFrame, prices: pd.DataFrame, split: str, settings: dict[str, Any]
) -> pd.DataFrame:
    """在一个验证或测试切分中检查样本归属, 输出全地区价格和首测分组档位结果."""
    if not prices.index.is_unique or len(prices) != len(valid) or not valid.index.isin(prices.index).all():
        raise ValueError("预测与验证样本键不一致.")
    prices = prices.reindex(valid.index)
    cold = valid["ecpm_lag_1"].isna()
    if not prices.loc[cold].isna().all().all() or not np.isfinite(prices.loc[~cold].to_numpy()).all():
        raise ValueError("验证样本的可见历史与价格回退不一致.")

    # 全地区只对比价格, 分档使用首测地区和格式对应的边界. 冷启动仅统计回退次数.
    rows: list[dict[str, Any]] = []
    global_errors = prices.loc[~cold].sub(valid["target_ecpm"][~cold], axis=0)
    for name, error in global_errors.items():
        rows.append(
            {
                "split": split,
                "segment": "global",
                "model": name,
                "n": len(error),
                "mae": error.abs().mean(),
                "base": int(cold.sum()),
            }
        )
    focus = valid.loc[evaluation_mask(valid, settings["evaluation"])]
    groups = histories(focus)
    if not groups["priced"].any():
        raise ValueError(f"{split}切分缺少首测范围的有效价格.")
    for segment, mask in groups.items():
        sample = focus.loc[mask]
        if segment == "cold":
            rows.append(
                {"split": split, "segment": segment, "model": "Base", "n": len(sample), "base": len(sample)}
            )
            continue
        if sample.empty:
            continue
        observed = sample["target_ecpm"]
        for name, estimate in prices.loc[sample.index].items():
            rows.append(
                {
                    "split": split,
                    "segment": segment,
                    "model": name,
                    **metrics(observed, estimate),
                    **tier_metrics(observed.to_numpy(), estimate.to_numpy(), settings["boundaries"]),
                }
            )

    # 价格拟合对比只选有历史的相同行, 以最近一笔实收作为配对基线.
    priced = focus.loc[groups["priced"]]
    intervals = compare(priced, prices.loc[priced.index], split, HISTORY[0], settings["seed"])
    intervals["segment"] = "priced"
    return pd.DataFrame(rows).merge(
        intervals, on=["split", "segment", "model"], how="left", validate="one_to_one"
    )


def choose(scores: pd.DataFrame, names: list[str]) -> str:
    """从两种内部验证均完整的候选中按首测组平均 MAE 选型, 同分优先高估两档更少的方案."""
    rows = scores.loc[(scores["segment"] == "priced") & scores["model"].isin(names)]
    table = rows.pivot(index="model", columns="split", values="mae")
    if set(table.index) != set(names) or set(table.columns) != set(SPLITS) or table.isna().any().any():
        raise ValueError("候选缺少完整的两组验证结果.")
    means = rows.groupby("model")[["mae", "over_two"]].mean()
    return str(means.sort_values(["mae", "over_two"]).index[0])


def compare(
    valid: pd.DataFrame, matrix: pd.DataFrame, split: str, reference: str = "A", seed: int = SEED
) -> pd.DataFrame:
    """对给定切分的预测矩阵按验证安装重采样, 返回各列相对参考列的 MAE 差及 95% 区间."""
    if valid.empty or not valid.index.equals(matrix.index):
        raise ValueError("配对比较要求非空且对齐的验证行.")
    errors = matrix.sub(valid["target_ecpm"], axis=0).abs()
    delta = errors.sub(errors[reference], axis=0)
    grouped = delta.groupby(valid["user_key"])
    totals = grouped.sum().to_numpy()
    counts = grouped.size().to_numpy()

    # 同一安装的多次展示一起抽取. 按批生成 1000 组权重以限制大规模月度实验的内存.
    rng = np.random.default_rng(seed)
    probability = np.full(len(counts), 1 / len(counts))
    draws = []
    for _ in range(10):
        weights = rng.multinomial(len(counts), probability, size=100)
        draws.append((weights @ totals) / (weights @ counts)[:, None])
    low, high = np.quantile(np.concatenate(draws), [0.025, 0.975], axis=0)
    return pd.DataFrame(
        {"split": split, "model": matrix.columns, "delta": delta.mean().to_numpy(), "low": low, "high": high}
    )
