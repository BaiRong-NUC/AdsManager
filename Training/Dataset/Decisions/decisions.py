"""从 BigQuery 直接读取决策样本. 默认只预估扫描量, --run 后按批生成 Parquet."""

import secrets
from datetime import datetime, timedelta
from pathlib import Path
from tempfile import TemporaryDirectory
from typing import Any

import pyarrow as pa
import pyarrow.parquet as pq
from google.cloud import bigquery as bq

from Training.Dataset.Decisions.decision_details import decision_rows
from Training.Dataset.Decisions.decision_snapshot import (
    AD_VALUES,
    CATEGORIES,
    MODEL_FIELDS,
)
from Training.Dataset.settings import dataset_name


def fields(strings: str = "", integers: str = "", numbers: str = "") -> list[tuple[str, pa.DataType]]:
    """根据三组空格分隔的协议字段名返回 Arrow 类型, 避免首批全空时错误推断类型."""
    return (
        [(key, pa.string()) for key in strings.split()]
        + [(key, pa.int64()) for key in integers.split()]
        + [(key, pa.float64()) for key in numbers.split()]
    )


def feature_type(name: str) -> pa.DataType:
    """按 SDK 特征的实际语义返回 Arrow 类型, 计数不能被自动转换成浮点数."""
    if name in CATEGORIES:
        return pa.string()
    if name in AD_VALUES:
        return pa.float64()
    return pa.int64()


def schema() -> pa.Schema:
    """构造决策、预测输入、两次库存和各类结果独立的嵌套 Parquet 结构."""
    # 特征使用训练配置顺序. 布尔点位仍存原协议的 0/1, 本地解码出的标记为布尔值.
    features = pa.struct([(name, feature_type(name)) for name in MODEL_FIELDS])
    inventory = pa.list_(
        pa.struct(
            fields("state", "tier")
            + [("can_request", pa.bool_()), ("retrying", pa.bool_()), ("disabled", pa.bool_())]
        )
    )
    recent = pa.list_(pa.struct(fields("source", "age_ms") + [("settled", pa.bool_())]))
    snapshot = pa.struct(
        fields("model_version input_status", "snapshot_version through_sequence")
        + [
            ("features", features),
            ("inventory_before", inventory),
            ("inventory_adopted", inventory),
            ("recent_shows", recent),
        ]
    )
    # 上探摘要中的 reference_ecpm 是预测价 P, ecpm_lag_1 是最新展示实收 C, probe_ecpm 是判定价 S.
    # 快照的同名历史独立解码, 末次展示待结算时快照仍可能含更早的已结算价格.
    summary = pa.struct(
        fields(
            "decision_id decision_country ad_format policy_version config_version selection_reason last_probe_result",
            "decision_time_ms target_tier is_probe normal_tier probe_tier window_ms decline_count base_ready "
            "probe_count_24h seconds_since_probe normal_shows_since_probe",
            "reference_ecpm probe_multiplier probe_ecpm ecpm_lag_1 ecpm_lag_2 ecpm_lag_3 decay_rate",
        )
    )

    # 加载终态可以缺失. 实际展示库存可追溯到别轮甚至没有正式决策的基准请求.
    request = pa.struct(
        fields(
            "ad_unique_id ad_format ad_unit_name decision_id load_reason parent_load_id",
            "request_time_ms actual_tier",
            "predicted_value",
        )
    )
    parts = " ".join(f"network_responses_{index}" for index in range(2, 9))
    result = pa.struct(
        fields(
            "ad_unique_id ad_format ad_unit_name ad_source message network_responses " + parts,
            "success load_duration_ms retry_times code network_response_version "
            "network_response_count network_response_truncated",
            "value",
        )
    )
    load = pa.struct(fields("ad_unique_id ad_format") + [("request", request), ("result", result)])

    # 展示、失败与收益按机会归并, 业务上未发生的阶段保留空数组或空对象.
    context = "show_id decision_id ad_format placement level_id unit_id flag ad_unique_id load_decision_id "
    stage = pa.struct(
        fields(
            context + "event_id show_status fallback_reason reject_reason",
            "status_time_ms target_tier is_first_opportunity target_ready base_ready "
            "actual_tier is_fallback show_wait_ms",
        )
    )
    failure = pa.struct(fields(context + "ad_source message", "is_ready code", "value"))
    revenue = pa.struct(
        fields(context + "revenue_id ad_platform ad_unit_name ad_source currency reward_type", numbers="value")
    )
    show = pa.struct(
        fields("show_id decision_id ad_format load_decision_id ad_unique_id")
        + [
            ("inventory_load", load),
            ("stages", pa.list_(stage)),
            ("failure", failure),
            ("revenues", pa.list_(revenue)),
        ]
    )
    return pa.schema(
        fields("user_key decision_id event_date app_version geo_country", "event_timestamp")
        + [
            ("summary", summary),
            ("snapshot", snapshot),
            ("loads", pa.list_(load)),
            ("opportunities", pa.list_(show)),
        ]
    )


