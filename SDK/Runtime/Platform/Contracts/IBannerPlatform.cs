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

        /// <summary>自动刷新已暂停且上次加载明确失败后, 手动提交一笔加载.</summary>
        void Load();

        /// <summary>展示已加载的 Banner, 按配置决定是否开启自动刷新.</summary>
        void Show();

        /// <summary>停止刷新并隐藏当前 Banner.</summary>
        void Hide();
    }

    /// <summary>可选的失败分类. 保留现有 IBannerPlatform 回调签名, 仅对平台明确报告的网络问题安排退避.</summary>
    internal interface IBannerFailureInfo
    {
        bool IsNetworkFailure { get; } // 在 LoadFailed 通知期间读取本次失败的分类.
    }
}
