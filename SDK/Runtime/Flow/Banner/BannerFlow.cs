using System;
using LSFramework.Ads.Platform.Contracts;
using LSFramework.Ads.Tracking;
using LSFramework.Ads.Utils.Logging;
using LSFramework.Ads.Utils.Scheduling;

namespace LSFramework.Ads.Flow.Banner
{
    /// <summary>单个 Banner 的加载、可见性和刷新周期. 宿主只提交显隐意图, 全屏展示权与这里独立.</summary>
    internal sealed class BannerFlow : IDisposable
    {
        private const int MaxNetworkRetries = 3; // 每次连续网络故障只采用 2、4、8 秒三次退避.
        private readonly BannerConfig _config; // 启动时冻结的单元及布局.
        private readonly IBannerPlatform _platform; // 本次运行独享的视图.
        private readonly IBannerRevenueSink _sink; // 当前唯一的收入接收器.
        private readonly IScheduler _scheduler; // 由运行时提供的主线程调度器, 缺省时只允许手动重试.
        private IDisposable _pendingRetry; // 唯一等待中的网络重试, 隐藏、成功或退出时取消.
        private int _networkRetries; // 本次连续网络故障已经安排的自动重试次数.
        private bool _started; // 已尝试创建, 同一运行期至多一次.
        private bool _created; // 视图已完成全部平台设置.
        private bool _requested; // 游戏最后一次请求是否为显示.
        private bool _loaded; // 已收到可展示的加载成功回调.
        private bool _failed; // 已明确失败, 下次显示请求可发起一次手动加载.
        private bool _fresh; // 当前加载是否尚未展示, 同一素材重新显示不能重复入账.
        private bool _payable; // 本次实际展示尚未收到有效收入.
        private bool _disposed; // 退出后禁止迟到回调和重入操作.

        internal bool IsShowing { get; private set; } // 当前已向平台提交显示且未隐藏.
        internal float Height => this._config.Height; // UI 预留高度, 与实际素材高度独立.

        /// <summary>冻结已验证的配置并绑定独立的 Banner 平台.</summary>
        /// <param name="config">当前构建目标的配置.</param>
        /// <param name="platform">平台实现.</param>
        /// <param name="sink">本轮收入出口, 未配置时为空.</param>
        /// <param name="scheduler">用于在宿主线程重试网络失败的可选调度器.</param>
        internal BannerFlow(BannerConfig config, IBannerPlatform platform, IBannerRevenueSink sink, IScheduler scheduler)
        {
            this._config = config.Clone();
            this._platform = platform ?? throw new ArgumentNullException(nameof(platform));
            this._sink = sink;
            this._scheduler = scheduler;
        }

        /// <summary>MAX 就绪后第五帧创建一次并由平台自动首载. 失败只关闭 Banner 流程.</summary>
        internal void Start()
        {
            if (this._started || this._disposed)
                return;
            this._started = true;
            try
            {
                // 回调可能在 Create 内同步到达. 记录加载结果后等待视图配置完成再处理显隐.
                this._platform.Loaded += OnLoaded;
                this._platform.LoadFailed += OnLoadFailed;
                this._platform.RevenuePaid += OnRevenue;
                this._platform.Create(this._config);
                this._created = true;
                PresentIfReady();
            }
            catch (Exception exception)
            {
                AdsLog.Error($"Banner 创建失败, id={this._config.AdUnitId}, 本轮停用 Banner. {exception}");
                Dispose();
            }
        }

        /// <summary>保存显示意图. 在途请求直接复用, 只有明确加载失败时才允许再次发单.</summary>
        /// <returns>已创建且已显示或正在等待加载时为真. 创建前仅保存意图并返回 false.</returns>
        internal bool Show()
        {
            if (this._disposed)
                return false;
            this._requested = true;
            if (!this._created)
                return false;

            // 页面反复同步显示意图时, 复用已经排队的任务, 避免绕过退避或重复加载.
            if (this._pendingRetry != null)
                return true;
            if (!this._failed)
                return !this._loaded || PresentIfReady();

            // 隐藏期间首载失败或自动重试用尽时, 下一次明确显示请求可以主动恢复.
            this._networkRetries = 0;
            return Reload();
        }

        /// <summary>自动与手动重试共用一次加载入口, 在提交前占用本次失败的重试机会.</summary>
        /// <returns>平台受理请求且未同步报告失败或释放时为真.</returns>
        private bool Reload()
        {
            // 先清除失败标记, 同步失败回调才可以重新登记下一次退避.
            this._failed = false;
            try
            {
                this._platform.Load();
                return !this._failed && !this._disposed;
            }
            catch (Exception exception)
            {
                this._failed = true;
                AdsLog.Warn($"Banner 手动加载失败, id={this._config.AdUnitId}, 等待下次显示请求. {exception}");
                return false;
            }
        }

        /// <summary>取消排队显示并隐藏当前视图. 加载迟到时仅更新就绪状态.</summary>
        internal void Hide()
        {
            this._requested = false;
            CancelRetry();
            HideVisible();
        }

