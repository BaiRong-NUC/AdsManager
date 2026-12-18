"""生成单日展示样本, 供月度任务复用查询参数、预检与分批下载."""

import hashlib
import json
import secrets
from datetime import UTC, datetime, timedelta
from pathlib import Path
from tempfile import TemporaryDirectory
from typing import Any

import pyarrow as pa
import pyarrow.parquet as pq
from google.cloud import bigquery as bq
from google.cloud.bigquery_storage_v1 import BigQueryReadClient

from Training.Dataset.settings import ROOT, config, dataset_name

QueryParameter = bq.ScalarQueryParameter | bq.ArrayQueryParameter


def prepare(settings: dict[str, Any]) -> tuple[str, list[QueryParameter]]:
    """按给定目标日和历史天数拼接 SQL, 返回只读查询及同批使用的参数."""
    dataset = dataset_name(settings["dataset"])
    target = datetime.strptime(settings["target_date"], "%Y%m%d")
    days = settings["history_days"]
    if days < 6 or settings["max_gib"] <= 0 or settings["preview_rows"] <= 0:
        raise ValueError("至少回溯 6 天, 扫描上限与预览行数必须为正.")

    # 将国家、价格和次数的取值规则留在 SQL. 同一批次只生成一次匿名盐.
    files = sorted(Path(__file__).with_name("Sql").glob("*.sql"))
    sql = "\n".join(file.read_text(encoding="utf-8") for file in files).replace("__DATASET__", dataset)
    values = {
        "start": (target - timedelta(days=days)).strftime("%Y%m%d"),
        "week": (target - timedelta(days=6)).strftime("%Y%m%d"),
        "target": settings["target_date"],
        "platform": settings["platform"],
        "salt": secrets.token_hex(32),
        "first": settings["target_date"],
    }
    params: list[QueryParameter] = [
        bq.ScalarQueryParameter(key, "STRING", value) for key, value in values.items()
    ]
    params.append(bq.ArrayQueryParameter("formats", "STRING", settings["formats"]))
    return sql, params


def execute(
    client: bq.Client, sql: str, params: list[QueryParameter], limit_gib: float, run: bool
) -> bq.QueryJob | None:
    """先预估查询量, 仅在允许执行且预估未超限时提交有费用上限的查询."""
    estimate = client.query(sql, job_config=bq.QueryJobConfig(dry_run=True, query_parameters=params))
    size = estimate.total_bytes_processed
    if size is None:
        raise ValueError("BigQuery 未提供预估扫描量.")
    print(f"预计扫描 {size / 2**30:.2f} GiB, 上限 {limit_gib} GiB.")
    if not run:
        return None

    # 客户端检查和服务端硬上限使用相同的字节数.
    limit = int(limit_gib * 2**30)
    if size > limit:
        raise ValueError("超出扫描上限, 未执行.")
    job = client.query(sql, job_config=bq.QueryJobConfig(query_parameters=params, maximum_bytes_billed=limit))
    print(f"任务编号 {job.job_id}", flush=True)
    return job


def resume(
    client: bq.Client, job_id: str, sql: str, params: list[QueryParameter], *, reuse_salt: bool
) -> bq.QueryJob:
    """恢复相同查询和参数的任务, 需要衔接下一步时取回原批次的匿名盐."""
    job = client.get_job(job_id)
    if not isinstance(job, bq.QueryJob) or job.query != sql:
        raise ValueError("任务类型或 SQL 与目标批次不符.")

    # 逐项检查日期、格式和平台. 恢复月度第二步时连匿名盐也须与预热任务一致.
    original = {item.name: item.to_api_repr() for item in job.query_parameters}
    if original.keys() != {param.name for param in params}:
        raise ValueError("恢复任务的参数清单不完整或与目标批次不符.")
    for param in params:
        if reuse_salt and isinstance(param, bq.ScalarQueryParameter) and param.name == "salt":
            param.value = original["salt"]["parameterValue"]["value"]
        elif original.get(param.name) != param.to_api_repr():
            raise ValueError(f"恢复任务参数不符, 参数名 {param.name}.")
    return job


