"""单次匿名批次覆盖连续 30 个目标日与此前 30 天, 预热和目标查询共用匿名盐."""

from datetime import datetime, timedelta
from pathlib import Path

from google.cloud import bigquery as bq

from Training.Dataset.Impressions.generate import (
    QueryParameter,
    download,
    execute,
    prepare,
    resume,
)
from Training.Dataset.settings import ROOT, config


def window(end: str):
    """根据结束日生成预热与目标区间, 返回配置、日期、两步共享的参数和 SQL."""
    settings = config("dataset")
    last = datetime.strptime(end, "%Y%m%d")
    dates = [(last - timedelta(days=index)).strftime("%Y%m%d") for index in range(60)]
    settings.update(target_date=end, first_date=dates[29])
    if settings["history_days"] != 30:
        raise ValueError("月度窗口需要 30 天历史.")

    # 复用单日查询的原始字段和最终投影, 月度只替换历史来源和滚动窗口.
    source, params = prepare(settings)
    values = {"week": dates[35], "first": dates[29]}
    for param in params:
        if isinstance(param, bq.ScalarQueryParameter) and param.name in values:
            param.value = values[param.name]
    directory = Path(__file__).with_name("Window")
    start, rest = source.split("events AS (", 1)
    history = start.rstrip().removesuffix(",") + "\n" + (directory / "history.sql").read_text(encoding="utf8")
    main = start + "events AS (" + rest.split("game AS (")[0]
    main = main.replace(
        "FROM parsed\n  -- HISTORY_SOURCE", "FROM (SELECT * FROM parsed UNION ALL SELECT * FROM `__PRIOR__`)"
    )
    main += (directory / "windows.sql").read_text(encoding="utf8") + "\n"
    main += source[source.index("SELECT sample_id,user_key") :].replace(
        "PARSE_DATE('%Y%m%d',@start)", "DATE_SUB(PARSE_DATE('%Y%m%d',event_date),INTERVAL 30 DAY)"
    )
    return settings, dates, params, history, main


def set_range(params: list[QueryParameter], first: str, last: str) -> None:
    """只替换当前扫描的首尾两天, 两次扫描使用同一组匿名盐、平台和格式."""
    for param in params:
        if isinstance(param, bq.ScalarQueryParameter):
            if param.name == "start":
                param.value = first
            elif param.name == "target":
                param.value = last


def month(client: bq.Client, end: str, run: bool, history_id: str | None, job_id: str | None) -> Path | None:
    """检查两段日表并执行或恢复月度下载, 返回本地样本目录. 仅预检时返回空值."""
    if job_id and not history_id:
        raise ValueError("--resume 必须同时传入 --history.")
    settings, dates, params, history, query = window(end)
    inventory = client.query(
        f"SELECT table_id FROM `{settings['dataset']}.__TABLES__` WHERE row_count>0"
    ).result()
    if {"events_intraday_" + day for day in dates} - {row.table_id for row in inventory}:
        raise ValueError("缺少日表.")

    # 预热阶段先确认数据来源. 恢复历史任务时必须复用原匿名盐.
    set_range(params, dates[-1], dates[30])
    if history_id:
        prior = resume(client, history_id, history, params, reuse_salt=True)
    else:
        prior = execute(client, history, params, settings["max_gib"], run)
        if prior is None:
            return None
    prior.result(max_results=1)
    if prior.destination is None:
        raise ValueError("预热任务没有返回匿名结果表.")

    # 目标期只读取本批预热结果与后 30 天, 两段日期互不重叠.
    query = query.replace("__PRIOR__", str(prior.destination))
    set_range(params, dates[29], dates[0])
    if job_id:
        job = resume(client, job_id, query, params, reuse_salt=False)
    else:
        job = execute(client, query, params, settings["max_gib"], run)
        if job is None:
            return None

    # 两次扫描的任务号和计费量写入清单, 只下载目标区间的展示行.
    directory = ROOT / "Data" / "Samples" / (dates[29] + "-" + dates[0])
    settings.update(history_job=prior.job_id, history_bytes=prior.total_bytes_billed)
    download(job, directory, settings, query, client)
    return directory
