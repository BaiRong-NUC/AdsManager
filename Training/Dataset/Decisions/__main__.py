"""从 BigQuery 读取 SDK 决策明细. 默认只预估扫描量, --run 才下载."""

import argparse
import os

from google.cloud import bigquery as bq

from Training.Dataset.Decisions.decisions import download, query
from Training.Dataset.settings import ROOT, config


def main() -> None:
    """确定决策日与随访日范围, 以同批匿名安装键关联跨日结果."""
    settings = config("dataset")
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--start", help="首个决策日 YYYYMMDD, 默认与 --end 同日")
    parser.add_argument("--end", default=settings["target_date"], help="最后一个决策日 YYYYMMDD")
    parser.add_argument("--through", help="随访至 YYYYMMDD, 默认与 --end 同日")
    parser.add_argument("--source", choices=("intraday", "daily"), default="intraday")
    parser.add_argument("--run", action="store_true")
    args = parser.parse_args()
    settings.update(
        start_date=args.start or args.end,
        target_date=args.end,
        through_date=args.through or args.end,
        source=args.source,
    )

    # 先验证表和费用上限. 下载目录同时区分表源、决策批次和随访截止日.
    project = os.environ.get("BIGQUERY_PROJECT") or settings["dataset"].split(".")[0]
    with bq.Client(project=project, location=settings["location"]) as client:
        job = query(client, settings, args.run)
        if job is None:
            return
        print(f"任务编号 {job.job_id}", flush=True)
        period = f"{settings['start_date']}-{args.end}-{settings['through_date']}"
        download(job, settings, ROOT / "Data" / "Decisions" / args.source / period / "decisions.parquet")


if __name__ == "__main__":
    main()
