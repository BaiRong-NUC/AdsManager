"""汇总离线预测, 输出按安装聚类的区间和分组误差."""
import argparse
import hashlib
import matplotlib
matplotlib.use('Agg')
import matplotlib.pyplot as plt
import numpy as np
import pandas as pd
from run import ALL, ROOT, SEED, load, splits


def compare(valid, matrix, split):
    """按安装整组重采样 1000 次, 估计各方案相对 A 的配对 MAE 差值区间."""
    errors = matrix.sub(valid.target_ecpm, axis=0).abs()
    delta = errors.sub(errors.A, axis=0)
    grouped = delta.groupby(valid.user_key)
    totals = grouped.sum()
    counts = grouped.size().to_numpy()
    rng = np.random.default_rng(SEED)
    weights = rng.multinomial(len(counts), np.full(len(counts), 1/len(counts)), size=1000)
    diffs = (weights @ totals.to_numpy()) / (weights @ counts)[:, None]
    low, high = np.quantile(diffs, [.025, .975], axis=0)
    return pd.DataFrame(dict(split=split, model=matrix.columns, delta=delta.mean().values, low=low, high=high))


def segments(valid, matrix, split):
    """在同一验证人群按格式、历史、地区和极端价格分组, 查看分组表现."""
    history = pd.cut(valid.history_ad_count, [-1, 0, 10, np.inf], labels=['0', '1-10', '11+'])
    sections = dict(history=history, format=valid.ad_format, country=valid.country,
                    truncated=valid.history_truncated, tail=valid.target_ecpm.gt(1000),
                    price=pd.cut(valid.target_ecpm, [-1, 1, 5, 20, 100, np.inf]))
    errors = matrix.sub(valid.target_ecpm, axis=0)
    rows = []
    for key, series in sections.items():
        for value, part in valid.groupby(series, observed=True):
            subset = errors.loc[part.index]
            rows.append(dict(split=split, segment=key, bucket=str(value), n=len(part),
                             users=part.user_key.nunique(), mean=part.target_ecpm.mean(),
                             **subset.abs().mean().to_dict()))
    return rows


def charts(folder, scores, summary):
    """绘制验证误差和独立删除变化, 写入报告子目录."""
    plt.rcParams['font.sans-serif'] = ['Microsoft YaHei', 'SimHei', 'DejaVu Sans']
    plt.rcParams['axes.unicode_minus'] = False
    charts_path = folder / 'Charts'
    charts_path.mkdir(exist_ok=True)
    colors = ['#147d77', '#cd712a']
    for name, table, title in [
        ('validation', scores[~scores.model.str.startswith('drop_')].pivot(index='model', columns='split', values='mae'),
         '验证集 MAE（美元 / 千次展示，越低越好）'),
        ('removal', summary[['时间', '安装']], '删除该特征后的 MAE 变化（正值表示误差增大）'),
    ]:
        axis = table.sort_values('时间', ascending=False).plot.barh(color=colors, figsize=(9, 7), width=.78)
        axis.set_title(title, pad=15)
        axis.set_ylabel('')
        axis.axvline(0, color='#465368', lw=.7)
        axis.grid(axis='x', alpha=.2)
        plt.tight_layout()
        plt.savefig(charts_path / f'{name}.png', dpi=150)
        plt.close()


def summarize(frame, folder):
    """核验预测行归属并汇总两轮对照, 返回评分、逐项变化和分层结果."""
    scores = pd.read_csv(folder / 'ablation.csv')
    weights = pd.read_csv(folder / 'importance.csv')
    quality = pd.read_csv(folder / 'quality.csv').set_index('feature')
    intervals, parts = [], []
    for key, mask in splits(frame):
        matrix = pd.read_parquet(folder / f'predictions_{key}.parquet')
        valid = frame.loc[matrix.index]
        if not mask.loc[matrix.index].all() or not matrix.index.is_unique:
            raise ValueError('验证样本与切分不符.')
        np.testing.assert_allclose((matrix.A - valid.target_ecpm).abs().mean(),
                                   scores.loc[(scores.split == key) & (scores.model == 'A'), 'mae'].item())
        intervals.append(compare(valid, matrix, key))
        parts.extend(segments(valid, matrix, key))
    scores = scores.merge(pd.concat(intervals), on=['split', 'model'], validate='one_to_one')
    scores.to_csv(folder / 'comparison.csv', index=False)
    detail = pd.DataFrame(parts)
    detail.to_csv(folder / 'segments.csv', index=False)
    drops = scores[scores.model.str.startswith('drop_')].copy()
    drops['feature'] = drops.model.str[5:]
    summary = quality.join(drops.pivot(index='feature', columns='split', values='delta'))
    summary = summary.join(weights.groupby('feature')[['gain', 'permutation', 'shap']].mean())
    charts(folder, scores, summary)
    return scores, summary, detail


