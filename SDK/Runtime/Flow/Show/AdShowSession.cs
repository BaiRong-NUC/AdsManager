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
    public sealed class AdShowSession : IAdPresentation
    {
        private readonly AdUnitInventory _unit; // 本次展示实际占用的库存.
        private readonly AdPreloadFlow _preload; // 会话结束后接收结果的备货流程.
        private Action<AdShowResult> _onResult; // 本次请求唯一的业务结果回调, 终态时取走.
        public bool WasDisplayed { get; private set; } // 确认展示后即使结束时报告失败, 仍允许匹配迟到收益.
        private bool _revenueReceived; // 首笔有效收益到达后即锁定, 防止重复回调替换零值或重入计收.
        private bool _rewarded; // 即使没有业务回调也只记录一次奖励.
        private readonly AdShowOpportunity _opportunity; // 本次请求的关联快照, 允许关闭后回传收益.
        private readonly AdTier? _selected; // 请求展示时的目标档位.
        private readonly AdTier _actual; // 实际占用的档位, 可能为兜底基准.

        public AdFormat Format => this._unit.Format;
        public string AdUnitId => this._unit.AdUnitId;
        public string Placement { get; } // 本次请求的业务版位.
        public string LoadedCreative { get; } // 本次实际库存的素材标识, 展示权释放后保持不变.
        public string LoadedNetwork { get; } // 本次实际库存的网络, 缺失时等待展示确认补齐.
        internal bool IsFinished { get; private set; } // 是否已处理首次结束事件.
        public bool IsWaitingForReward { get; private set; } // MAX 已报告关闭, 单帧内仅接收原会话的奖励和收益.

        /// <summary>在调用平台之前绑定本次占用的单元、业务版位和奖励处理.</summary>
        /// <param name="unit">本次实际选中并已占用的单元.</param>
        /// <param name="placement">触发本次展示的业务版位.</param>
        /// <param name="onResult">本次展示结束时通知游戏的最终结果, 可为空.</param>
        /// <param name="preload">本格式的备货流程.</param>
        /// <param name="selected">本次占用前已采用的目标, 首轮推理中为 null.</param>
        /// <param name="actual">实际占用的梯度或基准.</param>
        /// <param name="opportunity">业务请求时固定的展示机会.</param>
        internal AdShowSession(AdUnitInventory unit, string placement, Action<AdShowResult> onResult,
            AdPreloadFlow preload, AdTier? selected, AdTier actual, AdShowOpportunity opportunity)
        {
            // 后续回调始终使用本次绑定的数据, 包括在 Show 内同步到达的回调.
            this._unit = unit;
            this._preload = preload;
            this._selected = selected;
            this._opportunity = opportunity;
            this._actual = actual;
            Placement = placement;
            LoadedCreative = unit.LoadContext?.CreativeIdentifier;
            LoadedNetwork = unit.LoadContext?.Network;
            this._onResult = onResult;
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
            if (WasDisplayed && !IsFinished && !IsWaitingForReward)
                this._opportunity?.Click();
        }

        /// <summary>锁定原会话的首笔有效收益, 仅在平台已确认展示时结算, 允许确认后迟到.</summary>
        /// <param name="usd">平台回报的单次美元收入.</param>
        /// <param name="network">胜出渠道.</param>
        /// <param name="precision">平台收入精度.</param>
        public void OnRevenuePaid(double usd, string network, string precision) =>
            OnRevenuePaid(usd, network, precision, null);

        /// <summary>锁定通过素材核对的原始收入, 并保留提前到账时间.</summary>
        /// <param name="usd">有效单次美元收入.</param>
        /// <param name="network">本次回调的广告网络.</param>
        /// <param name="precision">平台收入精度.</param>
        /// <param name="receivedUtcMs">提前到账的原始时间, 为空时由采集时钟读取.</param>
        public void OnRevenuePaid(double usd, string network, string precision, long? receivedUtcMs)
        {
            // 未确认就结束的会话不会再获得展示确认. 非法金额不能消耗后续有效回调的机会.
            if (this._revenueReceived || (IsFinished && !WasDisplayed) || !(usd >= 0 && usd <= double.MaxValue))
            {
                return;
            }

            // 先去重再交给原机会, 由它保留回调时间并等待展示确认.
            this._revenueReceived = true;
            this._opportunity?.Pay(usd, network, precision, receivedUtcMs);
            AdsLog.Info($"收到收益回调, format={Format}, target={this._selected}, tier={this._actual}, id={AdUnitId}, placement={Placement}, USD={usd}, eCPM={usd * 1000}, network={network}, precision={precision}.");
        }

        /// <summary>锁定首次有效奖励, 等到展示结束再把最终结果交给游戏.</summary>
        public void OnRewardReceived()
        {
            // 只向仍在进行的激励广告会话交付奖励事件.
            if (IsFinished || this._rewarded || Format != AdFormat.REWARDED)
            {
                return;
            }

            // 先标记再采集, 事件接收器同步触发关闭时仍能取得正确结果.
            this._rewarded = true;
            this._opportunity?.Reward();
        }

        /// <summary>已确认展示的激励先收到关闭时, 在真实关闭时刻记账并暂留全屏权.</summary>
        /// <returns>需要由平台在下一帧结束原会话时为 true, 已获奖或未展示时立即结束.</returns>
        public bool TryBeginRewardWait()
        {
            if (Format != AdFormat.REWARDED || !WasDisplayed || this._rewarded || IsFinished || IsWaitingForReward)
                return false;

            // 等待期间只延后业务结算和补货. 点击、展示时长和关闭事件均截止在平台隐藏时.
            IsWaitingForReward = true;
            this._opportunity?.End(null, null, default);
            return true;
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
            // 隐藏已确定正常关闭. 单帧等待期间迟到的失败或同步异常不能改变关闭原因.
            if (IsFinished || (IsWaitingForReward && reason != AdShowEndReason.Closed))
            {
                return;
            }

            // 先锁定最终结果和回调. 平台已经确认的奖励优先, 之后报告失败也不能撤销它.
            var closed = reason == AdShowEndReason.Closed;
            var result = closed && WasDisplayed ? AdShowResult.Dismissed : AdShowResult.Failed;
            if (this._rewarded)
                result = AdShowResult.Rewarded;
            var callback = this._onResult;
            this._onResult = null;

            // 释放库存和全屏权后再补货. 延迟结束的激励已在隐藏时发送过关闭事件.
            this._unit.ReleaseAfterShow();
            IsFinished = true;
            try
            {
                if (!IsWaitingForReward)
                    this._opportunity?.End(closed ? null : message ?? reason.ToString(), errorCode, info);
                IsWaitingForReward = false;
                this._preload.EndShow(this._unit, this._actual, closed, WasDisplayed ? this._opportunity?.ShowId : null);
            }
            catch (Exception exception)
            {
                // 收尾失败时游戏仍要恢复操作, 已锁定的奖励不能因为下一轮备货异常而丢失.
                AdsLog.Error($"展示收尾异常, format={Format}, adUnitId={AdUnitId}, placement={Placement}, 继续交付 {result}. {exception}");
            }

            // 业务回调中可立即发起独立请求, 原会话的重复通知只会命中已结束状态.
            NotifyResult(callback, Placement, result);
        }

        /// <summary>在请求被拦截或会话结束时通知游戏, 隔离业务回调异常.</summary>
        /// <param name="callback">请求绑定的业务结果回调.</param>
        /// <param name="placement">触发本次请求的业务版位.</param>
        /// <param name="result">本次请求的最终结果.</param>
        internal static void NotifyResult(Action<AdShowResult> callback, string placement, AdShowResult result)
        {
            try
            {
                callback?.Invoke(result);
            }
            catch (Exception exception)
            {
                AdsLog.Error($"展示结果回调异常, placement={placement}, result={result}, 本次请求已结束. {exception}");
            }
        }
    }
}
