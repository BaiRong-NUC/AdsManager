"""只读本地展示样本, 描述单项关系和组内分布."""

import argparse
from itertools import combinations
from pathlib import Path

import numpy as np
import pandas as pd
from scipy.sparse import csc_matrix
from scipy.stats.contingency import association
from sklearn.feature_selection import mutual_info_regression

from Training.Analysis.inputs import analysis_data
from Training.Ecpm.Prepare.samples import ADS, ALL, FIXED, GAME
from Training.Ecpm.Prepare.splits import SEED


def profile(frame: pd.DataFrame, folder: Path) -> None:
    """计算输入质量及关联度. 数值统计按有效配对计算, 不把缺失历史当成零价."""
    target = frame.target_ecpm
    numeric = frame[GAME + ADS].assign(target=target, log_target=np.log1p(target))
    ranks = numeric.corr(method="spearman")
    linear = numeric.corr()
    # 数值秩相关单独落盘, 允许与同批次的混合字段热力图同时生成.
    ranks.to_csv(folder / "numeric_correlation.csv")
    linear.to_csv(folder / "pearson.csv")
    pairs = []
    for left, right in combinations(FIXED, 2):
        contingency = pd.crosstab(frame[left], frame[right])
        pairs.append({"left": left, "right": right, "cramer_v": association(contingency.to_numpy())})
    pd.DataFrame(pairs).to_csv(folder / "categories.csv", index=False)

    rows, distributions = [], []
    for name in ALL:
        series = frame[name]
        category = name in FIXED
        missing = series.eq("缺失") if category else series.isna()
        row: dict[str, object] = {
            "feature": name,
            "missing": missing.sum(),
            "missing_rate": missing.mean(),
            "unique": series[~missing].nunique(),
        }
        if category:
            # 类别编码只作离散互信息估算, 不参与线性相关计算.
            bins = series
            values = pd.factorize(series)[0]
            row["eta2"] = target.groupby(series).transform("mean").var() / target.var()
        else:
            bins = pd.qcut(series, 10, duplicates="drop").astype(str).fillna("缺失")
            values = series.fillna(-1).to_numpy()
            row.update(
                zero_rate=series.eq(0).mean(),
                std=series.std(),
                minimum=series.min(),
                median=series.median(),
                p99=series.quantile(0.99),
                maximum=series.max(),
                pearson=linear.at[name, "target"],
                log_pearson=linear.at[name, "log_target"],
                spearman=ranks.at[name, "target"],
            )
        # sklearn 的 auto 将稀疏输入当作离散类别, 稠密输入当作连续数值.
        column = csc_matrix(values[:, None]) if category else values[:, None]
        row["mi"] = mutual_info_regression(column, target, random_state=SEED)[0]
        rows.append(row)
        # 按格式分别输出分位数, 避免少数高价展示主导均值.
        grouped = target.groupby([frame.ad_format.rename("format"), bins.rename("bucket")])
        table = grouped.agg(["size", "mean", "median"]).assign(p90=grouped.quantile(0.9)).reset_index()
        distributions.append(table.assign(feature=name))
    pd.DataFrame(rows).to_csv(folder / "quality.csv", index=False)
    pd.concat(distributions).to_csv(folder / "distribution.csv", index=False)


if __name__ == "__main__":
    parser = argparse.ArgumentParser()
    parser.add_argument("--day", default="20261214")
    profile(*analysis_data(parser.parse_args().day))
