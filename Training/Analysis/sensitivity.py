"""单独检查极端标签和随机种子对主要对比的影响."""
import argparse

import numpy as np
import pandas as pd
from catboost import CatBoostRegressor

from run import FIXED, SEED, groups, load, metrics, splits


def check(frame, folder):
    """对 A/C 重复种子并比较对数标签. 验证时统一还原到美元 eCPM."""
    rows = []
    for split, mask in splits(frame):
        train, valid = frame[~mask], frame[mask]
        for key in ['A', 'C']:
            columns = groups()[key]
            for seed, use_log in [(SEED + 1, False), (SEED + 2, False), (SEED, True)]:
                # 对数实验只用于检查右偏影响, 不校正指数反变换偏差.
                label = np.log1p(train.target_ecpm) if use_log else train.target_ecpm
                model = CatBoostRegressor(iterations=120, depth=6, learning_rate=.07, loss_function='RMSE',
                                          random_seed=seed, verbose=False, allow_writing_files=False, thread_count=8)
                model.fit(train[columns], label, cat_features=[name for name in columns if name in FIXED])
                pred = pd.Series(model.predict(valid[columns]), index=valid.index).clip(lower=0)
                if use_log:
                    pred = np.expm1(pred)
                rows.append(dict(split=split, model=key, seed=seed, log=use_log, **metrics(valid.target_ecpm, pred)))
                print(split, key, seed, rows[-1]['mae'], flush=True)
    pd.DataFrame(rows).to_csv(folder / 'sensitivity.csv', index=False)


if __name__ == '__main__':
    parser = argparse.ArgumentParser()
    parser.add_argument('--day', default='20261214')
    check(*load(parser.parse_args().day))
