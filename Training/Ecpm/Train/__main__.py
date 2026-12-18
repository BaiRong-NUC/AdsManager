"""训练各价格候选, 或按已经保存的选型重拟合一个最终模型."""

import argparse

from Training.Ecpm.artifacts import run_path
from Training.Ecpm.Train.fit import train


def main() -> None:
    """根据运行编号读取准备产物, --final 要求同一运行已经完成评估."""
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--run-id", required=True, type=run_path)
    parser.add_argument("--final", action="store_true", help="对入选目标重新拟合")
    args = parser.parse_args()
    train(args.run_id, args.final)


if __name__ == "__main__":
    main()
