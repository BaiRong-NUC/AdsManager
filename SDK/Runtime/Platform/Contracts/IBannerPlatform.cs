using System;

namespace LSFramework.Ads.Platform.Contracts
{
    /// <summary>单个 Banner 的原生操作. 回调已按本实例的单元过滤, 不参与全屏库存和展示权.</summary>
    public interface IBannerPlatform : IDisposable
    {
        event Action Loaded; // 首次或刷新加载完成.
        event Action LoadFailed; // 首次或刷新加载失败.
        event Action<double, string> RevenuePaid; // 有效单次美元收入及渠道.

        /// <summary>创建初始隐藏的 Banner 并开始第一次加载, 关闭平台默认自动刷新.</summary>
        /// <param name="config">本次运行的配置副本.</param>
        void Create(BannerConfig config);

        /// <summary>仅在上次加载明确失败且宿主再次请求显示时重试.</summary>
        void Load();

        /// <summary>展示已加载的 Banner, 按配置决定是否开启自动刷新.</summary>
        void Show();

        /// <summary>停止刷新并隐藏当前 Banner.</summary>
        void Hide();
    }
}
