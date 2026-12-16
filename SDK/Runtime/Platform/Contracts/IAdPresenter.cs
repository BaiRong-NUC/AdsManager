using LSFramework.Ads.Flow.Show;

namespace LSFramework.Ads.Platform.Contracts
{
    /// <summary>平台适配器通过此接口接收一次全屏展示请求.</summary>
    public interface IAdPresenter
    {
        /// <summary>按本次展示的格式、实际单元 ID 和业务版位调用 SDK, 并在同一调度线程上向原会话转交回调.</summary>
        /// <param name="session">调用 SDK 前已绑定的展示会话, 可在 Show 返回前接收奖励、关闭或展示失败.</param>
        void Show(AdShowSession session);
    }
}
