using System;
using LSFramework.Ads.Contracts;
using LSFramework.Ads.Inventory;
using LSFramework.Ads.Utils.Logging;

namespace LSFramework.Ads.Flow
{
    /// <summary>协调全屏展示. 同一管理器的各业务版位和广告格式在同一调度线程上共用一个实例.</summary>
    public sealed class AdShowFlow
    {
        private readonly IAdPresenter _presenter;
        private AdShowSession _currentShow;
        private bool _isReserving; // 是否正在选广告

        public bool IsFullScreenBusy => this._isReserving || this._currentShow?.IsFinished == false;

        /// <summary>将全屏展示流程连接到平台适配器.</summary>
        /// <param name="presenter">负责调用 SDK 并转交本次展示回调的平台适配器.</param>
        public AdShowFlow(IAdPresenter presenter)
        {
            this._presenter = presenter ?? throw new ArgumentNullException(nameof(presenter));
        }

        /// <summary>玩家点击业务入口时申请全屏展示, 优先取目标广告, 不可用时取兜底.</summary>
        /// <param name="reservation">该入口绑定的格式、单元配置和平台就绪查询.</param>
        /// <param name="placement">传给 SDK 的业务版位, 例如 level_revive.</param>
        /// <param name="onReward">收到本次激励广告的奖励事件后执行的游戏操作, 可为空.</param>
        /// <returns>平台 Show 正常返回时为 true, 全屏忙、无可用库存或 Show 抛错时为 false.</returns>
        public bool TryShow(AdShowReservation reservation, string placement, Action onReward = null)
        {
            // 先检查全屏占用, 连点或其他格式的请求都不能提前取走第二条广告.
            if (IsFullScreenBusy)
            {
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
            AdShowSession session;
            this._isReserving = true;
            try
            {
                if (!reservation.TryReserveUnitForShow(out var unit))
                {
                    return false;
                }

                // 锁定实际占用的单元和所属路由, 关闭时用同一条路由准备下一次展示.
                session = new AdShowSession(unit, placement, onReward, reservation.PreloadRouter);
                this._currentShow = session;
            }
            finally
            {
                this._isReserving = false;
            }

            // 会话已绑定到实际库存. 即使平台在 Show 内立即回调, 也能定位本次展示.
            try
            {
                this._presenter.Show(session);
                return true;
            }
            catch (Exception exception)
            {
                // 只清理此次调用的会话. 同步关闭后可能已发起新展示, 不能误释放新会话.
                session.Finish();
                AdsLog.Error($"调用平台 Show 异常, format={session.Format}, adUnitId={session.AdUnitId}, placement={placement}, 本次展示已结束. {exception}");
                return false;
            }
        }
    }
}