def prepare(
    settings: dict[str, Any],
) -> tuple[str, list[bq.ScalarQueryParameter | bq.ArrayQueryParameter], list[str]]:
    """校验日期、数据集和表类型, 返回只读 SQL、绑定参数和需要覆盖的日表."""
    dataset = dataset_name(settings["dataset"])
    prefix = {"intraday": "events_intraday_", "daily": "events_"}[settings["source"]]
    dates = [settings[key] for key in ("start_date", "target_date", "through_date")]
    if any(
        not isinstance(day, str) or len(day) != 8 or not day.isascii() or not day.isdigit() for day in dates
    ):
        raise ValueError("日期必须是八位数字 YYYYMMDD.")
    start, target, through = [datetime.strptime(day, "%Y%m%d") for day in dates]
    if not start <= target <= through or settings["max_gib"] <= 0:
        raise ValueError("要求起始日 <= 决策截止日 <= 随访截止日, 扫描上限为正.")
    if not settings["formats"] or set(settings["formats"]) - {"INTER", "REWARDED"}:
        raise ValueError("仅支持 INTER 和 REWARDED.")

    # 仅插入受控表名前缀. 日期、平台、广告格式和本批匿名盐均传给 BigQuery 参数绑定.
    sql = Path(__file__).with_suffix(".sql").read_text(encoding="utf-8")
    sql = sql.replace("__DATASET__", dataset).replace("__TABLES__", prefix)
    values = {
        "start": settings["start_date"],
        "target": settings["target_date"],
        "through": settings["through_date"],
        "platform": settings["platform"],
        "salt": secrets.token_hex(32),
    }
    params: list[bq.ScalarQueryParameter | bq.ArrayQueryParameter] = [
        bq.ScalarQueryParameter(key, "STRING", value) for key, value in values.items()
    ]
    params.append(bq.ArrayQueryParameter("formats", "STRING", settings["formats"]))
    tables = [
        dataset + "." + prefix + (start + timedelta(days=i)).strftime("%Y%m%d")
        for i in range((through - start).days + 1)
    ]
    return sql, params, tables


def query(client: bq.Client, settings: dict[str, Any], run: bool) -> bq.QueryJob | None:
    """用注入的 BigQuery 客户端预估扫描量, 执行时校验日表并设置服务端计费上限, 返回查询任务."""
    sql, params, tables = prepare(settings)
    estimate = client.query(sql, job_config=bq.QueryJobConfig(dry_run=True, query_parameters=params))
    limit = int(settings["max_gib"] * 2**30)
    size = estimate.total_bytes_processed
    if size is None:
        raise ValueError("BigQuery 未提供预估扫描量.")
    print(f"预计扫描 {size / 2**30:.2f} GiB, 上限 {settings['max_gib']} GiB.")
    if not run:
        return None
    if size > limit:
        raise ValueError("超出扫描上限, 未执行.")

    # 缺失日表时阻止生成残缺样本, 每轮查询只选择一种导出表.
    for table in tables:
        client.get_table(table)
    return client.query(sql, job_config=bq.QueryJobConfig(query_parameters=params, maximum_bytes_billed=limit))


def download(job: bq.QueryJob, settings: dict[str, Any], destination: Path) -> tuple[int, int]:
    """逐批解码一个查询任务, 完整校验并原子发布文件后返回决策数及快照匹配数."""
    destination.parent.mkdir(parents=True, exist_ok=True)
    result = job.result(page_size=500)
    layout = schema()
    total = matched = groups = 0
    with TemporaryDirectory(dir=destination.parent) as temporary:
        path = Path(temporary) / destination.name
        with pq.ParquetWriter(path, layout, compression="zstd") as writer:
            # 每次运行在云端归成一组, 一个 SDK 会话不会被分页截断.
            batch = []
            for group in result:
                groups += 1
                for row in decision_rows(group, settings["target_date"]):
                    total += 1
                    matched += row["snapshot"] is not None
                    batch.append(row)
                    if len(batch) == 2000:
                        writer.write_table(pa.Table.from_pylist(batch, schema=layout))
                        batch.clear()
            if batch:
                writer.write_table(pa.Table.from_pylist(batch, schema=layout))

        # 空查询或下载中断时保留上一次有效文件, 缺快照的正式决策仍计入分母.
        if not total:
            raise ValueError("查询范围内没有可用的 SDK 决策.")
        if groups != result.total_rows or pq.read_metadata(path).num_rows != total:
            raise ValueError("决策结果下载不完整.")
        path.replace(destination)
    print(
        f"共 {total} 次决策, 匹配快照 {matched} 次 ({matched / total:.2%}), 缺失 {total - matched} 次. {destination}"
    )
    return total, matched
