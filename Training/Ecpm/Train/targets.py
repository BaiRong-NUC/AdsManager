"""所有拟合目标和反变换共用美元 eCPM, 变化量允许为负."""

import math

import numpy as np
import pandas as pd

TARGETS = ("direct", "log", "delta")


def labels(frame: pd.DataFrame, target: str) -> np.ndarray:
    """根据目标名将给定训练行的实收价格转换为模型标签."""
    truth = frame["target_ecpm"].to_numpy(dtype=float)
    if target == "direct":
        return truth
    if target == "log":
        return np.log1p(truth)
    if target == "delta":
        last = frame["ecpm_lag_1"].to_numpy(dtype=float)
        if not np.isfinite(last).all():
            raise ValueError("变化量标签需要有效的上次实收价.")
        return truth - last
    raise ValueError(f"未定义的价格目标 {target}.")


def restore(raw: np.ndarray, last: np.ndarray, target: str) -> np.ndarray:
    """用模型原始输出、上次实收和目标名还原非负价格, 非有限结果交由调用者回退."""
    if target == "delta":
        price = last + raw
    elif target == "log":
        # 越界时保留无效标记, 防止指数溢出或把异常结果当作真实零价.
        valid = np.isfinite(raw) & (raw <= math.log(np.finfo(float).max))
        price = np.expm1(raw, where=valid, out=np.full_like(raw, np.nan, dtype=float))
    elif target == "direct":
        price = raw
    else:
        raise ValueError(f"未定义的价格目标 {target}.")
    return np.where(np.isfinite(price), np.maximum(price, 0.0), np.nan)


def resolve(last: float | None, prediction: float | None, *, pending: bool = False) -> tuple[float | None, str]:
    """按已结算末价、还原价格和待结算状态返回首版可用价格与来源, 空价使用 Base."""
    if last is None or not math.isfinite(last) or last < 0:
        return None, "base"
    if pending or prediction is None or not math.isfinite(prediction) or prediction < 0:
        return last, "last_settled"
    return prediction, "model"
