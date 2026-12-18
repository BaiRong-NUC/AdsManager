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


def partition(frame: pd.DataFrame, seed: int) -> pd.DataFrame:
    """按原切分和随机种子锁定两组测试样本, 仅在剩余开发集上生成两组内部验证标记."""
    result = pd.DataFrame(index=frame.index)
    for name, mask in splits(frame, seed):
        result[f"test_{name}"] = mask
    # 任何测试行均不得出现在另一种切分的训练或验证里. 两个测试视角允许交叠.
    dev = ~result.any(axis=1)
    for name, mask in splits(frame.loc[dev, ["user_key", "event_timestamp"]], seed):
        result[name] = mask.reindex(frame.index, fill_value=False)
    return result


def development(data: pd.DataFrame) -> pd.Series:
    """从准备好的样本返回两组测试集并集之外的行, 供候选训练和选型后重新拟合."""
    return ~(data["test_时间"] | data["test_安装"])
