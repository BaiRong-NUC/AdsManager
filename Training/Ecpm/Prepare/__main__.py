"""从一个已采集的展示批次准备 eCPM 实验."""

import argparse

from Training.Dataset.settings import config, period_name
from Training.Ecpm.artifacts import run_path
from Training.Ecpm.Prepare.samples import prepare


def main() -> None:
    """解析样本日期和实验编号, 冻结本次运行使用的参数."""
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--period", required=True, type=period_name)
    parser.add_argument("--run-id", required=True, type=run_path)
    args = parser.parse_args()
    prepare(args.period, args.run_id, config("ecpm"))


if __name__ == "__main__":
    main()
