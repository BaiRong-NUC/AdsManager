"""把预测和实收映射到同一组 SDK 梯度, 仅使用适用于当前评估组的分界."""

import numpy as np


def tiers(prices: np.ndarray, boundaries: list[float]) -> np.ndarray:
    """将美元 eCPM 按九个递增边界映射到 P5 至 P95, 无有效价格返回 Base 编号 1."""
    edges = np.asarray(boundaries, dtype=float)
    if edges.shape != (9,) or not np.isfinite(edges).all() or edges[0] <= 0 or np.any(np.diff(edges) <= 0):
        raise ValueError("十档价格需要九个严格递增的正数分界.")
    # SDK 的 P5 从 2 开始. 等于边界取右侧档位, 实收零价也有对应的价格梯度.
    valid = np.isfinite(prices) & (prices >= 0)
    return np.where(valid, np.searchsorted(edges, prices, side="right") + 2, 1)


def tier_metrics(actual: np.ndarray, predicted: np.ndarray, boundaries: list[float]) -> dict[str, float]:
    """在相同有效价格行上返回档位命中、偏高和高估至少两档的比例."""
    observed = tiers(actual, boundaries)
    estimated = tiers(predicted, boundaries)
    if actual.size == 0 or actual.shape != predicted.shape or (observed == 1).any() or (estimated == 1).any():
        raise ValueError("选档指标需要成对的有效实收和预测价格.")
    gap = estimated - observed
    return {
        "hit": float((gap == 0).mean()),
        "over": float((gap > 0).mean()),
        "over_two": float((gap >= 2).mean()),
    }
