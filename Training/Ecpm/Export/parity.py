"""独立反读导出的对称树, 核对数值精度、类别分支、反变换与选档."""

from typing import Any

import numpy as np
import pandas as pd
from catboost import CatBoostRegressor

from Training.Ecpm.Evaluate.tiers import tiers
from Training.Ecpm.Train.fit import predict
from Training.Ecpm.Train.targets import resolve, restore


def infer(package: dict[str, Any], frame: pd.DataFrame) -> np.ndarray:
    """用交付包逐层遍历给定样本, 依据分裂位序索引叶值并还原美元价格."""
    inputs = [frame[name].to_numpy() for name in package["features"]]
    scores = np.zeros(len(frame))
    for tree in package["trees"]:
        leaves = np.zeros(len(frame), dtype=np.int64)
        for bit, node in enumerate(tree["splits"]):
            column = inputs[node["index"]]
            if node["kind"] == "equals":
                right = column == node["category"]
            elif node["kind"] == "greater":
                # CatBoost 在比较前将数值特征转换为 float32. 缺失方向与数值零分开处理.
                numbers = column.astype(np.float32)
                right = np.where(np.isnan(numbers), node["missing_right"], numbers > np.float32(node["border"]))
            else:
                raise ValueError("导出模型中出现未知分裂类型.")
            leaves |= right.astype(np.int64) << bit
        scores += np.asarray(tree["leaves"])[leaves]
    raw = package["scale"] * scores + package["bias"]
    return restore(raw, frame["ecpm_lag_1"].to_numpy(dtype=float), package["target"])


def verify(
    model: CatBoostRegressor, package: dict[str, Any], sample: pd.DataFrame, edges: list[float]
) -> float:
    """比较原模型和导出树在给定样本上的还原价格及参考档位, 返回价格最大绝对差."""
    expected = predict(model, sample, package["target"]).to_numpy()
    actual = infer(package, sample)
    if not np.isfinite(actual).all():
        raise ValueError("导出模型产生非有限价格.")
    np.testing.assert_allclose(expected, actual, rtol=0.0, atol=1e-8)
    np.testing.assert_array_equal(tiers(expected, edges), tiers(actual, edges))
    return float(np.max(np.abs(expected - actual)))


def examples(
    model: CatBoostRegressor, package: dict[str, Any], sample: pd.DataFrame, edges: list[float]
) -> dict[str, Any]:
    """为 SDK 保留输入、价格和参考档位, 另用固定值覆盖冷启动、真实零价、待结算与档位边界."""
    # 仅输出候选特征, 去掉所有样本键、安装键和训练标签. 缺失数值写成 JSON null.
    frame = sample[package["features"]].copy()
    frame["expected_ecpm"] = predict(model, frame, package["target"])
    frame["expected_tier"] = tiers(frame["expected_ecpm"].to_numpy(), edges)
    records = frame.astype(object).where(frame.notna(), None).to_dict("records")

    # 缺失模型和未结算展示用输入与期望结果单独测试, 避免把回退价记作模型输出.
    cases = []
    for last, prediction, pending in [
        (None, None, False),
        (0.0, None, False),
        (7.0, 9.0, True),
        (7.0, 0.0, False),
    ]:
        price, source = resolve(last, prediction, pending=pending)
        cases.append(
            {
                "last": last,
                "prediction": prediction,
                "pending": pending,
                "expected_ecpm": price,
                "source": source,
            }
        )
    checks = np.array([0.0, 7.0, *edges])
    return {
        "predictions": records,
        "fallback": cases,
        "prices": checks.tolist(),
        "tiers": tiers(checks, edges).tolist(),
    }
