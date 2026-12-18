"""预检 BigQuery 用量, 仅在指定 --run 时读取真实数据."""

import argparse
import hashlib
import json
import os
import re
import secrets
from datetime import datetime, timedelta, timezone
from pathlib import Path

import pyarrow as pa
import pyarrow.parquet as pq
import yaml
from google.cloud import bigquery as bq

ROOT = Path(__file__).resolve().parents[1]


def config(name):
    """按名称加载工程配置, 不依赖调用目录."""
    return yaml.safe_load((ROOT / 'Config' / f'{name}.yaml').read_text(encoding='utf-8'))


def dataset_name(dataset):
    """校验不能绑定为查询参数的数据集路径, 返回允许用于表名的原值."""
    if not re.fullmatch(r'[a-z][a-z0-9-]+\.[A-Za-z0-9_]+', dataset):
        raise ValueError('数据集名称不合法.')
    return dataset


def prepare(settings):
    """校验单日范围并拼接只读查询, 返回 SQL 与带类型参数."""
    dataset = dataset_name(settings['dataset'])
    target = datetime.strptime(settings['target_date'], '%Y%m%d')
    days = settings['history_days']
    if days < 6 or settings['max_gib'] <= 0 or settings['preview_rows'] <= 0:
        raise ValueError('至少回溯 6 天, 扫描上限与预览行数必须为正.')

    # 只将已校验的表路径放进 SQL, 用户标识以本批随机盐在云端散列.
    files = sorted((ROOT / 'Dataset' / 'Sql').glob('*.sql'))
    sql = '\n'.join(file.read_text(encoding='utf-8') for file in files).replace('__DATASET__', dataset)
    values = {'start': (target - timedelta(days=days)).strftime('%Y%m%d'),
              'week': (target - timedelta(days=6)).strftime('%Y%m%d'),
              'target': settings['target_date'], 'platform': settings['platform'],
              'salt': secrets.token_hex(32), 'first': settings['target_date']}
    params = [bq.ScalarQueryParameter(key, 'STRING', value) for key, value in values.items()]
    params.append(bq.ArrayQueryParameter('formats', 'STRING', settings['formats']))
    return sql, params


def download(job, directory, settings, sql, client=None):
    """分页下载脱敏结果, 完整落盘后才发布文件和生成清单."""
    rows = job.result(page_size=10000)
    if not rows.total_rows:
        raise ValueError('未取得有效目标展示.')
    types = {'FLOAT': pa.float64(), 'INTEGER': pa.int64(), 'STRING': pa.string(), 'BOOLEAN': pa.bool_()}
    schema = pa.schema([(field.name, types[field.field_type]) for field in rows.schema])
    temporary = directory / 'samples.parquet.part'
    with pq.ParquetWriter(temporary, schema, compression='zstd') as writer:
        if 'first_date' in settings:
            # 多日结果使用匿名表的并行列式读取, 不重新提交 SQL.
            from google.cloud.bigquery_storage_v1 import BigQueryReadClient
            with BigQueryReadClient() as reader:
                batches = client.list_rows(job.destination).to_arrow_iterable(
                    bqstorage_client=reader, max_stream_count=8)
                count = 0
                for batch in batches:
                    writer.write_table(pa.Table.from_batches([batch]).cast(schema))
                    count += batch.num_rows
                    if count // 250000 != (count - batch.num_rows) // 250000:
                        print(f'已下载 {count:,} 行', flush=True)
        else:
            for page in rows.pages:
                writer.write_table(pa.Table.from_pylist([dict(row) for row in page], schema=schema))

    # 对照服务端行数, 失败时可用原任务编号重新下载而不重新计费.
    if pq.read_metadata(temporary).num_rows != rows.total_rows:
        raise ValueError('下载不完整.')
    path = directory / 'samples.parquet'
    temporary.replace(path)
    manifest = {**settings, 'rows': rows.total_rows, 'job_id': job.job_id,
                'generated_utc': datetime.now(timezone.utc).isoformat(),
                'bytes_billed': job.total_bytes_billed, 'sql_sha256': hashlib.sha256(sql.encode()).hexdigest(),
                'columns': config('features'), 'time_proxy': 'ad_impression.event_timestamp'}
    (directory / 'manifest.json').write_text(json.dumps(manifest, indent=2), encoding='utf-8')
    print(f'下载完成: {rows.total_rows} 行, {path}')


def main():
    """默认只检查扫描量, 执行或恢复任务后自动验证样本."""
    parser = argparse.ArgumentParser(description=__doc__)
    mode = parser.add_mutually_exclusive_group()
    mode.add_argument('--run', action='store_true')
    mode.add_argument('--resume', metavar='JOB_ID')
    args = parser.parse_args()
    settings = config('dataset')
    sql, params = prepare(settings)
    project = os.environ.get('BIGQUERY_PROJECT') or settings['dataset'].split('.')[0]
    client = bq.Client(project=project, location=settings['location'])
    directory = ROOT / 'Data' / 'Samples' / settings['target_date']
    if args.resume:
        job = client.get_job(args.resume)
        if job.query != sql or any(param.to_api_repr() not in [item.to_api_repr() for item in job.query_parameters]
                                   for param in params if param.name != 'salt'):
            raise ValueError('任务与当前 SQL 或样本配置不一致.')
    else:
        # 回溯日表缺失时停止, 不把缺表误判为零历史.
        inventory = f"SELECT table_id FROM `{settings['dataset']}.__TABLES__` WHERE table_id BETWEEN CONCAT('events_intraday_',@start) AND CONCAT('events_intraday_',@target)"
        tables = client.query(inventory, job_config=bq.QueryJobConfig(query_parameters=params[:1]+params[2:3])).result()
        target = datetime.strptime(settings['target_date'], '%Y%m%d')
        expected = {(target - timedelta(days=offset)).strftime('events_intraday_%Y%m%d')
                    for offset in range(settings['history_days'] + 1)}
        missing = expected - {row.table_id for row in tables}
        if missing:
            raise ValueError(f'缺少日表: {sorted(missing)}')

        # 先预估再用服务端硬上限执行, 仅使用匿名查询结果表.
        estimate = client.query(sql, job_config=bq.QueryJobConfig(dry_run=True, query_parameters=params))
        print(f'预计扫描 {estimate.total_bytes_processed / 2**30:.2f} GiB, 上限 {settings["max_gib"]} GiB.')
        if not args.run:
            return
        if estimate.total_bytes_processed > settings['max_gib'] * 2**30:
            raise ValueError('超出扫描上限, 未执行.')
        job = client.query(sql, job_config=bq.QueryJobConfig(query_parameters=params,
                           maximum_bytes_billed=settings['max_gib'] * 2**30))
        print(f'任务编号: {job.job_id}', flush=True)
    directory.mkdir(parents=True, exist_ok=True)
    download(job, directory, settings, sql)
    from validate import validate
    validate(directory)


if __name__ == '__main__':
    main()
