"""在相同验证人群中比较八组特征、逐项消融或月度对数目标."""

import argparse
import hashlib
from pathlib import Path

import numpy as np
import pandas as pd
from catboost import CatBoostRegressor, EFstrType, Pool

from Training.Analysis.inputs import analysis_data
from Training.Ecpm.Evaluate.metrics import metrics
from Training.Ecpm.Prepare.samples import ADS, ALL, FIXED, GAME
from Training.Ecpm.Prepare.splits import SEED, splits
from Training.Ecpm.Train.baselines import baselines
from Training.Ecpm.Train.fit import fit, predict

# 历史消融沿用原报告的 RMSE 预算, 与首测候选的 MAE 实验独立.
PARAMETERS = {"iterations": 120, "depth": 6, "learning_rate": 0.07, "loss_function": "RMSE"}


def groups() -> dict[str, list[str]]:
    """返回预设组合及逐项删除的特征列表. H 保留价格趋势和不同时间尺度的频次."""
    sets: dict[str, list[str]] = {
        "A": ALL,
        "B": FIXED,
        "C": ["ad_format"] + ADS,
        "D": FIXED + ADS,
        "E": ["country", "ad_format"] + GAME + ADS,
        "F": FIXED + GAME + ADS[3:],
        "G": FIXED + GAME + ADS[:3] + ADS[6:],
        "H": ["country", "ad_format", "install_days"] + [ADS[0]] + ADS[3:],
    }
    for name in ALL:
        sets["drop_" + name] = [field for field in ALL if field != name]
    return sets


def importance(
    model: CatBoostRegressor, valid: pd.DataFrame, folder: Path, split: str
) -> list[dict[str, object]]:
    """对固定验证子样本计算三次置换误差及逐行 SHAP, 输出贡献和匿名示例."""
    sample = valid.sample(min(6000, len(valid)), random_state=SEED)
    features = sample[ALL].copy()
    prediction = model.predict(features)
    truth = sample.target_ecpm.to_numpy()
    loss = np.abs(prediction - truth).mean()
    shap = model.get_feature_importance(Pool(features, cat_features=FIXED), type=EFstrType.ShapValues)
    if not isinstance(shap, np.ndarray) or shap.shape != (len(sample), len(ALL) + 1):
        raise ValueError("SHAP 结果缺少输入贡献列或基准值.")
    np.testing.assert_allclose(shap.sum(axis=1), prediction, atol=1e-6)
    # 逐列置换固定样本, 用相对未置换结果的误差增量衡量独立贡献.
    rng = np.random.default_rng(SEED)
    rows: list[dict[str, object]] = []
    for index, name in enumerate(ALL):
        increases = []
        for _ in range(3):
            features[name] = rng.permutation(sample[name].to_numpy())
            increases.append(np.abs(model.predict(features) - truth).mean() - loss)
        features[name] = sample[name]
        rows.append(
            {
                "split": split,
                "feature": name,
                "gain": model.feature_importances_[index],
                "permutation": np.mean(increases),
                "shap": np.abs(shap[:, index]).mean(),
            }
        )
    # 以预测价分位选例, 展示推高或压低预测的贡献.
    examples = []
    for quantile in (0.1, 0.5, 0.95):
        pos = np.argmin(abs(prediction - np.quantile(prediction, quantile)))
        examples.append(
            dict(
                quantile=quantile,
                predicted=prediction[pos],
                actual=truth[pos],
                base=shap[pos, -1],
                **dict(zip(ALL, shap[pos, :-1])),
            )
        )
    pd.DataFrame(examples).to_csv(folder / f"examples_{split}.csv", index=False)
    return rows


def experiment(frame: pd.DataFrame, folder: Path, monthly: bool = False, device: str = "CPU") -> None:
    """按两种切分在指定设备比较特征组, 在报告目录保存预测、误差和模型解释."""
    scores, weights = [], []
    cache = None
    plans = groups()
    params = {**PARAMETERS, "random_seed": SEED, "task_type": device, "thread_count": 12 if monthly else 8}
    if monthly:
        # 样本、特征、计算设备或训练预算发生变化时隔离月度缓存.
        plans = {key: plans[key] for key in "CADBHEFG"}
        plans["log_A"] = plans["A"]
        plans["log_C"] = plans["C"]
        identity = hashlib.sha256(str((plans, params)).encode())
        identity.update(pd.util.hash_pandas_object(frame).to_numpy().tobytes())
        cache = folder / "Cache" / identity.hexdigest()
        cache.mkdir(exist_ok=True, parents=True)
    for split, mask in splits(frame):
        train, valid = frame.loc[~mask], frame.loc[mask]
        preds = dict(baselines(frame, mask))
        for key, columns in plans.items():
            # 先写完整模型的解释, 再发布对应预测. 中断后可以继续其他特征组.
            path = cache / f"{split}_{key}.parquet" if cache else None
            if path and path.exists():
                preds[key] = pd.read_parquet(path)[key]
                if key == "A":
                    weights.extend(pd.read_csv(path.with_suffix(".csv")).to_dict("records"))
                continue
            target = "log" if key.startswith("log_") else "direct"
            model = fit(train, columns, target, params)
            preds[key] = predict(model, valid, target)
            print(split, key, round((preds[key] - valid["target_ecpm"]).abs().mean(), 4), flush=True)
            if key == "A":
                values = importance(model, valid, folder, split)
                weights.extend(values)
                if path:
                    pd.DataFrame(values).to_csv(path.with_suffix(".csv"), index=False)
            if path:
                temporary = path.with_suffix(".partial")
                preds[key].to_frame(key).to_parquet(temporary)
                temporary.replace(path)

        # 排除训练侧尚无任何历史的行, 保证所有基线和特征组逐行可比较.
        matrix = pd.DataFrame(preds).dropna()
        matrix.to_parquet(folder / f"predictions_{split}.parquet")
        for key in matrix:
            scores.append(
                {"split": split, "model": key, **metrics(frame["target_ecpm"].loc[matrix.index], matrix[key])}
            )
        pd.DataFrame(scores).to_csv(folder / "ablation.csv", index=False)
        pd.DataFrame(weights).to_csv(folder / "importance.csv", index=False)


def main() -> None:
    """选择日期、设备和特征组合, 单日对照月度预算时另存到设备子目录."""
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--day", default="20261214")
    parser.add_argument("--device", choices=["CPU", "GPU"], default="CPU")
    parser.add_argument("--reference", action="store_true", help="用月度预算生成单日对照")
    args = parser.parse_args()
    data, output = analysis_data(args.day)
    if args.reference:
        output = output / args.device
        output.mkdir(exist_ok=True)
    experiment(data, output, args.reference or "-" in args.day, args.device)


if __name__ == "__main__":
    main()
