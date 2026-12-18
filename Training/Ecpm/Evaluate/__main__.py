"""用内部验证选型, 或对已经固定的单个模型进行留出测试."""

import argparse
from pathlib import Path
from tempfile import TemporaryDirectory

import pandas as pd

from Training.Dataset.settings import ROOT
from Training.Ecpm.artifacts import digest, read_json, run_path, write_json
from Training.Ecpm.Evaluate.metrics import choose, score_split
from Training.Ecpm.Prepare.samples import prepared
from Training.Ecpm.Prepare.splits import SPLITS
from Training.Ecpm.Train.baselines import HISTORY
from Training.Ecpm.Train.fit import load_final, predict


def evaluate(run: Path, test: bool, reports: Path) -> None:
    """按运行编号分别生成验证或测试报告, 选型只能读取验证集上已保存的预测."""
    data, settings = prepared(run)
    training = read_json(run / "Train/manifest.json")
    source = digest(run / "Prepare/manifest.json")
    if source != training["prepare_sha256"]:
        raise ValueError("候选模型与样本来源不一致.")
    output = run / "Evaluate"
    output.mkdir(exist_ok=True)
    reports.mkdir(parents=True, exist_ok=True)
    tables = []
    if test:
        # 最终模型已在开发集重拟合, 两组测试仅报告它和个人价格基线的表现.
        model, final = load_final(run)
        name = read_json(output / "selection.json")["model"]
        for split in SPLITS:
            sample = data.loc[data[f"test_{split}"]]
            prices = sample[list(HISTORY)].copy()
            priced = sample.loc[sample["ecpm_lag_1"].notna()]
            prices[name] = predict(model, priced, final["plan"]["target"])
            tables.append(score_split(sample, prices, split, settings))
        report = "test.csv"
        record = {"model": name, "model_sha256": final["model_sha256"]}
        filename = "test.json"
    else:
        # 核对每一份验证预测的摘要、方案列表和键, 防止把其他运行或测试数据混入选型.
        grid = training["plans"]
        for split in SPLITS:
            file = run / "Train" / split / "predictions.parquet"
            if digest(file) != training["predictions"][split]:
                raise ValueError(f"{split}验证预测摘要不符.")
            matrix = pd.read_parquet(file).set_index("sample_id")
            fallback = matrix.pop("fallback")
            if list(matrix.columns) != [*HISTORY, *grid] or not fallback.eq("base").equals(
                matrix[HISTORY[0]].isna()
            ):
                raise ValueError("验证方案或回退标记不符.")
            tables.append(score_split(data.loc[data[split]], matrix, split, settings))
        name = choose(pd.concat(tables), list(grid))
        report = "validation.csv"
        record = {
            "model": name,
            "plan": grid[name],
            "prepare_sha256": source,
            "train_sha256": digest(run / "Train/manifest.json"),
            "evaluation": settings["evaluation"],
            "rule": "mean_validation_mae_then_over_two",
            "fallback": {"cold": "base", "invalid_or_pending": "last_settled"},
        }
        filename = "selection.json"
        if (run / "Train/Final").exists() and read_json(output / filename) != record:
            raise ValueError("最终模型已经固定, 改变选型时请使用新运行编号.")

    # 报告只显示同视角的有效价格, 无历史计数另列. 发布清单前先完成报告落盘.
    result = pd.concat(tables, ignore_index=True)
    with TemporaryDirectory(dir=reports) as temporary:
        path = Path(temporary) / report
        result.to_csv(path, index=False)
        path.replace(reports / report)
    with TemporaryDirectory(dir=output) as temporary:
        path = Path(temporary) / filename
        write_json(path, record)
        path.replace(output / filename)
    view = result.loc[(result["segment"] == "priced") & result["model"].isin([name, HISTORY[0]])]
    print(view[["split", "model", "n", "mae", "bias", "hit", "over", "over_two"]].to_string(index=False))


def main() -> None:
    """按实验编号定位预测和报告, --test 只评估已定型的模型."""
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--run-id", required=True, type=run_path)
    parser.add_argument("--test", action="store_true", help="使用独立留出测试集")
    args = parser.parse_args()
    evaluate(args.run_id, args.test, ROOT / "Reports/Ecpm" / args.run_id.name)


if __name__ == "__main__":
    main()