def write_report(frame, folder, scores, summary, detail):
    """将本批结果与业务筛选建议分开, 保留逐项删除的实际误差变化."""
    labels = {'A': '全部 19 项', 'B': '固定 5 项', 'C': '广告格式与广告历史 11 项',
              'D': '固定与广告历史 15 项', 'E': '去品牌、系统、语言', 'F': '去最近三次单价',
              'G': '去均价和标准差', 'H': '国家、格式、安装天数、最近价及其余 7 项历史'}
    lines = [f'# {folder.parent.name} · 下一次同格式展示 eCPM', '',
             f'Android 共 {len(frame):,} 次展示，{frame.user_key.nunique():,} 个安装。'
             f'无同格式价格历史 {frame.history_ad_count.eq(0).sum():,} 条，历史可能截断 {frame.history_truncated.sum():,} 条。',
             '', '## 哪种方法更准', '',
             '误差单位为美元/千次展示。MAE 衡量平均绝对偏差，RMSE 对大误差更敏感。总额偏差为预测和除以实际和减一。', '']
    extra = pd.read_csv(folder / 'sensitivity.csv')
    for key, part in scores.groupby('split', sort=False):
        base = part[~part.model.str.startswith('drop_')].sort_values('mae')
        best = base.iloc[0]
        lines.extend([f'### {key}验证 · {best.n:,} 条', '',
                      f'主实验 MAE 最低为 `{best.model}`，RMSE 最低为 `{base.loc[base.rmse.idxmin(), "model"]}`。', '',
                      '|方案|MAE|RMSE|R²|秩相关|总额偏差|相对 A 的 MAE 差 95% 区间|',
                      '|---|---:|---:|---:|---:|---:|---:|'])
        for row in base.itertuples():
            name = row.model + ' ' + labels.get(row.model, '')
            lines.append(f'|{name}|{row.mae:.3f}|{row.rmse:.3f}|{row.r2:.3f}|{row.rho:.3f}|{row.bias:+.1%}|[{row.low:+.3f}, {row.high:+.3f}]|')
        lines.extend(['', '|分组|样本|上次价|近 3 次均价|国家与格式|A|C|', '|---|---:|---:|---:|---:|---:|---:|'])
        subset = detail[detail.split == key]
        for row in subset[subset.segment.isin(['history', 'format', 'tail'])].itertuples():
            label = {'history': '历史次数 ', 'format': '', 'tail': '价格超过 1000 ' if row.bucket == 'True' else '价格不超过 1000 '}[row.segment]
            lines.append(f'|{label}{row.bucket if row.segment != "tail" else ""}|{row.n}|{row.ecpm_lag_1:.3f}|{row.ecpm_mean_3:.3f}|{row.地区格式:.3f}|{row.A:.3f}|{row.C:.3f}|')
        lines.append('')
        for variant in ['A', 'C']:
            runs = extra[(extra.split == key) & (extra.model == variant)]
            values = [base.loc[base.model == variant, 'mae'].item(), *runs.loc[~runs.log, 'mae']]
            log = runs[runs.log].iloc[0]
            lines.append(f'- {variant} 三个种子 MAE 为 {min(values):.3f} 至 {max(values):.3f}。改用 log1p 标签后 MAE {log.mae:.3f}，总额偏差 {log.bias:+.1%}。')
        lines.append('')
    ranks = pd.read_csv(folder / 'correlation.csv', index_col=0)
    categories = pd.read_csv(folder / 'categories.csv')
    related = categories.loc[categories.cramer_v.idxmax()]
    lines.extend(['![各方案验证误差](Charts/validation.png)', '', '## 相关性与独立价值', '',
                  f'- 上次价、近 3 次均价、近 10 次均价与目标的 Spearman 相关系数分别为 {ranks.at["ecpm_lag_1", "target"]:.3f}、{ranks.at["ecpm_mean_3", "target"]:.3f}、{ranks.at["ecpm_mean_10", "target"]:.3f}。',
                  f'- 两个均价之间的相关系数为 {ranks.at["ecpm_mean_3", "ecpm_mean_10"]:.3f}。类别中关联最强的是 {related.left} 与 {related.right}，Cramér’s V 为 {related.cramer_v:.3f}。高度重叠时，单列删除可能由其他列补偿。',
                  '- 数值相关只用有效配对。互信息估计用 -1 标记缺失的非负数值，类别按离散变量处理。相关性描述全日样本，不能解释因果。', ''])
    # 同日重新抽取会更换匿名盐, 首批人工判断只绑定原文件.
    with (ROOT / 'Data/Samples' / folder.parent.name / 'samples.parquet').open('rb') as source:
        reviewed = hashlib.file_digest(source, 'sha256').hexdigest() == 'd0e98a2dce172aef94df02f4a6083d05dbd5cc52f5bb1aba5d25c3c912674979'
    if reviewed:
        lines.extend(['**本批建议** 先用上次同格式价格作为多日复验基线，无历史时回退到国家与格式均价。保留近 3 次均价对照，尤其关注大误差。', '',
                      '- C 在两个验证集、三个种子下的 MAE 均低于 A，但没有超过上次价。暂不要求游戏为这版模型新增四个游戏输入。保留原始数据供后续复验。',
                      '- 只有上次价在两组逐项删除中都显著增加误差（未校正多重比较）。品牌、系统和今日游玩时长在安装隔离下有帮助，时间验证中没有复现。',
                      '- 安装验证中去掉 20 条超过 1000 的标签后，上次价 MAE 仍低于 C。美国子集里 C 在时间验证领先，却在安装验证落后，单日结论不足以调整地区策略。', ''])
    lines.extend(['## SHAP 示例', '', '按时间验证子样本的预测分位各取一例。贡献以模型基准值为起点，仅列绝对值最大的三项。', ''])
    for _, example in pd.read_csv(folder / 'examples_时间.csv').iterrows():
        contributions = example[ALL]
        top = contributions.abs().nlargest(3).index
        desc = '、'.join(f'{name} {contributions[name]:+.2f}' for name in top)
        lines.append(f'- P{100 * example["quantile"]:.0f} 基准 {example.base:.2f}，预测 {example.predicted:.2f}，实际 {example.actual:.2f}。{desc}。')
    lines.extend(['', '## 特征筛选', '',
                  '两列删除变化以完整模型为基准，正值表示删后误差增加。置换列是打乱单列后的 MAE 增量，SHAP 列是绝对贡献均值，均取两组验证的平均。', '',
                  '|特征|缺失数|时间删除变化|安装删除变化|置换|SHAP|首轮建议|', '|---|---:|---:|---:|---:|---:|---|'])
    # 首批人工判断不自动应用于其他日期.
    advice = ['保留，冷启动回退', '可选，跨组不稳定', '可选', '候选删除，与国家重叠', '保留，区分历史',
              '候选删除', '候选删除', '先对齐会话定义', '可选，跨组不稳定', '保留', '可选', '可选', '保留，平滑基线',
              '保留作对照', '可选', '先对齐预加载时刻', '先对齐运行周期', '先对齐日界', '保留，区分历史量']
    summary['建议'] = pd.Series(dict(zip(ALL, advice))) if reviewed else '另行复核'
    for name, row in summary.iterrows():
        lines.append(f'|{name}|{row.missing}|{row.时间:+.3f}|{row.安装:+.3f}|{row.permutation:+.3f}|{row.shap:.3f}|{row.建议}|')
    lines.extend(['', '![逐项删除变化](Charts/removal.png)', '', '## 如何复核', '',
                  '- 时间验证保留末约 20% 展示，安装验证独立留出 20% 安装，允许使用其自身过去的历史。安装验证不保证训练数据早于验证日内时刻。',
                  '- 四条基线只引用更早的个人历史或训练侧地区格式均值，缺失逐级回退到格式及全局。',
                  '- CatBoost 使用原始标签、RMSE、120 轮、深度 6、学习率 0.07，预测下限为零。解释每组抽取 6000 行，置换三次。区间按安装重采样 1000 次，仅衡量验证样本波动。',
                  '- [数值秩相关](correlation.csv) · [类别关联](categories.csv) · [质量及互信息](quality.csv) · [分组 MAE](segments.csv) · [逐项对照及校准](comparison.csv) · [重要性](importance.csv)',
                  '- 单日展示前快照晚于实际预加载。GA 会话与 SDK 运行期、属性日与 UTC 日有差异。仅评估条件展示价格，无法证明提高底价会增加收入。'])
    (folder / 'feature_analysis.md').write_text('\n'.join(lines) + '\n', encoding='utf8')


if __name__ == '__main__':
    parser = argparse.ArgumentParser()
    parser.add_argument('--day', default='20261214')
    data, output = load(parser.parse_args().day)
    results, features, breakdown = summarize(data, output)
    write_report(data, output, results, features, breakdown)
    features.to_csv(output / 'feature_summary.csv')
