"""使用预测前历史建立分组, 实际价格只用于验证结果的事后分析."""

import numpy as np
import pandas as pd


def histories(frame: pd.DataFrame) -> dict[str, pd.Series]:
    """对首测样本标注无历史、少量历史及连续降价, 各分组允许重叠."""
    first = frame["ecpm_lag_3"]
    second = frame["ecpm_lag_2"]
    latest = frame["ecpm_lag_1"]
    # 历史展示表只能复核已结算价格形态. 时间窗口、实际库存和请求来源由首测点位复核.
    decline = (first > second) & (second > latest) & (latest > 0) & (latest <= first * 0.8)
    return {
        "cold": latest.isna(),
        "priced": latest.notna(),
        "few": frame["history_ad_count"].between(1, 3),
        "decline": decline,
    }


def segments(valid: pd.DataFrame, matrix: pd.DataFrame, split: str) -> list[dict[str, object]]:
    """按给定切分的地区、格式、历史和标签分组, 返回各方案的分组 MAE 与样本规模."""
    history = pd.cut(valid["history_ad_count"], [-1, 0, 10, np.inf], labels=["0", "1-10", "11+"])
    sections = {
        "history": history,
        "format": valid["ad_format"],
        "country": valid["country"],
        "truncated": valid["history_truncated"],
        "tail": valid["target_ecpm"].gt(1000),
        "price": pd.cut(valid["target_ecpm"], [-1, 1, 5, 20, 100, np.inf]),
    }
    errors = matrix.sub(valid["target_ecpm"], axis=0)
    rows = []
    # 只遍历实际出现的桶, 各模型在同一桶内使用相同的验证样本.
    for key, series in sections.items():
        for value, part in valid.groupby(series, observed=True):
            subset = errors.loc[part.index]
            rows.append(
                {
                    "split": split,
                    "segment": key,
                    "bucket": str(value),
                    "n": len(part),
                    "users": part["user_key"].nunique(),
                    "mean": part["target_ecpm"].mean(),
                    **subset.abs().mean().to_dict(),
                }
            )
    return rows
