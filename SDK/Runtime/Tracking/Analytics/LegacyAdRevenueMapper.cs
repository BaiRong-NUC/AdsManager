using System;
using System.Collections.Generic;
using LSFramework.Ads.Tracking.Firebase;
using LSFramework.Ads.Utils.Logging;

namespace LSFramework.Ads.Tracking.Analytics
{
    /// <summary>从同一笔已归属实收派生原有 Taichi 与 Adjust 输出, 标准 ad_impression 仍由 FirebaseEventSink 唯一发送.</summary>
    internal sealed class LegacyAdRevenueMapper
    {
        private readonly UnityFirebaseReporter _firebase; // 与标准点位共用就绪条件和发送出口.
        private readonly Action<string, string, string, double> _adjust; // 由运行时绑定的归因收入出口.
        private readonly AdRevenueAccumulator _accumulator; // 全屏与 Banner 共用的余额.

        /// <summary>绑定平台无关的发送方法, 统一处理全屏与 Banner.</summary>
        /// <param name="firebase">当前运行的 Analytics 出口.</param>
        /// <param name="adjust">归因收入出口, 内部动态判断归因平台就绪状态.</param>
        /// <param name="accumulator">以旧版存档恢复的累计器.</param>
        internal LegacyAdRevenueMapper(UnityFirebaseReporter firebase, Action<string, string, string, double> adjust,
            AdRevenueAccumulator accumulator)
        {
            this._firebase = firebase;
            this._adjust = adjust;
            this._accumulator = accumulator;
        }

        /// <summary>仅接受标准点位映射中已经校验的收入. 只读取当前展示冻结的字段.</summary>
        /// <param name="row">同笔标准收入的标量参数, 不含厂商响应.</param>
        internal void Track(IReadOnlyDictionary<string, object> row)
        {
            if (!row.TryGetValue("value", out var raw) || !(raw is double usd) || !(usd >= 0 && usd <= double.MaxValue))
                return;

            // 归因与 Firebase 各自就绪. 单个出口异常或未就绪不应阻止另一端的有效收入.
            if (usd > 0 && row.TryGetValue("ad_unit_name", out var unit))
            {
                row.TryGetValue("ad_source", out var network);
                row.TryGetValue("placement", out var placement);
                try
                {
                    this._adjust((string)unit, network as string, placement as string, usd);
                }
                catch (Exception exception)
                {
                    AdsLog.Warn($"归因收入投递失败, id={unit}, 继续投递 Taichi. {exception}");
                }
            }

            // 沿用游戏原有 Taichi 参数白名单. 广告平台字段过去使用格式值, 标准点位保留 AppLovin.
            var legacy = new Dictionary<string, object> { ["ad_platform"] = row["ad_format"] };
            foreach (var key in LegacyFields)
            {
                if (row.TryGetValue(key, out var value))
                    legacy.Add(key, value);
            }
            if (!this._firebase.TryLogEvent("Ad_Impression_Revenue", legacy))
                return;

            // 只累计本次实际受理的金额, 被就绪条件丢弃的收入不得进入以后的阈值事件.
            var total = this._accumulator.Add(usd);
            if (!total.HasValue)
                return;
            this._firebase.LogEvent("Total_Ads_Revenue_001", new Dictionary<string, object>
            {
                ["value"] = total.Value,
                ["currency"] = "USD"
            });
        }

        private static readonly string[] LegacyFields =
        {
            "ad_source", "ad_format", "ad_unit_name", "value", "currency",
            "unit_id", "level_id", "reward_type", "placement"
        }; // 原有收入事件的字段集合, 排除新决策和库存关联键.
    }
}
