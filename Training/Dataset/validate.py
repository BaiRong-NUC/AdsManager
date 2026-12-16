"""从本地 Parquet 反读, 校验历史窗口并生成可复核的预览和质量报告."""

import csv
import json
import math
import random
from collections import Counter
from itertools import groupby
from statistics import fmean, pstdev

import pyarrow.parquet as pq

from pathlib import Path

import yaml

ROOT = Path(__file__).resolve().parents[1]


def check(row, condition, reason):
    """只报告脱敏样本编号, 不输出玩家明细."""
    if not condition:
        raise ValueError(f'{row["sample_id"]}: {reason}')


def verify_history(rows, fields, settings):
    """按安装、格式、时间独立复算日内可验证的价格和计数, 并列展示互不可见."""
    ordered = sorted(rows, key=lambda row: (row['user_key'], row['ad_format'], row['event_timestamp']))
    for _, stream in groupby(ordered, key=lambda row: (row['user_key'], row['ad_format'])):
        recent = []
        previous_count = None
        previous_time = None
        day_count = 0
        for timestamp, group in groupby(stream, key=lambda row: row['event_timestamp']):
            batch = list(group)
            for row in batch:
                check(row, row['event_date'] == settings['target_date'] and row['platform'] == settings['platform']
                      and row['ad_format'] in settings['formats'], '目标范围错误')
                for name in fields['game'] + fields['ads'] + [fields['label']]:
                    value = row[name]
                    check(row, value is None or (math.isfinite(value) and value >= 0), f'{name} 非法')
                count = row['history_ad_count']
                check(row, row['today_ad_count'] >= day_count, '当日展示数少于此前已结算样本数')
                check(row, row[fields['label']] is not None and 0 <= row['active_days_7d'] <= 7, '标签或活跃天数错误')
                check(row, count == batch[0]['history_ad_count'] and (previous_count is None or count == previous_count),
                      '有效价格历史计数不连续')
                check(row, count == 0 or row['seconds_since_last_ad'] > 0, '历史间隔不正确')
                if previous_time is not None:
                    check(row, row['seconds_since_last_ad'] <= (timestamp - previous_time) / 1e6, '上次展示时间错误')

                # 前三次历史可以复算短均值, 满十笔后还可以独立复算长均值和总体标准差.
                lags = [row[f'ecpm_lag_{index}'] for index in range(1, 4)]
                check(row, all((value is not None) == (index < count) for index, value in enumerate(lags)), '历史缺失位置错误')
                check(row, lags[:min(3, len(recent))] == recent[:3], '日内价格顺序错误')
                if not count:
                    check(row, all(row[key] is None for key in ('ecpm_mean_3','ecpm_mean_10','ecpm_std_10')), '无历史不能补零')
                    continue
                short = lags[:min(3, count)]
                check(row, math.isclose(row['ecpm_mean_3'], fmean(short), abs_tol=1e-8), '近三笔均价错误')
                window = short if count <= 3 else recent if len(recent) == 10 else None
                if window:
                    check(row, math.isclose(row['ecpm_mean_10'], fmean(window), abs_tol=1e-8)
                          and math.isclose(row['ecpm_std_10'], pstdev(window), abs_tol=1e-7), '长窗口统计错误')

            # 同微秒的内部批次序号未导出, 只在顺序确定的连续窗口中复核价格.
            recent = ([batch[0][fields['label']]] + recent)[:10] if len(batch) == 1 else []
            previous_count = batch[0]['history_ad_count'] + len(batch)
            previous_time = timestamp
            day_count += len(batch)


def preview_cell(value):
    """预览表避免电子表格把外部字符串当公式, 原始 Parquet 保持不变."""
    if isinstance(value, str) and value.lstrip().startswith(('=', '+', '-', '@')):
        return "'" + value
    return value


