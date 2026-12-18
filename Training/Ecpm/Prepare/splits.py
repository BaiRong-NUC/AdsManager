"""在完整匿名批次上确定验证集, 避免筛选不同地区时改变原来的对照人群."""

from collections.abc import Iterator

import numpy as np
import pandas as pd

from Training.Dataset.settings import config

SEED: int = config("ecpm")["seed"]
SPLITS = ("时间", "安装")


def splits(frame: pd.DataFrame, seed: int = SEED) -> Iterator[tuple[str, pd.Series]]:
    """对按时间排序的整批展示返回两组验证掩码, seed 只决定抽取哪些安装."""
    if frame.empty or not frame["event_timestamp"].is_monotonic_increasing:
        raise ValueError("必须先按展示时间排序非空样本.")
    # 从末尾约 20% 的首个时刻开始留出, 同一微秒内的整批展示同时进入验证集.
    times = frame["event_timestamp"]
    yield SPLITS[0], times.ge(times.iloc[len(frame) * 4 // 5])

    # 按安装首次出现的顺序打乱, 允许验证安装使用其在预测之前的同格式历史.
    users = np.random.default_rng(seed).permutation(frame["user_key"].unique())
    yield SPLITS[1], frame["user_key"].isin(users[: len(users) // 5])
