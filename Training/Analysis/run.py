"""离线比较特征组合. 仅在本地写入评估结果, 不发布模型."""
import argparse
import hashlib
from pathlib import Path

import numpy as np
import pandas as pd
import yaml
from catboost import CatBoostRegressor, Pool
from scipy.stats import spearmanr

ROOT = Path(__file__).resolve().parents[1]
CONFIG = yaml.safe_load((ROOT / 'Config/features.yaml').read_text(encoding='utf8'))
FIXED, GAME, ADS = (CONFIG[key] for key in ('fixed', 'game', 'ads'))
ALL = FIXED + GAME + ADS
SEED = 20261214


def load(day):
    """按日期读取并排序样本, 返回清洗后的数据和报告目录."""
    frame = pd.read_parquet(ROOT / 'Data/Samples' / day / 'samples.parquet')
    frame = frame.sort_values(['event_timestamp', 'sample_id']).reset_index(drop=True)
    if not frame.sample_id.is_unique or not np.isfinite(frame.target_ecpm).all() or frame.target_ecpm.min() < 0:
        raise ValueError('请先检查样本标识和标签.')
    for name in FIXED:
        values = frame[name].fillna('').str.strip()
        frame[name] = values.mask(values.str.lower().isin(['', '(not set)', 'unknown', '(none)']), '缺失').astype(object)
    folder = ROOT / 'Reports' / day / 'Features'
    folder.mkdir(parents=True, exist_ok=True)
    return frame, folder