def validate(directory):
    """检查字段契约和行数, 验证通过后导出预览及不含玩家标识的汇总报告."""
    settings = json.loads((directory / 'manifest.json').read_text(encoding='utf-8'))
    fields = settings['columns']
    features = fields['fixed'] + fields['game'] + fields['ads']
    table = pq.read_table(directory / 'samples.parquet')
    columns = fields['metadata'] + fields['excluded'] + features + [fields['label']]
    if len(set(features)) != 19 or table.column_names != columns or len(table) != settings['rows'] or not len(table):
        raise ValueError('字段顺序、数量或行数不一致.')
    rows = table.to_pylist()
    if len({row['sample_id'] for row in rows}) != len(rows):
        raise ValueError('样本标识重复.')
    verify_history(rows, fields, settings)

    # 用固定种子在最终样本中抽取预览, 不在原始事件上抽样.
    date = settings['target_date']
    preview = ROOT / 'Data' / 'Preview' / date
    preview.mkdir(parents=True, exist_ok=True)
    selected = random.Random(42).sample(sorted(rows, key=lambda row: row['sample_id']), min(len(rows), settings['preview_rows']))
    with (preview / 'samples_preview.csv').open('w', newline='', encoding='utf-8-sig') as output:
        writer = csv.writer(output)
        writer.writerow(columns)
        writer.writerows([preview_cell(row[key]) for key in columns] for row in selected)

    # 保留各格式和国家分布, 缺失和零收益分别统计.
    users = len({row['user_key'] for row in rows})
    truncated = sum(row['history_truncated'] for row in rows)
    report = [f'# {date} · 广告训练样本质量', '',
              f'有效样本 {len(rows):,} 条, 安装 {users:,} 个, 预览 {len(selected):,} 条, 重复样本 ID 0 条.',
              f'向前回溯 {settings["history_days"]} 天, 首次触达早于窗口或未知的样本 {truncated:,} 条.',
              'T 为目标展示时间代理, 不是实际决策时间. 日期按 GA4 属性日, 会话按 ga_session_id.',
              '校验通过: 字段、标签、历史计数、日内可复算的滞后价格及价格窗口.', '',
              '## 价格分布 (美元 eCPM)', '', '|格式|数量|零收益|均价|P50|P75|P90|P99|', '|---|---:|---:|---:|---:|---:|---:|---:|']
    for ad_format in settings['formats']:
        prices = sorted(row[fields['label']] for row in rows if row['ad_format'] == ad_format)
        if not prices:
            report.append(f'|{ad_format}|0|—|—|—|—|—|—|')
            continue
        quantiles = '|'.join(f'{prices[math.ceil(len(prices)*fraction)-1]:.4f}' for fraction in (.5,.75,.9,.99))
        report.append(f'|{ad_format}|{len(prices)}|{prices.count(0)}|{fmean(prices):.4f}|{quantiles}|')
    # 阈值仅用于提示人工检查, 不改动实际价格和会话时长.
    report.extend(['', '## 需复核的样本 (保留原值, 各项可能重叠)', '',
                   f'- 展示 eCPM 超过 1000 美元: {sum(row[fields["label"]] > 1000 for row in rows)} 条.',
                   f'- 同格式展示间隔不足 1 秒: {sum(row["seconds_since_last_ad"] is not None and row["seconds_since_last_ad"] < 1 for row in rows)} 条.',
                   f'- 会话时长超过 24 小时: {sum((row["session_duration"] or 0) > 86400 for row in rows)} 条.',
                   '- 以上只提示极端值, 不等于无效流量. 未按完整测试设备名单排查.',
                   '- 当日展示数按属性日计算, 客户端按 UTC. 价格笔数仅覆盖查询窗口, 不等于终身历史.',
                   '- play_time 按毫秒处理, 仅对 T 前已结束的对局去重结算.',
                   '', '## 输入缺失', '', '|字段|缺失数|缺失率|', '|---|---:|---:|'])
    for key in features:
        missing = sum(row[key] is None or str(row[key]).strip().lower() in ('', 'null', 'unknown', '(not set)') for row in rows)
        report.append(f'|{key}|{missing}|{missing/len(rows):.2%}|')
    history = Counter('0' if count == 0 else '1-3' if count <= 3 else '4-10' if count <= 10 else '11+'
                      for count in table['history_ad_count'].to_pylist())
    report.extend(['', '## 历史笔数', ''] + [f'- {key}: {history[key]}' for key in ('0','1-3','4-10','11+')])
    report.extend(['', '## 各国家或地区', '', '|地区|样本数|', '|---|---:|'])
    report.extend(f'|{key or "未知"}|{value}|' for key, value in Counter(table['country'].to_pylist()).most_common())
    destination = ROOT / 'Reports' / date / 'dataset_quality.md'
    destination.parent.mkdir(parents=True, exist_ok=True)
    destination.write_text('\n'.join(report) + '\n', encoding='utf-8')
    print(f'验证通过: {destination}')


if __name__ == '__main__':
    settings_file = ROOT / 'Config' / 'dataset.yaml'
    validate(ROOT / 'Data' / 'Samples' / yaml.safe_load(settings_file.read_text(encoding='utf-8'))['target_date'])
