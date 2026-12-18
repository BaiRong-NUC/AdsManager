"""集中维护 CatBoost 的输入顺序、训练、预测和反读, 供实验与历史消融共用."""

from pathlib import Path
from typing import Any

import catboost
import numpy as np
import pandas as pd
from catboost import CatBoostRegressor

from Training.Ecpm.artifacts import digest, read_json, revision, stage, write_json
from Training.Ecpm.Prepare.samples import FIXED, prepared
from Training.Ecpm.Prepare.splits import SPLITS, development
from Training.Ecpm.Train.baselines import HISTORY
from Training.Ecpm.Train.targets import TARGETS, labels, restore


def fit(frame: pd.DataFrame, columns: list[str], target: str, params: dict[str, Any]) -> CatBoostRegressor:
    """使用指定输入和目标在训练行拟合, 只把固定字段中的类别交给 CatBoost 编码."""
    if frame.empty:
        raise ValueError("训练集缺少可用的同格式历史.")
    categories = [name for name in columns if name in FIXED]
    model = CatBoostRegressor(**params, verbose=False, allow_writing_files=False)
    model.fit(frame[columns], labels(frame, target), cat_features=categories)
    return model


def predict(model: CatBoostRegressor, frame: pd.DataFrame, target: str) -> pd.Series:
    """按模型中的列顺序推理并还原价格, 返回以输入样本键为索引的预测结果."""
    raw = np.asarray(model.predict(frame[model.feature_names_]), dtype=float)
    values = restore(raw, frame["ecpm_lag_1"].to_numpy(dtype=float), target)
    return pd.Series(values, index=frame.index)


def saved_model(folder: Path, model: CatBoostRegressor) -> CatBoostRegressor:
    """将拟合结果写到指定目录并重新加载, 下游统一使用实际落盘模型."""
    path = folder / "model.cbm"
    model.save_model(str(path))
    loaded = CatBoostRegressor()
    loaded.load_model(str(path))
    if loaded.feature_names_ != model.feature_names_:
        raise ValueError("模型反读后输入顺序发生变化.")
    return loaded


def load_final(run: Path) -> tuple[CatBoostRegressor, dict[str, Any]]:
    """验证运行目录中的批次、选型和模型摘要, 返回供测试与导出共用的最终模型和清单."""
    folder = run / "Train/Final"
    info = read_json(folder / "manifest.json")
    files = {
        "prepare": run / "Prepare/manifest.json",
        "selection": run / "Evaluate/selection.json",
        "model": folder / "model.cbm",
    }
    for key, path in files.items():
        if digest(path) != info[f"{key}_sha256"]:
            raise ValueError(f"{key} 与最终训练清单不匹配.")
    model = CatBoostRegressor()
    model.load_model(str(files["model"]))
    if model.feature_names_ != info["plan"]["features"]:
        raise ValueError("最终模型的输入顺序与清单不符.")
    return model, info


def plans(settings: dict[str, Any]) -> dict[str, dict[str, Any]]:
    """展开配置中的特征组合、超参数与三个目标, 让训练和评估引用相同的方案编号."""
    result = {}
    for feature_set, columns in settings["feature_sets"].items():
        for trial, values in settings["trials"].items():
            params = {**settings["fit"], **values, "random_seed": settings["seed"]}
            for target in TARGETS:
                name = f"{target}_{feature_set}_{trial}"
                if not name.isidentifier() or name in result:
                    raise ValueError(f"候选名称无效或重复 {name}.")
                result[name] = {"target": target, "features": columns, "params": params}
    if not result:
        raise ValueError("缺少候选配置.")
    return result


def candidates(data: pd.DataFrame, grid: dict[str, dict[str, Any]], folder: Path) -> None:
    """用同一批全地区样本和参数逐切分训练, 将各方案的预测与样本键一起写入阶段目录."""
    columns = list(dict.fromkeys(col for plan in grid.values() for col in plan["features"]))
    dev = development(data)
    known = data["ecpm_lag_1"].notna()
    for split in SPLITS:
        # 两组测试均已隔离. 所有候选使用相同的内部验证人群, 无历史仍保留一行.
        mask = data[split]
        train = data.loc[dev & ~mask & known, [*columns, "target_ecpm"]]
        valid = data.loc[mask, list(dict.fromkeys([*columns, *HISTORY]))]
        priced = valid.loc[valid["ecpm_lag_1"].notna()]
        if priced.empty:
            raise ValueError(f"{split}验证集缺少可评价的历史价格.")
        output = folder / split
        output.mkdir()
        predictions = valid[list(HISTORY)].copy()
        predictions["fallback"] = np.where(valid["ecpm_lag_1"].isna(), "base", "none")

        # 每个目标单独保存模型. 验证预测使用同一宽表, 每个目标列都按 sample_id 回填.
        for name, plan in grid.items():
            target = plan["target"]
            destination = output / name
            destination.mkdir()
            model = fit(train, plan["features"], target, plan["params"])
            loaded = saved_model(destination, model)
            estimate = predict(loaded, priced, target)
            if not np.isfinite(estimate.to_numpy()).all():
                raise ValueError(f"{split}的 {target} 候选产生非有限预测.")
            np.testing.assert_allclose(estimate.iloc[:128], predict(model, priced.iloc[:128], target))
            predictions[name] = estimate
            print(f"{split} {name} 训练 {len(train):,} 行, 验证 {len(estimate):,} 行.", flush=True)
        predictions.reset_index().to_parquet(output / "predictions.parquet", index=False)


def train(run: Path, final: bool = False) -> None:
    """读取当前运行的样本和参数, 训练切分候选, 或按评估选型重新拟合一个最终模型."""
    data, settings = prepared(run)
    source = digest(run / "Prepare/manifest.json")
    manifest: dict[str, Any] = {
        "revision": revision(),
        "prepare_sha256": source,
        "settings": settings,
        "catboost": catboost.__version__,
    }
    if not final:
        with stage(run / "Train") as folder:
            grid = plans(settings)
            candidates(data, grid, folder)
            manifest["plans"] = grid
            manifest["predictions"] = {name: digest(folder / name / "predictions.parquet") for name in SPLITS}
            write_json(folder / "manifest.json", manifest)
        return

    # 最终模型只在选型完成后重拟合. 留出评估依然以原候选预测为准.
    selection = read_json(run / "Evaluate/selection.json")
    if selection["prepare_sha256"] != source or selection["train_sha256"] != digest(
        run / "Train/manifest.json"
    ):
        raise ValueError("选型结果与当前批次或训练记录不匹配.")
    plan = plans(settings)[selection["model"]]
    if plan != selection["plan"]:
        raise ValueError("选型参数与实验清单不符.")
    target = plan["target"]
    with stage(run / "Train/Final") as folder:
        columns = plan["features"]
        train_rows = data.loc[development(data) & data["ecpm_lag_1"].notna(), [*columns, "target_ecpm"]]
        model = fit(train_rows, columns, target, plan["params"])
        loaded = saved_model(folder, model)
        sample = train_rows.iloc[:128]
        np.testing.assert_allclose(predict(model, sample, target), predict(loaded, sample, target))
        write_json(
            folder / "manifest.json",
            {
                **manifest,
                "plan": plan,
                "rows": len(train_rows),
                "selection_sha256": digest(run / "Evaluate/selection.json"),
                "model_sha256": digest(folder / "model.cbm"),
            },
        )
    print(f"最终模型 {target}, 共 {len(train_rows):,} 行.")
