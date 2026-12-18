"""把已测试的 CatBoost 模型导出为可通过 Unity TextAsset 读取的二进制模型."""

from pathlib import Path
from typing import Any

import pandas as pd
from catboost import Pool

from Training.Ecpm.artifacts import digest, read_json, stage, write_json
from Training.Ecpm.Export.binary import read_model, write_model
from Training.Ecpm.Export.parity import examples, verify
from Training.Ecpm.Prepare.samples import evaluation_mask, prepared
from Training.Ecpm.Prepare.splits import development
from Training.Ecpm.Train.fit import load_final


def convert(source: dict[str, Any], plan: dict[str, Any]) -> dict[str, Any]:
    """用 CatBoost 原始树和入选参数生成跨端结构, 将有符号类别哈希还原为 SDK 字符串."""
    info = source["features_info"]
    categories = {row["hash"]: row["value"] for row in info.get("cat_features_hash", [])}
    trees = []
    for tree in source["oblivious_trees"]:
        nodes = []
        for item in tree["splits"] or []:
            # split 的编号按类型独立计数, 需要转换为模型输入中的真实列号.
            if item["split_type"] == "FloatFeature":
                field = info["float_features"][item["float_feature_index"]]
                nodes.append(
                    {
                        "kind": "greater",
                        "index": field["flat_feature_index"],
                        "border": item["border"],
                        "missing_right": field["nan_value_treatment"] == "AsTrue",
                    }
                )
            elif item["split_type"] == "OneHotFeature":
                field = info["categorical_features"][item["cat_feature_index"]]
                code = item["value"] & 0xFFFFFFFF
                if code not in categories:
                    raise ValueError("类别哈希无法还原, 请核对训练时的地区与格式词表.")
                nodes.append(
                    {"kind": "equals", "index": field["flat_feature_index"], "category": categories[code]}
                )
            else:
                raise ValueError(f"当前交付格式不支持 {item['split_type']}.")
        if len(tree["leaf_values"]) != 2 ** len(nodes):
            raise ValueError("叶节点数量与对称树深度不符.")
        trees.append({"splits": nodes, "leaves": tree["leaf_values"]})

    # 单输出回归只允许一个偏置, 缩放后再做目标反变换.
    scale, (bias,) = source["scale_and_bias"]
    return {
        "features": plan["features"],
        "target": plan["target"],
        "scale": scale,
        "bias": bias,
        "trees": trees,
    }


def export(run: Path) -> None:
    """按运行目录核对最终模型与留出测试, 导出并反读通过后发布版本化模型和对照样本."""
    model, info = load_final(run)
    if read_json(run / "Evaluate/test.json")["model_sha256"] != info["model_sha256"]:
        raise ValueError("测试记录不属于当前最终模型.")
    data, settings = prepared(run)
    plan = info["plan"]
    edges = settings["boundaries"]
    # 还原类别只需每种地区和格式的一条已知输入, 不携带原始安装标识与标签.
    dev = data.loc[development(data) & data["ecpm_lag_1"].notna()]
    inputs = dev[plan["features"]]
    codes = inputs.drop_duplicates(["country", "ad_format"])
    pool = Pool(codes, cat_features=["country", "ad_format"])
    with stage(run / "Export") as folder:
        raw = folder / "catboost.json"
        model.save_model(str(raw), format="json", pool=pool)
        # 训练端借助 CatBoost 的临时 JSON 取出类别词表和树结构, 正式交付只保留二进制树.
        model_path = folder / "model.bytes"
        write_model(model_path, convert(read_json(raw), plan), run.name)
        raw.unlink()

        # 反读磁盘文件. 除随机样本外强制覆盖各地区、格式和早期历史中的空值.
        package = read_model(model_path)
        if (
            package["model_version"] != run.name
            or package["features"] != plan["features"]
            or package["target"] != plan["target"]
        ):
            raise ValueError("二进制模型版本、输入顺序或预测目标与训练清单不符.")
        random = inputs.sample(min(4096, len(inputs)), random_state=settings["seed"])
        few = inputs.loc[inputs["ecpm_lag_1"].eq(0) | inputs.isna().any(axis=1)].head(128)
        check = pd.concat([random, codes, few]).drop_duplicates()
        error = verify(model, package, check, edges)
        focus = inputs.loc[evaluation_mask(dev, settings["evaluation"])]
        if focus.empty:
            raise ValueError("开发集缺少可用于首测对照的历史价格.")
        sample = focus.sample(min(32, len(focus)), random_state=settings["seed"])
        write_json(folder / "examples.json", examples(model, package, sample, edges))

        # 模型只输出价格, 参考分界用于跨端核对. 上探、频控和退档交给 SDK.
        manifest = {
            "model_version": run.name,
            "model_file": model_path.name,
            "format_version": package["version"],
            "model_size_bytes": model_path.stat().st_size,
            "model_sha256": digest(model_path),
            "source_model_sha256": info["model_sha256"],
            "plan": plan,
            "evaluation": settings["evaluation"],
            "reference_boundaries": edges,
            "categories": {"country": "SDK 二字码或 UNKNOWN", "ad_format": "INTER / REWARDED"},
            "numeric": "float32 严格大于阈值, 空值按 missing_right, 首个分裂为最低位, double 累加叶值.",
            "output": {
                "direct": "max(0, raw)",
                "log": "max(0, expm1(raw))",
                "delta": "max(0, ecpm_lag_1 + raw)",
            }[plan["target"]],
            "fallback": read_json(run / "Evaluate/selection.json")["fallback"],
            "parity_rows": len(check),
            "max_abs_error": error,
        }
        write_json(folder / "manifest.json", manifest)
    print(f"导出 {run.name}, 反读 {len(check):,} 条, 最大价差 {error:.3g}, 档位一致.")
