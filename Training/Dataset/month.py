"""一次匿名批次覆盖连续 30 个目标日及其 30 天预热期."""
import argparse
import os
from datetime import datetime, timedelta
from pathlib import Path

from generate import ROOT, bq, config, prepare


def window(end):
    """按结束日生成两个不重叠的只读查询, 共享同批匿名盐."""
    settings = config('dataset')
    last = datetime.strptime(end, '%Y%m%d')
    dates = [(last - timedelta(days=index)).strftime('%Y%m%d') for index in range(60)]
    settings.update(target_date=end, first_date=dates[29])
    if settings['history_days'] != 30:
        raise ValueError('月度窗口需要 30 天历史.')
    source, params = prepare(settings)
    params[1].value = dates[35]
    params[-2].value = dates[29]
    directory = Path(__file__).parent / 'Window'
    start, rest = source.split('events AS (', 1)
    history = start.rstrip().removesuffix(',') + '\n' + (directory / 'history.sql').read_text(encoding='utf8')
    # 仅用当前批次的匿名结果表补齐历史, 不创建长期表.
    main = start + 'events AS (' + rest.split('game AS (')[0]
    main = main.replace('FROM parsed\n  -- HISTORY_SOURCE', 'FROM (SELECT * FROM parsed UNION ALL SELECT * FROM `__PRIOR__`)')
    main += (directory / 'windows.sql').read_text(encoding='utf8') + '\n'
    main += source[source.index('SELECT sample_id,user_key'):].replace("PARSE_DATE('%Y%m%d',@start)",
                  "DATE_SUB(PARSE_DATE('%Y%m%d',event_date),INTERVAL 30 DAY)")
    return settings, dates, params, history, main


def execute(client, sql, params, settings, run):
    """检查查询字节, 在配置上限内执行并打印可恢复的任务号."""
    estimate = client.query(sql, job_config=bq.QueryJobConfig(dry_run=True, query_parameters=params))
    size = estimate.total_bytes_processed / 2**30
    print(f'预估 {size:.2f} GiB', flush=True)
    if size > settings['max_gib']:
        raise ValueError('超过单次扫描限制.')
    if run:
        job = client.query(sql, job_config=bq.QueryJobConfig(query_parameters=params,
                           maximum_bytes_billed=settings['max_gib'] * 2**30))
        print(job.job_id, flush=True)
        return job


def main():
    """校验日表, 支持复用前一阶段的匿名查询结果."""
    parser = argparse.ArgumentParser()
    parser.add_argument('--end', required=True)
    parser.add_argument('--run', action='store_true')
    parser.add_argument('--history')
    parser.add_argument('--resume')
    args = parser.parse_args()
    settings, dates, params, history, query = window(args.end)
    client = bq.Client(project=os.environ['BIGQUERY_PROJECT'], location=settings['location'])
    inventory = client.query(f"SELECT table_id FROM `{settings['dataset']}.__TABLES__` WHERE row_count>0").result()
    if {'events_intraday_' + day for day in dates} - {row.table_id for row in inventory}:
        raise ValueError('缺少日表.')
    params[0].value, params[2].value = dates[-1], dates[30]
    if args.history:
        prior = client.get_job(args.history)
        if prior.query != history:
            raise ValueError('历史 SQL 不符.')
        original = {item.name: item.to_api_repr() for item in prior.query_parameters}
        for param in params:
            if param.name == 'salt':
                param.value = original['salt']['parameterValue']['value']
            elif original[param.name] != param.to_api_repr():
                raise ValueError('历史参数不符.')
    else:
        if args.resume:
            parser.error('--resume 必须同时传入 --history')
        prior = execute(client, history, params, settings, args.run)
        if not prior:
            return
    prior.result(max_results=1)
    query = query.replace('__PRIOR__', str(prior.destination))
    params[0].value, params[2].value = dates[29], dates[0]
    job = client.get_job(args.resume) if args.resume else execute(client, query, params, settings, args.run)
    if not job:
        return
    if args.resume and job.query != query:
        raise ValueError('目标 SQL 不符.')
    print('样本行数', job.result(max_results=1).total_rows, flush=True)
    directory = ROOT / 'Data/Samples' / (dates[29] + '-' + dates[0])
    directory.mkdir(parents=True, exist_ok=True)
    settings.update(history_job=prior.job_id, history_bytes=prior.total_bytes_billed)
    from generate import download
    download(job, directory, settings, query, client)


if __name__ == '__main__':
    main()
