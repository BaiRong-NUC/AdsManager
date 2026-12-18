"""从预测前可见的价格生成个人基线和训练侧地区均值."""

from collections.abc import Iterator

import numpy as np
import pandas as pd

HISTORY = ("ecpm_lag_1", "ecpm_mean_3", "ecpm_mean_10")


def baselines(frame: pd.DataFrame, mask: pd.Series) -> Iterator[tuple[str, pd.Series]]:
    """按验证掩码返回四条历史分析基线, 无个人历史时使用更早的训练侧均价."""
    fields = ["ad_format", "country", "event_timestamp", "target_ecpm"]
    past = frame.loc[~mask, fields]
    valid = frame.loc[mask]
    price = pd.Series(np.nan, index=valid.index)

    # 先合并同微秒的价格, 再形成累计均价. 未见地区时优先用同格式, 最后用全局.
    for keys in ([], ["ad_format"], ["country", "ad_format"]):
        times = [*keys, "event_timestamp"]
        totals = past.groupby(times)["target_ecpm"].agg(["sum", "count"]).reset_index()
        cumulative = (totals.groupby(keys) if keys else totals)[["sum", "count"]].cumsum()
        totals["avg"] = cumulative["sum"] / cumulative["count"]
        for key in keys:
            totals[key] = totals[key].astype(valid[key].dtype)
        earlier = pd.merge_asof(
            valid[times],
            totals.sort_values("event_timestamp"),
            on="event_timestamp",
            by=keys or None,
            allow_exact_matches=False,
        )
        price = earlier["avg"].set_axis(valid.index).fillna(price)

    # 真实零价保留, 仅缺失的个人价格才回退到分组均值.
    yield "地区格式", price
    for name in HISTORY:
        yield name, valid[name].fillna(price)
