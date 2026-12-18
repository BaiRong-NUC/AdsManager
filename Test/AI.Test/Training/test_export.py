"""用小型本地样本验证训练、选型、测试与二进制模型反读的阶段交接."""

import gzip
import unittest
from pathlib import Path
from tempfile import TemporaryDirectory
from unittest.mock import patch

import numpy as np
import pandas as pd

from Training.Dataset.settings import config
from Training.Ecpm.artifacts import digest, read_json
from Training.Ecpm.Evaluate.__main__ import evaluate
from Training.Ecpm.Export.binary import read_model, write_model
from Training.Ecpm.Export.package import convert, export
from Training.Ecpm.Export.parity import infer
from Training.Ecpm.Prepare.samples import prepare
from Training.Ecpm.Train.fit import train


class ExportTests(unittest.TestCase):
    """核对跨端树位序、价格还原和交付清单的输入范围."""

    def test_category_and_missing(self) -> None:
        """有符号哈希还原为字符串, 缺失分支和数值零分别命中不同叶子."""
        raw = {
            "features_info": {
                "cat_features_hash": [{"hash": 4294967295, "value": "US"}],
                "categorical_features": [{"flat_feature_index": 0}],
                "float_features": [{"flat_feature_index": 1, "nan_value_treatment": "AsTrue"}],
            },
            "oblivious_trees": [
                {
                    "splits": [
                        {"split_type": "OneHotFeature", "cat_feature_index": 0, "value": -1},
                        {"split_type": "FloatFeature", "float_feature_index": 0, "border": 0.0},
                    ],
                    "leaf_values": [0.0, 1.0, 2.0, 3.0],
                }
            ],
            "scale_and_bias": [2.0, [1.0]],
        }
        package = convert(raw, {"features": ["country", "ecpm_lag_2", "ecpm_lag_1"], "target": "delta"})
        frame = pd.DataFrame(
            {"country": ["US", "UNKNOWN", "US"], "ecpm_lag_2": [0.0, 1.0, np.nan], "ecpm_lag_1": 5.0}
        )
        # 类别、缺失方向和双精度缩放需经过真实文件后仍能独立还原.
        with TemporaryDirectory() as tmp:
            path = Path(tmp) / "model.bytes"
            write_model(path, package, "ecpm-v1")
            loaded = read_model(path)
            self.assertEqual(loaded["model_version"], "ecpm-v1")
            self.assertEqual(loaded["features"], package["features"])
            np.testing.assert_array_equal(infer(loaded, frame), [8.0, 10.0, 12.0])

    def test_binary_integrity(self) -> None:
        """定值树允许零层分裂, 重复导出的字节一致, 文件损坏或版本不匹配时必须拒绝."""
        package = {
            "features": ["ecpm_lag_1"],
            "target": "direct",
            "scale": 1.0,
            "bias": 0.0,
            "trees": [{"splits": [], "leaves": [1.0000000000000002]}],
        }
        with TemporaryDirectory() as tmp:
            path = Path(tmp) / "model.bytes"
            write_model(path, package, "v1")
            original = path.read_bytes()
            write_model(path, package, "v1")
            self.assertEqual(path.read_bytes(), original)
            self.assertEqual(read_model(path)["trees"], package["trees"])

            # 分别模拟截断、CRC 错误、未知版本和错误的树数量造成的多余字节.
            content = gzip.decompress(original)
            self.assertEqual(content[:5], b"ECPM\x01")
            invalid = [
                original[:-1],
                original[:-8] + bytes(8),
                gzip.compress(b"ECPM\x02" + content[5:]),
                gzip.compress(content + b"extra"),
                gzip.compress(content[:-1]),
            ]
            for index, damaged in enumerate(invalid):
                path.write_bytes(damaged)
                with self.subTest(index=index), self.assertRaises(ValueError):
                    read_model(path)

    def test_pipeline(self) -> None:
        """模拟多地区和双格式, 检查导出只读取已测试模型, 对照文件剔除所有业务标识."""
        settings = config("ecpm")
        settings["feature_sets"] = {"history": settings["feature_sets"]["history"]}
        settings["trials"] = {"tiny": {"depth": 3, "learning_rate": 0.1}}
        settings["fit"]["iterations"] = 3
        rng = np.random.default_rng(12)
        rows = 500
        frame = pd.DataFrame(
            {
                "sample_id": [f"sample{i}" for i in range(rows)],
                "user_key": [f"user{i // 2 % 25}" for i in range(rows)],
                "event_timestamp": range(rows),
                "platform": "ANDROID",
                "country": ["US", "JP"] * (rows // 2),
                "ad_format": ["INTER", "REWARDED"] * (rows // 2),
                "target_ecpm": rng.uniform(1, 20, rows),
                "history_ad_count": 3,
            }
        )
        for column in settings["feature_sets"]["history"]:
            if column not in frame:
                frame[column] = rng.uniform(0, 20, rows)
        with TemporaryDirectory() as tmp, patch("Training.Ecpm.Prepare.samples.load", return_value=frame):
            run = Path(tmp)
            source = run / "Data/Samples/20261214"
            source.mkdir(parents=True)
            frame.to_parquet(source / "samples.parquet", index=False)
            with patch("Training.Ecpm.Prepare.samples.ROOT", run):
                prepare("20261214", run, settings)

            # 内部验证只作选择, 最终训练后再使用预留的测试集.
            train(run)
            evaluate(run, False, run / "Reports")
            train(run, final=True)
            with self.assertRaises(FileNotFoundError):
                export(run)
            evaluate(run, True, run / "Reports")
            export(run)

            # Python 反读与原模型一致, 交付样本只有模型输入和预期价格、档位.
            info = read_json(run / "Export/manifest.json")
            self.assertLessEqual(info["max_abs_error"], 1e-8)
            path = run / "Export/model.bytes"
            self.assertEqual(info["model_file"], path.name)
            self.assertEqual(info["model_sha256"], digest(path))
            self.assertEqual(info["model_size_bytes"], path.stat().st_size)
            self.assertEqual(read_model(path)["target"], info["plan"]["target"])
            self.assertEqual(
                {file.name for file in path.parent.iterdir()}, {path.name, "manifest.json", "examples.json"}
            )
            examples = read_json(run / "Export/examples.json")["predictions"]
            self.assertEqual(set(examples[0]), {*info["plan"]["features"], "expected_ecpm", "expected_tier"})
