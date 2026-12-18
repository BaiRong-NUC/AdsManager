"""对照单日与月度实验, 复核按安装聚类的不确定性和分组误差."""
import argparse
import numpy as np
import pandas as pd

from heatmap import LABELS
from report import compare, segments
from run import ALL, ROOT, load, splits


def collect(frame, folder):
    """核对验证集顺序和预测误差, 保存各模型相对完整模型的配对差值."""
    intervals, parts = [], []
    scores = pd.read_csv(folder / 'ablation.csv')
    for split, mask in splits(frame):
        prices = pd.read_parquet(folder / f'predictions_{split}.parquet')
        if not prices.index.equals(frame.index[mask]):
            raise ValueError('样本与预测行不匹配.')
        valid = frame.loc[prices.index]
        expected = scores[scores.split == split].set_index('model').mae
        np.testing.assert_allclose(prices.sub(valid.target_ecpm, axis=0).abs().mean(), expected[prices.columns])
        intervals.append(compare(valid, prices, split))
        parts.extend(segments(valid, prices, split))
        print(split, len(valid), valid.user_key.nunique(), pd.to_datetime(valid.event_timestamp.min(), unit='us', utc=True))
    result = scores.merge(pd.concat(intervals), on=['split', 'model'], validate='one_to_one')
    result.to_csv(folder / 'comparison.csv', index=False)
    pd.DataFrame(parts).to_csv(folder / 'segments.csv', index=False)
    return result


def tables(frame, folder, reference):
    """输出 19 项特征概览和同设备验证结果, 供分析文档引用."""
    result = collect(frame, folder)
    daily = pd.read_csv(ROOT / 'Reports' / reference / 'Features/GPU/ablation.csv')
    paired = result.merge(daily, on=['model', 'split'], suffixes=('_month', '_day'), validate='one_to_one')
    paired.to_csv(folder / 'day_vs_month.csv', index=False)
    inputs = pd.read_csv(folder / 'target_association.csv', index_col=0)
    inputs['name'] = pd.Series(LABELS)
    weights = pd.read_csv(folder / 'importance.csv')
    for name in ('shap', 'permutation'):
        inputs = inputs.join(weights.pivot(index='feature', columns='split', values=name).add_prefix(name + '_'))
    inputs['missing'] = frame[ALL].replace('缺失', np.nan).isna().sum()
    inputs.to_csv(folder / 'feature_summary.csv')
    print(inputs.round(3).to_string())
    print('国家数', frame.country[frame.country != '缺失'].nunique(), '无历史', frame.history_ad_count.eq(0).sum())


if __name__ == '__main__':
    parser = argparse.ArgumentParser()
    parser.add_argument('--day', required=True)
    parser.add_argument('--reference', default='20261214')
    args = parser.parse_args()
    tables(*load(args.day), args.reference)
