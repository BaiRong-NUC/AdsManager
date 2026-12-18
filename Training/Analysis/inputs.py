"""分布、消融和敏感性分析共用的本地输入和报告目录."""

from pathlib import Path

import pandas as pd

from Training.Dataset.settings import ROOT
from Training.Ecpm.Prepare.samples import load


def analysis_data(period: str) -> tuple[pd.DataFrame, Path]:
    """按单日或月度批次加载已校验数据, 返回全量样本与该批特征报告目录."""
    frame = load(period)
    folder = ROOT / "Reports" / period / "Features"
    folder.mkdir(parents=True, exist_ok=True)
    return frame, folder
