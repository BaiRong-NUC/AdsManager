"""核对国家词表、按安装隔离的切分与中断后的阶段发布."""

import re
import unittest
from pathlib import Path
from tempfile import TemporaryDirectory
from unittest.mock import patch

import pandas as pd

from Training.Dataset.settings import ROOT, config
from Training.Ecpm.artifacts import run_path, stage
from Training.Ecpm.Prepare.samples import countries, prepare, prepared
from Training.Ecpm.Prepare.splits import SPLITS, development


class PrepareTests(unittest.TestCase):
    """用本地输入模拟不同地区和广告格式同时出现的情况."""

    def test_country_dictionary(self) -> None:
        """逐项核对 SDK 地区词表包含的二字码、三字码、中英文名和别名."""
        source = (ROOT.parent / "SDK/Runtime/Decision/Data/AdCountry.cs").read_text(encoding="utf-8")
        names = re.findall(r'\("(\w\w)", "(\w\w\w)", "([^"]+)", "([^"]+)"\)', source)
        aliases = re.findall(r'\["([^"]+)"\] = "(\w\w)"', source)
        expected = {value: row[0] for row in names for value in row}
        expected.update(aliases)
        self.assertEqual(len(names), 250)
        self.assertEqual(countries(pd.Series(list(expected))).tolist(), list(expected.values()))

        # 未知和缺失单独编码. 任何地区均可通过同一映射进入模型.
        values = pd.Series([" United States ", "usa", "美国", "NO", "Palestine", "新地区", None])
        self.assertEqual(countries(values).tolist(), ["US", "US", "US", "NO", "PS", "UNKNOWN", "UNKNOWN"])

    def test_pooled_split(self) -> None:
        """同一安装交替产生美国插屏和日本激励, 两种输入都保留在训练样本中."""
        frame = pd.DataFrame(
            {
                "sample_id": [f"s{i}" for i in range(100)],
                "user_key": [f"u{i // 2 % 10}" for i in range(100)],
                "event_timestamp": range(100),
                "country": ["United States", "JP"] * 50,
                "platform": "ANDROID",
                "ad_format": ["INTER", "REWARDED"] * 50,
                "ecpm_lag_1": [0.0, None] * 50,
            }
        )
        with TemporaryDirectory() as tmp, patch("Training.Ecpm.Prepare.samples.load", return_value=frame):
            run = Path(tmp)
            # 用本地占位输入计算摘要, 所有正式输出都写在临时目录.
            source = run / "Data/Samples/20261214"
            source.mkdir(parents=True)
            frame.to_parquet(source / "samples.parquet", index=False)
            with patch("Training.Ecpm.Prepare.samples.ROOT", run):
                prepare("20261214", run, config("ecpm"))
            data, settings = prepared(run)
            for features in settings["feature_sets"].values():
                self.assertIn("country", features)
            self.assertEqual(set(data["country"]), {"US", "JP"})
            self.assertEqual(len(data), len(frame))
            dev = development(data)
            for name in SPLITS:
                self.assertEqual(int(data[f"test_{name}"].sum()), 20)
                self.assertFalse((data[name] & ~dev).any())
            self.assertEqual(data.groupby("user_key")["test_安装"].nunique().max(), 1)
            self.assertEqual(data.loc[dev].groupby("user_key")["安装"].nunique().max(), 1)
            self.assertLess(
                data["event_timestamp"][dev].max(), data["event_timestamp"][data["test_时间"]].min()
            )

            # 破坏一个阶段文件时, 同批次的另一个文件仍存在也必须拒绝使用.
            (run / "Prepare/splits.parquet").write_bytes(b"partial")
            with self.assertRaises(ValueError):
                prepared(run)

    def test_stage_recovery(self) -> None:
        """失败允许同名重试, 成功后的运行目录拒绝覆盖和越界访问."""
        with self.assertRaises(ValueError):
            run_path("../training")
        with TemporaryDirectory() as tmp:
            path = Path(tmp) / "Prepare"
            with self.assertRaises(RuntimeError), stage(path):
                raise RuntimeError("模拟写入中断.")
            self.assertFalse(path.exists())
            with stage(path) as folder:
                (folder / "done").touch()
            with self.assertRaises(FileExistsError), stage(path):
                self.fail("已完成的阶段被覆盖.")
