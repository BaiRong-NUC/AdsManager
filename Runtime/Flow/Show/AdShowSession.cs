using System;
using LSFramework.Ads.Decision.Data;
using LSFramework.Ads.Inventory;
using LSFramework.Ads.Flow.Preload;
using LSFramework.Ads.Tracking;
using LSFramework.Ads.Utils.Logging;
using LSFramework.Ads.Platform.Contracts;

namespace LSFramework.Ads.Flow.Show
{
    /// <summary>区分正常换轮和需要恢复当前库存的两类失败.</summary>
    internal enum AdShowEndReason
    {
        Closed, // 平台报告正常关闭.
        DisplayFailed, // 平台回调报告展示失败.
        ShowException // 调用平台展示接口时抛出异常.
    }

    /// <summary>一次平台展示的参数和回调入口. 每次展示创建新实例, 即使两次使用同一个 Ad Unit.</summary>
    public sealed class AdShowSession
    {
        private readonly AdUnitInventory _unit; // 本次展示实际占用的库存.
        private readonly AdPreloadFlow _preload; // 会话结束后接收结果的备货流程.
        private Action _onReward; // 尚未交付的奖励回调.
        private Action _onClose; // 本次请求结束时通知调用方的回调.
        internal bool WasDisplayed { get; private set; } // 确认展示后即使结束时报告失败, 仍允许匹配迟到收益.
        private bool _revenueReceived; // 首笔有效收益到达后即锁定, 防止重复回调替换零值或重入计收.
        private bool _rewarded; // 即使没有业务回调也只记录一次奖励.
        private readonly AdShowOpportunity _opportunity; // 本次请求的关联快照, 允许关闭后回传收益.
        private readonly AdTier? _selected; // 请求展示时的目标档位.
        private readonly AdTier _actual; // 实际占用的档位, 可能为兜底基准.

        public AdFormat Format => this._unit.Format;
        public string AdUnitId => this._unit.AdUnitId;
        public string Placement { get; } // 本次请求的业务版位.
        internal bool IsFinished { get; private set; } // 是否已处理首次结束事件.

        /// <summary>在调用平台之前绑定本次占用的单元、业务版位和奖励处理.</summary>
        /// <param name="unit">本次实际选中并已占用的单元.</param>
        /// <param name="placement">触发本次展示的业务版位.</param>
        /// <param name="onReward">激励广告收到奖励后执行一次的业务操作, 可为空.</param>
        /// <param name="onClose">取得库存的会话结束时执行的业务操作, 可为空.</param>
        /// <param name="preload">本格式的备货流程.</param>
        /// <param name="selected">本次占用前已采用的目标, 首轮推理中为 null.</param>
        /// <param name="actual">实际占用的梯度或基准.</param>
        /// <param name="opportunity">业务请求时固定的展示机会.</param>
        internal AdShowSession(AdUnitInventory unit, string placement, Action onReward, Action onClose,
            AdPreloadFlow preload, AdTier? selected, AdTier actual, AdShowOpportunity opportunity)
        {
            // 后续回调始终使用本次绑定的数据, 包括在 Show 内同步到达的回调.
            this._unit = unit;
            this._preload = preload;
            this._selected = selected;
            this._opportunity = opportunity;
            this._actual = actual;
            Placement = placement;
            this._onReward = onReward;
            this._onClose = onClose;
        }

        /// <summary>在取得全屏权后、平台可能同步回调前绑定实际库存.</summary>
        internal void RecordSubmission() => this._opportunity?.Submit(this._unit.LoadContext, AdUnitId, this._actual);

        /// <summary>记录本次实际展示的单元, 与游戏收到奖励的时间独立.</summary>
        public void OnDisplayed()
        {
            if (IsFinished || WasDisplayed)
            {
                return;
            }
            // 先锁定展示, 防止确认事件的接收器重入或重复回调导致二次结算.
            WasDisplayed = true;
            this._opportunity?.Display();
            AdsLog.Info($"展示反馈, format={Format}, target={this._selected}, tier={this._actual}, id={AdUnitId}, placement={Placement}.");
        }

        /// <summary>只在本次展示确认后、结束前记录点击. 重复点击分别计次, 关闭后不再接收.</summary>
        public void OnAdClicked()
        {
            if (WasDisplayed && !IsFinished)
                this._opportunity?.Click();
        }

