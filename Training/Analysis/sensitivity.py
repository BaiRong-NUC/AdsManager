"""单独检查极端标签和随机种子对主要对比的影响."""

import argparse
from pathlib import Path

import pandas as pd

from Training.Analysis.ablation import PARAMETERS, groups
from Training.Analysis.inputs import analysis_data
from Training.Ecpm.Evaluate.metrics import metrics
from Training.Ecpm.Prepare.splits import SEED, splits
from Training.Ecpm.Train.fit import fit, predict


def check(frame: pd.DataFrame, folder: Path) -> None:
    """对 A/C 重复种子并比较对数标签. 验证时统一还原到美元 eCPM."""
    rows = []
    for split, mask in splits(frame):
        train, valid = frame[~mask], frame[mask]
        for key in ["A", "C"]:
            columns = groups()[key]
            for seed, use_log in [(SEED + 1, False), (SEED + 2, False), (SEED, True)]:
                # 对数实验只用于检查右偏影响, 不校正指数反变换偏差.
                target = "log" if use_log else "direct"
                params = {**PARAMETERS, "random_seed": seed, "thread_count": 8}
                model = fit(train, columns, target, params)
                pred = predict(model, valid, target)
                rows.append(
                    dict(split=split, model=key, seed=seed, log=use_log, **metrics(valid.target_ecpm, pred))
                )
                print(split, key, seed, rows[-1]["mae"], flush=True)
    pd.DataFrame(rows).to_csv(folder / "sensitivity.csv", index=False)


if __name__ == "__main__":
    parser = argparse.ArgumentParser()
    parser.add_argument("--day", default="20261214")
    check(*analysis_data(parser.parse_args().day))