        /// <summary>原生刷新产生新的素材. 已在展示时仅重置本次收入资格.</summary>
        private void OnLoaded()
        {
            if (this._disposed)
                return;
            // 退避期间原生视图可能已经恢复, 此时直接采用这次成功并撤销补发.
            CancelRetry();
            this._loaded = true;
            this._failed = false;
            this._fresh = !IsShowing;
            this._payable = IsShowing;
            PresentIfReady();
        }

        /// <summary>首载或刷新失败后停止显示. 仅在游戏仍需要展示且平台确认网络异常时安排有限重试.</summary>
        private void OnLoadFailed()
        {
            // 同一笔加载反复返回失败时, 只接受第一次反馈并保留原到期时间.
            if (this._disposed || this._failed)
                return;
            this._loaded = false;
            this._failed = true;
            HideVisible();

            // 隐藏未成功时平台可能仍在自动刷新. 无填充、配置错误和未知原因等待下次主动请求.
            if (!this._requested || IsShowing || this._scheduler == null ||
                (this._platform as IBannerFailureInfo)?.IsNetworkFailure != true ||
                this._networkRetries >= MaxNetworkRetries)
                return;

            // 沿用全屏加载的前三个退避间隔. 回调在主线程执行, 只持有本次视图的任务句柄.
            var seconds = 1 << (this._networkRetries + 1);
            try
            {
                this._pendingRetry = this._scheduler.Schedule(TimeSpan.FromSeconds(seconds), RetryAfterDelay);
                this._networkRetries++;
                AdsLog.Info($"安排 Banner 网络重试, id={this._config.AdUnitId}, attempt={this._networkRetries}, delaySeconds={seconds}.");
            }
            catch (Exception exception)
            {
                AdsLog.Warn($"Banner 网络重试调度失败, id={this._config.AdUnitId}, 等待下次显示请求. {exception}");
            }
        }

        /// <summary>先释放到期任务, 再复核视图和显示意图, 防止隐藏或迟到成功后补发.</summary>
        private void RetryAfterDelay()
        {
            this._pendingRetry = null;
            if (!this._disposed && this._created && this._requested && this._failed && !IsShowing)
                Reload();
        }

        /// <summary>成功、撤回意图或退出时移除未执行的加载, 清空连续故障次数.</summary>
        private void CancelRetry()
        {
            this._pendingRetry?.Dispose();
            this._pendingRetry = null;
            this._networkRetries = 0;
        }

        /// <summary>只有当前仍希望显示并且已完成加载时才调用平台, 防止重复开启自动刷新.</summary>
        /// <returns>本次操作结束时 Banner 是否可见.</returns>
        private bool PresentIfReady()
        {
            if (this._disposed || !this._requested || !this._created || !this._loaded || IsShowing)
                return IsShowing;

            // 展示内部可能同步报告收入或刷新失败, 提前建立状态, 失败时尝试收回已打开的视图.
            IsShowing = true;
            if (this._fresh)
            {
                this._fresh = false;
                this._payable = true;
            }
            try
            {
                this._platform.Show();
                return IsShowing;
            }
            catch (Exception exception)
            {
                this._fresh = this._payable;
                this._payable = false;
                AdsLog.Warn($"Banner 显示失败, id={this._config.AdUnitId}, 尝试隐藏. {exception}");
                HideVisible();
                return false;
            }
        }

        /// <summary>仅隐藏实际显示的视图. 平台异常时保留可重试状态.</summary>
        private void HideVisible()
        {
            if (!IsShowing)
                return;
            IsShowing = false;
            try
            {
                this._platform.Hide();
            }
            catch (Exception exception)
            {
                IsShowing = true;
                AdsLog.Warn($"Banner 隐藏失败, id={this._config.AdUnitId}, 后续可重试. {exception}");
            }
        }

        /// <summary>仅提交当前已展示素材的首次有效收入, 隐藏后允许该笔收入迟到.</summary>
        /// <param name="usd">单次美元金额, 包含真实零值.</param>
        /// <param name="network">实际广告网络.</param>
        private void OnRevenue(double usd, string network)
        {
            if (this._disposed || !this._payable || !(usd >= 0 && usd <= double.MaxValue))
                return;
            this._payable = false;
            try
            {
                this._sink?.TrackBannerRevenue(this._config.AdUnitId, this._config.Placement, network, usd);
            }
            catch (Exception exception)
            {
                AdsLog.Warn($"Banner 收入投递失败, id={this._config.AdUnitId}, 跳过本笔. {exception}");
            }
        }

        /// <summary>只退订和销毁一次. 即使平台清理失败, 旧回调也无法访问下一轮.</summary>
        public void Dispose()
        {
            if (this._disposed)
                return;
            this._disposed = true;
            Hide();
            IsShowing = false;
            try
            {
                this._platform.Loaded -= OnLoaded;
                this._platform.LoadFailed -= OnLoadFailed;
                this._platform.RevenuePaid -= OnRevenue;
                this._platform.Dispose();
            }
            catch (Exception exception)
            {
                AdsLog.Warn($"Banner 释放异常, id={this._config.AdUnitId}, 继续清理其他平台. {exception}");
            }
        }
    }
}
