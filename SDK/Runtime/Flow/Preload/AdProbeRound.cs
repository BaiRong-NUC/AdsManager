using System;
using LSFramework.Ads.Decision.Features;
using LSFramework.Ads.Decision.Configuration;
using LSFramework.Ads.Decision.Data;
using LSFramework.Ads.Decision.Probing;
using LSFramework.Ads.Utils.Logging;
using LSFramework.Ads.Utils.Scheduling;

namespace LSFramework.Ads.Flow.Preload
{
    /// <summary>一次已选中上探的生命周期. 候选可以未发出, 已发出后只允许绑定首个有效展示机会.</summary>
    internal sealed class AdProbeRound
    {
        private readonly AdUnitConfig _units; // 本轮单元表和动态底价确认.
        private readonly AdDecisionOrigin _origin; // 本轮固定的决策与国家.
        private readonly string _previousShow; // 触发本轮的最后一笔确认展示.
        private readonly IAdProbeLedger _ledger; // 本格式发单和结束的登记入口.
        private readonly IScheduler _scheduler; // 在 Unity 主线程恢复已到期的需求.
        private readonly Action<AdProbeRound> _expire; // 只结束仍然属于当前轮次的需求.
        private IDisposable _timer; // 从取得加载权开始计算的一次性到期任务.
        private long? _started; // 实际发单的 UTC 毫秒, 尚未取得加载权时为空.
        private bool _bound; // 机会绑定后允许原会话跨过有效期继续结算.
        private bool _ended; // 退出、过期或机会结束后拒绝重复操作.

        internal bool Started => this._started.HasValue; // 加载抛错也属于一次已发出的上探.
        internal bool CanBind => Started && !this._bound && !this._ended; // 同步回调也只能取得一次上探机会.

        /// <summary>将选定目标与触发它的展示及所属格式关联.</summary>
        /// <param name="units">原格式的单元表.</param>
        /// <param name="origin">正式选档的不可变来源.</param>
        /// <param name="previousShow">上一个正常关闭的展示标识.</param>
        /// <param name="ledger">按安装持久化的频控入口.</param>
        /// <param name="scheduler">可选延迟调度器.</param>
        /// <param name="expire">有效期结束后恢复常规需求的回调.</param>
        internal AdProbeRound(AdUnitConfig units, AdDecisionOrigin origin, string previousShow, IAdProbeLedger ledger,
            IScheduler scheduler, Action<AdProbeRound> expire)
        {
            this._units = units;
            this._origin = origin;
            this._previousShow = previousShow;
            this._ledger = ledger;
            this._scheduler = scheduler;
            this._expire = expire;
        }

        /// <summary>仅由已取到加载权的首次梯度请求调用, 平台同步返回前先保存发单时间.</summary>
        /// <param name="now">本次真实请求的 UTC 毫秒.</param>
        /// <returns>允许向平台发出唯一一次高档请求时为真, 后续原常规档沿用本次额度.</returns>
        internal bool Commit(long now)
        {
            if (this._ended || this._bound || Started || !this._ledger.TryStart(this._units.Format, this._origin.Id, this._previousShow, now))
                return false;
            this._started = now;

            // 无调度器的宿主在进入备货、前台或展示时重新检查时钟.
            if (this._scheduler != null)
            {
                try
                {
                    this._timer = this._scheduler.Schedule(TimeSpan.FromMilliseconds(AdProbeHistory.WindowMs), OnTimeout);
                }
                catch (Exception exception)
                {
                    AdsLog.Warn($"上探到期调度失败, decisionId={this._origin.Id}, 改由业务入口复核. {exception}");
                }
            }
            return true;
        }

        /// <summary>调度器超时只回收还未被首个机会绑定的上探需求.</summary>
        private void OnTimeout()
        {
            this._timer = null;
            if (!this._ended && !this._bound)
                this._expire(this);
        }

        /// <summary>检查窗口及本轮配置是否继续生效, 保留已提交会话的原始归属.</summary>
        /// <param name="now">进入当前业务入口的 UTC 毫秒.</param>
        /// <returns>需要停止时返回结束原因, 否则为空.</returns>
        internal string InvalidReason(long now)
        {
            if (this._bound || this._ended)
                return null;
            if (this._started is { } start && !AdProbePolicy.InWindow(start, now))
                return "Expired";
            return this._units.CanProbe(this._origin.Country) ? null : "Disabled";
        }

        /// <summary>通过全屏互斥后即绑定本次机会, 即使最终无库存也消耗本轮首次机会.</summary>
        internal void Bind()
        {
            this._bound = true;
            this._timer?.Dispose();
            this._timer = null;
        }

        /// <summary>结束当前动作, 已真实发单时记录普通展示重新积累的起点.</summary>
        /// <param name="result">首个机会结果或未消费的结束原因.</param>
        internal void Finish(string result)
        {
            if (this._ended)
                return;
            this._ended = true;
            this._timer?.Dispose();
            this._timer = null;
            if (Started)
                this._ledger.Finish(this._units.Format, this._origin.Id, result);
        }
    }
}
