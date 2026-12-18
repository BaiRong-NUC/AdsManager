"""生成混合字段的关联矩阵, 不将国家等无序类别当连续数字."""

import argparse
from itertools import combinations
from pathlib import Path

import matplotlib

matplotlib.use("Agg")
import matplotlib.pyplot as plt
import numpy as np
import pandas as pd
from matplotlib.patches import Rectangle
from scipy.stats.contingency import association

from Training.Analysis.inputs import analysis_data
from Training.Ecpm.Prepare.samples import ADS, ALL, FIXED, GAME

LABELS = dict(
    zip(
        ALL,
        [
            "国家",
            "设备品牌",
            "系统版本",
            "语言",
            "广告格式",
            "安装天数",
            "七日活跃天数",
            "会话时长",
            "今日游玩时长",
            "上次价格",
            "倒数第2次价格",
            "倒数第3次价格",
            "近3次均价",
            "近10次均价",
            "近10次标准差",
            "广告间隔",
            "会话展示数",
            "今日展示数",
            "历史价格数",
        ],
    )
)


def matrix(frame: pd.DataFrame) -> pd.DataFrame:
    """返回 19 项特征与标签的关联矩阵, 数值按有效配对计算, 类别缺失单列."""
    numeric = GAME + ADS + ["target_ecpm"]
    stats = frame[numeric].corr(method="spearman").reindex(index=FIXED + numeric, columns=FIXED + numeric)
    encoded = {name: pd.factorize(frame[name])[0] for name in FIXED}
    # 两个离散变量用列联表, 取对称的 Cramér's V.
    for left, right in combinations(FIXED, 2):
        width = encoded[right].max() + 1
        counts = np.bincount(
            encoded[left] * width + encoded[right], minlength=(encoded[left].max() + 1) * width
        ).reshape(-1, width)
        stats.loc[left, right] = stats.loc[right, left] = association(counts)
    # 混合配对使用原值的组间平方和与总平方和之比的平方根.
    for category, codes in encoded.items():
        stats.loc[category, category] = 1
        for name in numeric:
            values = frame[name].to_numpy(dtype=float)
            known = np.isfinite(values)
            centered = values[known] - values[known].mean()
            totals = np.bincount(codes[known], weights=centered)
            sizes = np.bincount(codes[known])
            ratio = np.sqrt(np.sum(totals**2 / np.maximum(1, sizes)) / np.sum(centered**2))
            stats.loc[category, name] = stats.loc[name, category] = ratio
    return stats


def draw(stats: pd.DataFrame, folder: Path, date: str) -> None:
    """展示 19 个输入与实际 eCPM, 末行和末列仅供分析."""
    charts = folder / "Charts"
    charts.mkdir(exist_ok=True)
    fields = ALL + ["target_ecpm"]
    values = stats.loc[fields, fields].to_numpy()
    if (
        not np.isfinite(values).all()
        or not np.allclose(values, values.T)
        or not np.allclose(values.diagonal(), 1)
    ):
        raise ValueError("矩阵不完整或不对称.")
    stats.loc[ALL, ALL].to_csv(folder / "correlation.csv")
    stats.loc[fields, fields].to_csv(folder / "correlation_with_ecpm.csv")
    stats.loc[ALL, "target_ecpm"].to_csv(folder / "target_association.csv")
    plt.rcParams["font.sans-serif"] = ["Microsoft YaHei", "SimHei", "DejaVu Sans"]
    plt.rcParams["axes.unicode_minus"] = False
    fig, axis = plt.subplots(figsize=(16, 16))
    fig.subplots_adjust(top=0.89, bottom=0.16, left=0.14, right=0.94)
    colors = axis.imshow(values, cmap="RdBu_r", vmin=-1, vmax=1)
    names = list(LABELS.values()) + ["实际 eCPM"]
    axis.set_yticks(range(len(names)), names, fontsize=12)
    axis.set_xticks(range(len(names)), names, rotation=52, ha="right", fontsize=12)
    for tick in (axis.get_xticklabels()[-1], axis.get_yticklabels()[-1]):
        tick.set_color("#a34305")
        tick.set_fontweight("bold")
    for boundary in (4.5, 8.5):
        axis.axvline(boundary, color="#213650", lw=1.4)
        axis.axhline(boundary, color="#213650", lw=1.4)
    for row, col, width, height in [(18.5, -0.5, 20, 1), (-0.5, 18.5, 1, 20)]:
        axis.add_patch(
            Rectangle(
                (col, row), width, height, fill=False, edgecolor="#ef850c", lw=2.5, zorder=5, clip_on=False
            )
        )
    for (row, col), value in np.ndenumerate(values):
        target = row == len(ALL) or col == len(ALL)
        text = f"{value:.3f}" if target else (f"{value:.2f}" if abs(value) >= 0.005 else "0.00")
        axis.text(
            col,
            row,
            text,
            ha="center",
            va="center",
            weight="bold" if target else "normal",
            color="white" if abs(value) >= 0.57 else "#142b45",
            fontsize=9 if target else 10,
        )
    fig.colorbar(colors, cax=fig.add_axes((0.92, 0.23, 0.012, 0.58)))
    fig.text(
        0.08, 0.95, "19 项输入特征与实际 eCPM  |  相关性热力图", fontsize=23, weight="bold", color="#15334c"
    )
    fig.text(
        0.08, 0.915, f"Pixel Ants Colony    /    {date}    /    Android    /    INTER + REWARDED", fontsize=14
    )
    fig.text(
        0.08,
        0.072,
        "橙框：下一次同格式展示的实际 eCPM（训练标签，不参与模型输入）。",
        fontsize=13,
        weight="bold",
        color="#a34305",
    )
    fig.text(
        0.08,
        0.046,
        "分区：固定字段 5 项  |  游戏序列 4 项  |  同格式广告历史 10 项。数值 × 数值用 Spearman 秩相关，蓝色负相关，红色正相关。",
        fontsize=13,
    )
    fig.text(
        0.08,
        0.021,
        "类别 × 类别用 Cramér’s V，类别 × 数值用相关比 η。两者只有关联强弱，没有方向。缺失价格不补零。",
        fontsize=13,
    )
    fig.savefig(str(charts / "correlation_19.png"), dpi=160)
    plt.close(fig)


if __name__ == "__main__":
    parser = argparse.ArgumentParser()
    parser.add_argument("--day", required=True)
    date_range = parser.parse_args().day
    data, output = analysis_data(date_range)
    # 原始窗口已由展示取数模块统一校验, 此处只汇总各日格式分布.
    data.groupby(["event_date", "ad_format"]).size().unstack().to_csv(output / "daily.csv")
    draw(matrix(data), output, date_range)
