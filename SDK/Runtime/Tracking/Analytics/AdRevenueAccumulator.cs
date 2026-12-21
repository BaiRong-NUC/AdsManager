using System;
using System.Globalization;
using LSFramework.Ads.Storage.KeyValue;
using LSFramework.Ads.Utils.Logging;

namespace LSFramework.Ads.Tracking.Analytics
{
    /// <summary>全屏和 Banner 共用的美元累计器. 旧链路也可使用同一算法兼容原有存档.</summary>
    public sealed class AdRevenueAccumulator
    {
        private readonly IAdKeyValueStore _store; // 只保存尚未提交的余额.
        private readonly string _key; // 当前应用的存档键.
        private readonly double _threshold; // 达到该值后交付全部余额, 不截断超出部分.
        private double _balance; // 尚未进入阈值事件的单次收入总和.

        /// <summary>以游戏原有余额启动, 读取失败时保留本次运行的内存累计能力.</summary>
        /// <param name="store">与宿主原版本共用的键值存储.</param>
        /// <param name="key">原有未结算余额的存档键.</param>
        /// <param name="thresholdUsd">单次合计事件的触发金额, 默认沿用 Ant 的 0.01 USD.</param>
        public AdRevenueAccumulator(IAdKeyValueStore store, string key, double thresholdUsd = 0.01d)
        {
            this._store = store ?? throw new ArgumentNullException(nameof(store));
            if (string.IsNullOrWhiteSpace(key))
                throw new ArgumentException("收入累计键不能为空.", nameof(key));
            if (!(thresholdUsd > 0 && thresholdUsd <= double.MaxValue))
                throw new ArgumentOutOfRangeException(nameof(thresholdUsd));
            this._key = key;
            this._threshold = thresholdUsd;

            // 旧版本 ToString 随系统区域写入小数逗号. 禁止按千位分隔符读取, 避免金额放大.
            try
            {
                var text = this._store.GetString(key, "0");
                if (double.TryParse(text?.Replace(',', '.'), NumberStyles.Float, CultureInfo.InvariantCulture, out var previous)
                    && previous >= 0 && previous < thresholdUsd)
                    this._balance = previous;
                else
                    AdsLog.Warn($"收入余额无效, key={key}, 从零开始累计.");
            }
            catch (Exception exception)
            {
                AdsLog.Warn($"读取收入余额失败, key={key}, 从零开始累计. {exception}");
            }
        }

        /// <summary>在主线程追加一笔已归属实收, 达到阈值时先同步清零再返回待提交金额.</summary>
        /// <param name="usd">单次收入, 零值不增加余额, 非法金额忽略.</param>
        /// <returns>本次阈值事件的美元金额, 未达到阈值时为空.</returns>
        public double? Add(double usd)
        {
            if (!(usd > 0 && usd <= double.MaxValue))
                return null;

            // 把本次完整金额交付给调用方. 下一条回调只从剩余余额继续, 不能重复包含本次收入.
            var total = this._balance + usd;
            var reached = total >= this._threshold;
            this._balance = reached ? 0d : total;
            try
            {
                this._store.SetString(this._key, this._balance.ToString("R", CultureInfo.InvariantCulture));
            }
            catch (Exception exception)
            {
                AdsLog.Warn($"保存收入余额失败, key={this._key}, 本次运行沿用内存余额. {exception}");
            }
            return reached ? total : (double?)null;
        }
    }
}
