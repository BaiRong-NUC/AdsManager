"""导出已经完成测试的 eCPM 模型及 SDK 对照样本."""

import argparse

from Training.Ecpm.artifacts import run_path
from Training.Ecpm.Export.package import export


def main() -> None:
    """解析实验编号, 读取同一运行的最终模型、测试记录和特征清单."""
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--run-id", required=True, type=run_path)
    export(parser.parse_args().run_id)


if __name__ == "__main__":
    main()