def splits(frame):
    """返回时间和安装隔离的验证掩码. 同一微秒不跨时间边界."""
    yield '时间', frame.event_timestamp >= frame.event_timestamp.iloc[len(frame) * 4 // 5]
    # 随机盐每批不同, 仅对当前样本文件复现.
    users = np.random.default_rng(SEED).permutation(frame.user_key.unique())
    yield '安装', frame.user_key.isin(users[:len(users) // 5])


def groups():
    """返回预设组合及逐项删除的特征列表. H 保留价格趋势和不同时间尺度的频次."""
    sets = {'A': ALL, 'B': FIXED, 'C': ['ad_format'] + ADS, 'D': FIXED + ADS,
            'E': ['country', 'ad_format'] + GAME + ADS, 'F': FIXED + GAME + ADS[3:],
            'G': FIXED + GAME + ADS[:3] + ADS[6:],
            'H': ['country', 'ad_format', 'install_days'] + [ADS[0]] + ADS[3:]}
    for name in ALL:
        sets['drop_' + name] = [field for field in ALL if field != name]
    return sets


def baselines(frame, mask):
    """按训练侧更早时间的累计均价构造四个基线, 未见地区回退到格式和全局."""
    past = frame.loc[~mask]
    valid = frame.loc[mask]
    price = pd.Series(np.nan, index=valid.index)
    for keys in ([], ['ad_format'], ['country', 'ad_format']):
        times = keys + ['event_timestamp']
        totals = past.groupby(times).target_ecpm.agg(['sum', 'count']).reset_index()
        cumulative = (totals.groupby(keys) if keys else totals)[['sum', 'count']].cumsum()
        totals['avg'] = cumulative['sum'] / cumulative['count']
        for key in keys:
            totals[key] = totals[key].astype(valid[key].dtype)
        earlier = pd.merge_asof(valid[times], totals.sort_values('event_timestamp'),
                                on='event_timestamp', by=keys or None, allow_exact_matches=False)
        price = earlier.avg.set_axis(valid.index).fillna(price)
    yield '地区格式', price
    for name in ('ecpm_lag_1', 'ecpm_mean_3', 'ecpm_mean_10'):
        yield name, valid[name].fillna(price)


def metrics(target, pred):
    """根据实际价和预测价返回误差、排序、总额偏差及等频十组校准误差."""
    error = pred - target
    bins = pd.qcut(pred, 10, duplicates='drop')
    return dict(n=len(target), mae=error.abs().mean(), rmse=np.sqrt((error**2).mean()),
                r2=1 - (error**2).sum() / ((target - target.mean())**2).sum(),
                rho=spearmanr(pred, target).statistic, bias=error.sum()/target.sum(),
                calibration=error.groupby(bins, observed=True).sum().abs().sum()/len(error))


def importance(model, valid, folder, split):
    """对固定验证子样本计算三次置换误差及逐行 SHAP, 输出贡献和匿名示例."""
    sample = valid.sample(min(6000, len(valid)), random_state=SEED)
    features = sample[ALL].copy()
    prediction = model.predict(features)
    truth = sample.target_ecpm.to_numpy()
    loss = np.abs(prediction - truth).mean()
    shap = model.get_feature_importance(Pool(features, cat_features=FIXED), type='ShapValues')
    np.testing.assert_allclose(shap.sum(axis=1), prediction, atol=1e-6)
    rng = np.random.default_rng(SEED)
    rows = []
    for index, name in enumerate(ALL):
        increases = []
        for _ in range(3):
            features[name] = rng.permutation(sample[name].values)
            increases.append(np.abs(model.predict(features) - truth).mean() - loss)
        features[name] = sample[name]
        rows.append(dict(split=split, feature=name, gain=model.feature_importances_[index],
                         permutation=np.mean(increases), shap=np.abs(shap[:, index]).mean()))
    # 以预测价分位选例, 展示推高或压低预测的贡献.
    examples = []
    for quantile in (.1, .5, .95):
        pos = np.argmin(abs(prediction - np.quantile(prediction, quantile)))
        examples.append(dict(quantile=quantile, predicted=prediction[pos], actual=truth[pos],
                             base=shap[pos, -1], **dict(zip(ALL, shap[pos, :-1]))))
    pd.DataFrame(examples).to_csv(folder / f'examples_{split}.csv', index=False)
    return rows


def experiment(frame, folder, monthly=False, device='CPU'):
    """按两种切分重复同预算训练, 返回验证预测矩阵并保存指标."""
    scores, weights = [], []
    if monthly:
        # 不跨样本批次、特征契约和计算设备复用中间结果.
        identity = hashlib.sha256(frame.sample_id.to_numpy(dtype='S64').tobytes()).hexdigest()
        cache = folder / 'Cache' / (device + '_' + identity + '_' + hashlib.sha256(str(ALL).encode()).hexdigest()[:8])
        cache.mkdir(exist_ok=True, parents=True)
    for split, mask in splits(frame):
        train, valid = frame[~mask], frame[mask]
        print(split, len(train), len(valid), flush=True)
        preds = dict(baselines(frame, mask))
        plans = groups()
        if monthly:
            # 先比较整组输入, 再检查长尾目标变换. 不用验证集调参.
            plans = {key: plans[key] for key in 'CADBHEFG'}
            plans.update(log_A=plans['A'], log_C=plans['C'])
        for key, columns in plans.items():
            if monthly and (cache / f'{split}_{key}.parquet').exists():
                preds[key] = pd.read_parquet(cache / f'{split}_{key}.parquet')[key]
                continue
            use_log = key.startswith('log_')
            label = np.log1p(train.target_ecpm) if use_log else train.target_ecpm
            model = CatBoostRegressor(iterations=120, depth=6, learning_rate=.07, loss_function='RMSE',
                                      random_seed=SEED, verbose=False, allow_writing_files=False,
                                      task_type=device, thread_count=12 if monthly else 8)
            model.fit(train[columns], label, cat_features=[col for col in columns if col in FIXED])
            estimates = model.predict(valid[columns]).clip(min=0)
            preds[key] = pd.Series(np.expm1(estimates) if use_log else estimates, index=valid.index)
            print(split, key, round((preds[key] - valid.target_ecpm).abs().mean(), 4), flush=True)
            if key == 'A':
                values = importance(model, valid, folder, split)
                weights.extend(values)
                if monthly:
                    pd.DataFrame(values).to_csv(cache / f'importance_{split}.csv', index=False)
            if monthly:
                preds[key].to_frame(key).to_parquet(cache / f'{split}_{key}.parquet')
        # 所有方法在相同可评价行上比较, 排除训练侧尚无任何历史的极少数行.
        matrix = pd.DataFrame(preds).dropna()
        matrix.to_parquet(folder / f'predictions_{split}.parquet')
        for key in matrix:
            scores.append(dict(split=split, model=key, **metrics(frame.target_ecpm.loc[matrix.index], matrix[key])))
        pd.DataFrame(scores).to_csv(folder / 'ablation.csv', index=False)
        if monthly:
            pd.concat([pd.read_csv(path) for path in cache.glob('importance_*.csv')]).to_csv(folder / 'importance.csv', index=False)
        else:
            pd.DataFrame(weights).to_csv(folder / 'importance.csv', index=False)


if __name__ == '__main__':
    parser = argparse.ArgumentParser()
    parser.add_argument('--day', default='20261214')
    parser.add_argument('--device', choices=['CPU', 'GPU'], default='CPU')
    args = parser.parse_args()
    data, output = load(args.day)
    experiment(data, output, '-' in args.day, args.device)
