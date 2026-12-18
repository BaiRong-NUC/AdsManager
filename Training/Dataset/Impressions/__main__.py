"""按单日或连续 30 天生成历史展示样本, 也可以独立校验已有本地文件."""

import argparse
import os

from google.cloud import bigquery as bq

from Training.Dataset.Impressions.generate import day
from Training.Dataset.Impressions.month import month
from Training.Dataset.Impressions.validate import validate
from Training.Dataset.settings import ROOT, config, period_name


def main() -> None:
    """选择一种取数方式, 下载完成后按实际样本日期检查历史窗口."""
    settings = config("dataset")
    parser = argparse.ArgumentParser(description=__doc__)
    commands = parser.add_subparsers(dest="action", required=True)
    daily = commands.add_parser("day", help="单日查询和下载")
    monthly = commands.add_parser("month", help="预热与目标日各 30 天")
    monthly.add_argument("--end", required=True)
    monthly.add_argument("--history", help="复用预热任务号")
    for command in (daily, monthly):
        mode = command.add_mutually_exclusive_group()
        mode.add_argument("--run", action="store_true", help="通过预检后执行查询")
        mode.add_argument("--resume", metavar="JOB_ID", help="复用目标任务号下载")
    local = commands.add_parser("validate", help="只校验本地样本")
    local.add_argument("--period", type=period_name, default=settings["target_date"])
    args = parser.parse_args()

    # 本地复核独立于云端凭据和 BigQuery 客户端初始化.
    if args.action == "validate":
        validate(ROOT / "Data" / "Samples" / args.period)
        return

    # 单日和月度使用相同的计费项目与位置. 单纯预检不会落盘.
    project = os.environ.get("BIGQUERY_PROJECT") or settings["dataset"].split(".")[0]
    with bq.Client(project=project, location=settings["location"]) as client:
        if args.action == "day":
            folder = day(client, settings, args.run, args.resume)
        else:
            folder = month(client, args.end, args.run, args.history, args.resume)
    if folder is not None:
        validate(folder)


if __name__ == "__main__":
    main()
