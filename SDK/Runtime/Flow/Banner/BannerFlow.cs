using System;
using LSFramework.Ads.Platform.Contracts;
using LSFramework.Ads.Tracking;
using LSFramework.Ads.Utils.Logging;

namespace LSFramework.Ads.Flow.Banner
{
    /// <summary>单个 Banner 的加载、可见性和刷新周期. 宿主只提交显隐意图, 全屏展示权与这里独立.</summary>
    internal sealed class BannerFlow : IDisposable
    {
        private readonly BannerConfig _config; // 启动时冻结的单元及布局.
        private readonly IBannerPlatform _platform; // 本次运行独享的视图.
        private readonly IBannerRevenueSink _sink; // 当前唯一的收入接收器.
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
        internal BannerFlow(BannerConfig config, IBannerPlatform platform, IBannerRevenueSink sink)
        {
            this._config = config.Clone();
            this._platform = platform ?? throw new ArgumentNullException(nameof(platform));
            this._sink = sink;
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

            if (this._failed)
            {
                // 先清除失败标记再调用, 避免同步加载回调触发第二次请求.
                this._failed = false;
                try
                {
                    this._platform.Load();
                }
                catch (Exception exception)
                {
                    this._failed = true;
                    AdsLog.Warn($"Banner 手动加载失败, id={this._config.AdUnitId}, 等待下次显示请求. {exception}");
                    return false;
                }
                return !this._failed && !this._disposed;
            }
            return !this._loaded || PresentIfReady();
        }

        /// <summary>取消排队显示并隐藏当前视图. 加载迟到时仅更新就绪状态.</summary>
        internal void Hide()
        {
            this._requested = false;
            HideVisible();
        }

        /// <summary>原生刷新产生新的素材. 已在展示时仅重置本次收入资格.</summary>
        private void OnLoaded()
        {
            if (this._disposed)
                return;
            this._loaded = true;
            this._failed = false;
            this._fresh = !IsShowing;
            this._payable = IsShowing;
            PresentIfReady();
        }

        /// <summary>初次加载或刷新失败时停止显示, 等待后续成功通知或游戏重试.</summary>
        private void OnLoadFailed()
        {
            if (this._disposed)
                return;
            this._loaded = false;
            this._failed = true;
            HideVisible();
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
