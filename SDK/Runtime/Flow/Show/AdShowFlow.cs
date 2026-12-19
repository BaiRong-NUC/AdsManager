using System;
using LSFramework.Ads.Decision.Data;
using LSFramework.Ads.Flow.Preload;
using LSFramework.Ads.Tracking;
using LSFramework.Ads.Tracking.Events;
using LSFramework.Ads.Utils.Logging;
using LSFramework.Ads.Platform.Contracts;

namespace LSFramework.Ads.Flow.Show
{
    /// <summary>协调全屏展示. 同一管理器的各业务版位和广告格式在同一调度线程上共用一个实例.</summary>
    public sealed class AdShowFlow
    {
        private readonly IAdPresenter _presenter; // 实际提交展示的平台接口.
        private readonly AdLifecycleEvents _events; // 两种格式共享的机会采集入口.
        private AdShowSession _currentShow; // 用于判断全屏展示权的最近一次会话.
        private bool _isReserving; // 平台查询可能同步重入, 选库存期间也要保护全屏权.
        private ExternalFullScreen _external; // 仍由游戏管理的全屏广告持有的本次占用凭据.

        public bool IsFullScreenBusy => this._isReserving || this._external != null || this._currentShow?.IsFinished == false;

        /// <summary>用独立凭据释放游戏侧展示权, 迟到的重复关闭不能释放下一次展示.</summary>
        private sealed class ExternalFullScreen : IDisposable
        {
            private AdShowFlow _owner; // 首次释放后解除对当前运行周期的引用.

            /// <summary>绑定本次申请所属的展示流程.</summary>
            /// <param name="owner">通过全屏互斥检查的流程.</param>
            internal ExternalFullScreen(AdShowFlow owner)
            {
                this._owner = owner;
            }

            /// <summary>游戏在关闭、失败或放弃展示时从主线程释放, 重复释放无副作用.</summary>
            public void Dispose()
            {
                if (this._owner == null)
                    return;

                // 凭据只关联创建它的流程, 退出后到达的关闭回调不会影响新流程.
                this._owner._external = null;
                this._owner = null;
            }
        }

        /// <summary>将全屏展示流程连接到平台适配器.</summary>
        /// <param name="presenter">负责调用 SDK 并转交本次展示回调的平台适配器.</param>
        public AdShowFlow(IAdPresenter presenter)
        {
            this._presenter = presenter ?? throw new ArgumentNullException(nameof(presenter));
        }

        /// <summary>绑定可选采集器.</summary>
        /// <param name="presenter">平台展示接口.</param>
        /// <param name="events">当前运行的事件入口.</param>
        internal AdShowFlow(IAdPresenter presenter, AdLifecycleEvents events) : this(presenter)
        {
            this._events = events;
        }

        /// <summary>让游戏自行展示的广告参与同一把全屏锁, 不接管它的库存和埋点.</summary>
        /// <returns>成功时由本次调用方保管并释放的凭据, 忙时为空.</returns>
        internal IDisposable AcquireExternalFullScreen()
        {
            if (IsFullScreenBusy)
                return null;

            this._external = new ExternalFullScreen(this);
            return this._external;
        }

        /// <summary>在游戏准备转场时检查全屏权和库存. 查询完成后立即允许正式展示重新选择.</summary>
        /// <param name="preload">当前格式的备货流程, 停用时为空.</param>
        /// <returns>全屏空闲且存在可展示库存时为真.</returns>
        internal bool IsReady(AdPreloadFlow preload)
        {
            if (IsFullScreenBusy || preload == null)
                return false;

            // 与真实选库存共用重入保护. 预览不产生展示请求, 也不推进首次机会标记.
            this._isReserving = true;
            try
            {
                return preload.IsReady();
            }
            finally
            {
                this._isReserving = false;
            }
        }

        /// <summary>绑定一次展示的奖励与结束通知, 再调用平台展示.</summary>
        /// <param name="reservation">该入口使用的单元配置和就绪查询.</param>
        /// <param name="context">发起请求时的业务快照.</param>
        /// <param name="placement">调用方提供的广告版位标识.</param>
        /// <param name="onReward">收到激励奖励时执行一次, 可为空.</param>
        /// <param name="onClose">请求被拦截、广告关闭或展示失败时执行一次, 可为空.</param>
        /// <returns>平台 Show 正常返回时为 true, 被拦截或调用失败时为 false.</returns>
        public bool TryShow(
            AdPreloadFlow reservation,
            string placement,
            Action onReward = null,
            Action onClose = null,
            AdShowContext? context = null)
        {
            // 各版位和格式共用全屏展示权, 已有请求占用时直接结束本次请求.
            if (IsFullScreenBusy || reservation?.ProbeBusy == true)
            {
                if (reservation != null)
                    this._events?.Request(reservation.Format, placement, reservation.Origin,
                        reservation.OriginalTarget, context).Reject(AdRejectReason.FullScreenBusy);
                AdShowSession.NotifyClosed(onClose, placement);
                return false;
            }

            // 配置错误在占用库存前报告, 避免留下无法展示的 Reserved 单元.
            if (reservation == null)
            {
                throw new ArgumentNullException(nameof(reservation));
            }

            if (string.IsNullOrWhiteSpace(placement))
            {
                throw new ArgumentException("业务版位不能为空.", nameof(placement));
            }

            // 查询 SDK 就绪状态也可能同步重入. 选档期间先拦住其他入口, 两档都不可用时立即放行下次请求.
            // 将点击时的决策绑定到本次会话. 后续平台查询或占用可能推进下一轮.
            AdTier? selected;
            AdShowOpportunity opportunity;
            AdReservation result;
            this._isReserving = true;
            try
            {
                var first = reservation.BeginOpportunity();
                // 过期或关闭上探后已恢复常规需求, 本次机会必须绑定复核之后的目标和决策.
                selected = reservation.OriginalTarget;
                opportunity = this._events?.Request(reservation.Format, placement, reservation.Origin, selected, context);
                result = reservation.ReserveForShow();
                opportunity?.RecordSelection(first, result.TargetReady, result.BaseReady, result.FallbackReason);
                if (result.Unit == null)
                {
                    opportunity?.Reject(AdRejectReason.NoInventory);
                    reservation.NoInventory();
                }
            }
            finally
            {
                this._isReserving = false;
            }

            // 没有可用单元时, 先释放选档标记再通知调用方本次请求已结束.
            if (result.Unit == null)
            {
                AdShowSession.NotifyClosed(onClose, placement);
                return false;
            }

            // 在同一调度线程上先绑定实际单元再调用平台, 同步和迟到事件都由原会话处理.
            var session = new AdShowSession(result.Unit, placement, onReward, onClose, reservation, selected, result.Actual, opportunity);
            this._currentShow = session;
            session.RecordSubmission();
            try
            {
                this._presenter.Show(session);
                return true;
            }
            catch (Exception exception)
            {
                // 只清理此次调用的会话. 同步关闭后可能已发起新展示, 不能误释放新会话.
                session.Finish(AdShowEndReason.ShowException);
                AdsLog.Error(
                    $"调用平台 Show 异常, format={session.Format}, adUnitId={session.AdUnitId}, placement={placement}, 本次展示已结束. {exception}");
                return false;
            }
        }
    }
}