        /// <summary>锁定原会话的首笔有效收益, 仅在平台已确认展示时结算, 允许确认后迟到.</summary>
        /// <param name="usd">平台回报的单次美元收入.</param>
        /// <param name="network">胜出渠道.</param>
        /// <param name="precision">平台收入精度.</param>
        public void OnRevenuePaid(double usd, string network, string precision)
        {
            // 未确认就结束的会话不会再获得展示确认. 非法金额不能消耗后续有效回调的机会.
            if (this._revenueReceived || (IsFinished && !WasDisplayed) || !(usd >= 0 && usd <= double.MaxValue))
            {
                return;
            }

            // 先去重再交给原机会, 由它保留回调时间并等待展示确认.
            this._revenueReceived = true;
            this._opportunity?.Pay(usd, network, precision);
            AdsLog.Info($"收到收益回调, format={Format}, target={this._selected}, tier={this._actual}, id={AdUnitId}, placement={Placement}, USD={usd}, eCPM={usd * 1000}, network={network}, precision={precision}.");
        }

        /// <summary>平台确认本次激励达成后交付一次奖励, 继续持有全屏展示权直到关闭或失败.</summary>
        public void OnRewardReceived()
        {
            // 只向仍在进行的激励广告会话交付奖励事件.
            if (IsFinished || this._rewarded || Format != AdFormat.REWARDED)
            {
                return;
            }

            // 先取走回调, 即使调用方处理期间再次收到奖励事件也只执行一次.
            var reward = this._onReward;
            this._onReward = null;
            this._rewarded = true;
            this._opportunity?.Reward();
            try
            {
                reward?.Invoke();
            }
            catch (Exception exception)
            {
                // 记录调用方的回调异常, 会话继续等待平台报告关闭或展示失败.
                AdsLog.Error($"奖励处理异常, format={Format}, adUnitId={AdUnitId}, placement={Placement}. {exception}");
            }
        }

        /// <summary>平台首次报告关闭时释放展示占用, 再尝试预加载同格式的下一条广告.</summary>
        public void OnAdClosed()
        {
            // 在通知游戏之前采用下一轮目标, 使回调中重入的预加载也遵守最新决策.
            Finish(AdShowEndReason.Closed);
        }

        /// <summary>接收平台提供的通用错误信息, 仅首次失败触发恢复.</summary>
        /// <param name="errorCode">平台错误码, 未提供时为空.</param>
        /// <param name="errorMessage">平台错误说明, 未提供时为空.</param>
        /// <param name="info">平台展示失败时提供的渠道与估值.</param>
        public void OnAdDisplayFailed(int? errorCode = null, string errorMessage = null, AdPlatformInfo info = default)
        {
            if (IsFinished)
                return;

            // 在业务回调可能开始另一场展示前记录原请求的上下文.
            var reason = AdLifecycleEvents.SafeReason(errorMessage, nameof(AdShowEndReason.DisplayFailed));
            AdsLog.Warn($"平台展示失败, format={Format}, adUnitId={AdUnitId}, placement={Placement}, " +
                $"target={this._selected}, actual={this._actual}, code={errorCode}, message={reason}.");
            Finish(AdShowEndReason.DisplayFailed, errorCode, reason, info);
        }

        /// <summary>在关闭、展示失败或平台调用抛错时结束会话, 释放全屏展示权供后续请求使用.</summary>
        /// <param name="reason">正常关闭推进决策, 展示失败或调用异常只恢复实际单元.</param>
        /// <param name="errorCode">平台失败码, 关闭或同步异常时为空.</param>
        /// <param name="message">可安全采集的失败短语.</param>
        /// <param name="info">平台给出的广告信息.</param>
        internal void Finish(AdShowEndReason reason, int? errorCode = null, string message = null, AdPlatformInfo info = default)
        {
            // 同一终态可被多次报告, 只允许原会话首次结束时修改库存.
            if (IsFinished)
            {
                return;
            }

            // 在同一调度线程上释放库存和全屏展示权, 清除尚未交付的奖励回调.
            this._unit.ReleaseAfterShow();
            IsFinished = true;
            this._onReward = null;
            // 先取走关闭回调, 避免补货期间重复收到结束事件.
            var close = this._onClose;
            this._onClose = null;
            this._opportunity?.End(reason == AdShowEndReason.Closed ? null : message ?? reason.ToString(), errorCode, info);
            this._preload.EndShow(this._unit, this._actual, reason == AdShowEndReason.Closed,
                WasDisplayed ? this._opportunity?.ShowId : null);

            // 不等待加载完成, 允许调用方在关闭回调中发起独立请求.
            NotifyClosed(close, Placement);
        }

        /// <summary>通知调用方本次展示请求已结束, 捕获回调异常以便后续流程继续执行.</summary>
        /// <param name="close">请求被拦截或会话结束时的业务回调.</param>
        /// <param name="placement">触发本次请求的业务版位.</param>
        internal static void NotifyClosed(Action close, string placement)
        {
            try
            {
                // close回调,通知业务层展示已结束
                close?.Invoke();
            }
            catch (Exception exception)
            {
                AdsLog.Error($"展示结束回调异常, placement={placement}. {exception}");
            }
        }
    }
}
