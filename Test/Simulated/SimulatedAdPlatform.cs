using System;
using System.Collections.Generic;
using System.Threading;
using LSFramework.Ads.Decision.Model;
using LSFramework.Ads.Flow;
using LSFramework.Ads.Flow.Show;
using LSFramework.Ads.Tracking;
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
        public bool ReturnsLoadId => true; // 每次投递都捕获发单时的标识, 供库存校验迟到回调.
        internal static Func<AdFlowConfig, AdTierModel, AdTracker, AdFlow> FlowFactory { get; set; } // 可选的模拟平台和调度器绑定方法.

        /// <summary>复用游戏配置和真实采集器, 仅替换平台和主线程调度.</summary>
        /// <param name="context">模拟游戏主线程.</param>
        /// <param name="config">已解析的双格式配置.</param>
        /// <param name="model">游戏传入的常规预测入口.</param>
        /// <param name="tracker">本次初始化创建的接收器集合.</param>
        /// <returns>尚未执行首次备货的实际广告流程.</returns>
        internal static AdFlow CreateFlow(SynchronizationContext context, AdFlowConfig config, AdTierModel model, AdTracker tracker)
        {
            // 验证失败、迟到或定时回调时由场景注入模拟平台.
            if (FlowFactory != null)
                return FlowFactory(config, model, tracker);

            // 默认模拟器沿用主线程单步投递, 在首次加载之前绑定成功回调.
            var platform = new SimulatedAdPlatform(context, CancellationToken.None);
            var flow = new AdFlow(config, platform, platform, platform.IsReady, model, tracker: tracker);
            platform.AdLoaded += (format, id, loadId) => flow.OnAdLoaded(format, id, loadId);
            return flow;
        }

        /// <summary>模拟加载完成, 按发单时的格式、单元与请求标识通知库存.</summary>
        public event Action<AdFormat, string, string> AdLoaded;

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
        /// <param name="loadId">异步回调需要原样传回的请求标识.</param>
        public void Load(AdFormat format, string adUnitId, string loadId)
        {
            // 平台先持有广告再通知核心, 后续展示可以独立复核就绪状态.
            Post(() =>
            {
                this._ready.Add((format, adUnitId));
                AdsLog.Info($"模拟广告已就绪, format={format}, adUnitId={adUnitId}.");
                this.AdLoaded?.Invoke(format, adUnitId, loadId);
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

            // 激励先锁定奖励, 下一次调度模拟关闭并交付结果. 插屏只接收关闭通知.
            session.OnDisplayed();
            AdsLog.Info($"模拟展示, format={session.Format}, adUnitId={session.AdUnitId}, placement={session.Placement}.");
            Post(() =>
            {
                if (session.Format == AdFormat.REWARDED)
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