def download(job: bq.QueryJob, directory: Path, settings: dict[str, Any], sql: str, client: bq.Client) -> None:
    """分页下载已脱敏的展示, 核对服务端行数后发布 Parquet 和批次清单."""
    rows = job.result(page_size=10000)
    if not rows.total_rows:
        raise ValueError("未取得有效目标展示.")
    types = {"FLOAT": pa.float64(), "INTEGER": pa.int64(), "STRING": pa.string(), "BOOLEAN": pa.bool_()}
    schema = pa.schema([(field.name, types[field.field_type]) for field in rows.schema])
    directory.mkdir(parents=True, exist_ok=True)
    with TemporaryDirectory(dir=directory) as staging:
        temporary = Path(staging) / "samples.parquet"
        with pq.ParquetWriter(temporary, schema, compression="zstd") as writer:
            if "first_date" in settings:
                # 月度结果通过 Storage Read API 按列并行读取, 复用匿名结果表.
                if job.destination is None:
                    raise ValueError("月度任务没有可读取的结果表.")
                reader = BigQueryReadClient()
                with reader:
                    batches = client.list_rows(job.destination).to_arrow_iterable(
                        bqstorage_client=reader, max_stream_count=8
                    )
                    count = 0
                    for batch in batches:
                        writer.write_table(pa.Table.from_batches([batch]).cast(schema))
                        count += batch.num_rows
                        if count // 250000 != (count - batch.num_rows) // 250000:
                            print(f"已下载 {count:,} 行", flush=True)
            else:
                # 单日查询直接分页, 先固定列类型以覆盖首批全部为空的历史字段.
                for page in rows.pages:
                    writer.write_table(pa.Table.from_pylist([dict(row) for row in page], schema=schema))

        # 下载中断或行数不一致时, 临时文件随上下文清理, 可使用任务号继续下载.
        if pq.read_metadata(temporary).num_rows != rows.total_rows:
            raise ValueError("下载不完整.")
        manifest = {
            **settings,
            "rows": rows.total_rows,
            "job_id": job.job_id,
            "generated_utc": datetime.now(UTC).isoformat(),
            "bytes_billed": job.total_bytes_billed,
            "sql_sha256": hashlib.sha256(sql.encode()).hexdigest(),
            "columns": config("features"),
            "time_proxy": "ad_impression.event_timestamp",
        }
        description = Path(staging) / "manifest.json"
        description.write_text(json.dumps(manifest, indent=2), encoding="utf-8")
        temporary.replace(directory / temporary.name)
        description.replace(directory / description.name)
    print(f"下载完成, {rows.total_rows} 行, {directory}")


def day(client: bq.Client, settings: dict[str, Any], run: bool, job_id: str | None) -> Path | None:
    """取单日样本. 新查询检查回溯日表, 恢复任务沿用原结果. 预检时返回空值."""
    sql, params = prepare(settings)
    if job_id:
        job = resume(client, job_id, sql, params, reuse_salt=True)
    else:
        # 缺少原始日表会把已有历史误判为冷启动, 必须在下载前识别.
        inventory = (
            f"SELECT table_id FROM `{settings['dataset']}.__TABLES__` "
            "WHERE table_id BETWEEN CONCAT('events_intraday_',@start) AND CONCAT('events_intraday_',@target)"
        )
        dates = [param for param in params if param.name in ("start", "target")]
        tables = client.query(inventory, job_config=bq.QueryJobConfig(query_parameters=dates)).result()
        target = datetime.strptime(settings["target_date"], "%Y%m%d")
        expected = {
            (target - timedelta(days=offset)).strftime("events_intraday_%Y%m%d")
            for offset in range(settings["history_days"] + 1)
        }
        missing = expected - {row.table_id for row in tables}
        if missing:
            raise ValueError(f"缺少日表 {sorted(missing)}.")
        job = execute(client, sql, params, settings["max_gib"], run)
        if job is None:
            return None

    # 单日与月度结果分目录保存, 供独立校验与离线训练读取.
    directory = ROOT / "Data" / "Samples" / settings["target_date"]
    download(job, directory, settings, sql, client)
    return directory
