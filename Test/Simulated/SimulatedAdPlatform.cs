using System;
using System.Collections.Generic;
using System.Threading;
using LSFramework.Ads.Flow.Show;
using LSFramework.Ads.Utils.Logging;
using LSFramework.Ads.Platform.Contracts;

namespace LSFramework.Ads.Test.Simulated
{
    // 模拟广告平台

    /// <summary>在宿主主线程模拟加载成功、看完激励和关闭, 供游戏联调复活流程.</summary>
    public sealed class SimulatedAdPlatform : IAdLoader, IAdPresenter
    {
        private readonly SynchronizationContext _context; // 可单步执行的测试队列.
        private readonly CancellationToken _exitToken; // 测试结束后停止回调.
        private readonly HashSet<(AdFormat, string)> _ready = new HashSet<(AdFormat, string)>(); // 已备货的模拟单元.

        /// <summary>模拟加载完成, 按发起加载时的格式和单元 ID 通知库存.</summary>
        public event Action<AdFormat, string> AdLoaded;

        /// <summary>绑定当前游戏运行期间的回调队列.</summary>
        /// <param name="context">Unity 主线程的同步上下文.</param>
        /// <param name="exitToken">离开本次游戏运行时取消尚未投递的回调.</param>
        public SimulatedAdPlatform(SynchronizationContext context, CancellationToken exitToken)
        {
            this._context = context ?? throw new ArgumentNullException(nameof(context));
            this._exitToken = exitToken;
        }

        /// <summary>异步完成一次模拟加载, 让同帧点击能观察到在途状态.</summary>
        /// <param name="format">本次加载的广告格式.</param>
        /// <param name="adUnitId">本次加载的单元 ID.</param>
        public void Load(AdFormat format, string adUnitId)
        {
            // 平台先持有广告再通知核心, 后续展示可以独立复核就绪状态.
            Post(() =>
            {
                this._ready.Add((format, adUnitId));
                AdsLog.Info($"模拟广告已就绪, format={format}, adUnitId={adUnitId}.");
                this.AdLoaded?.Invoke(format, adUnitId);
            });
        }

        /// <summary>供展示占用流程复核模拟平台库存.</summary>
        /// <param name="format">待展示的广告格式.</param>
        /// <param name="adUnitId">待展示的单元 ID.</param>
        /// <returns>平台持有该单元的广告时为 true.</returns>
        public bool IsReady(AdFormat format, string adUnitId)
        {
            return this._ready.Contains((format, adUnitId));
        }

        /// <summary>消耗实际选中的广告, 分两次主线程调度模拟奖励和关闭.</summary>
        /// <param name="session">核心为本次展示绑定的单元、版位和回调.</param>
        public void Show(AdShowSession session)
        {
            // 平台库存只能消耗一次, 缺货交由流程层按展示异常释放本次占用.
            if (!this._ready.Remove((session.Format, session.AdUnitId)))
            {
                throw new InvalidOperationException($"模拟展示缺少就绪广告, adUnitId={session.AdUnitId}.");
            }

            // 保留本次会话, 发奖后仍由核心持有全屏权, 下一次调度才模拟关闭.
            session.OnDisplayed();
            AdsLog.Info($"模拟展示, format={session.Format}, adUnitId={session.AdUnitId}, placement={session.Placement}.");
            Post(() =>
            {
                session.OnRewardReceived();
                Post(session.OnAdClosed);
            });
        }

        /// <summary>把模拟平台事件送回游戏主线程, 离开 Play Mode 后丢弃旧事件.</summary>
        /// <param name="callback">本次调度需要投递的平台事件.</param>
        private void Post(Action callback)
        {
            this._context.Post(_ =>
            {
                if (!this._exitToken.IsCancellationRequested)
                {
                    callback();
                }
            }, null);
        }
    }
}
