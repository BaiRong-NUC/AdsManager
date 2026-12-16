namespace LSFramework.Ads.Platform.Contracts
{
    /// <summary>由平台适配层实现, 将核心批准的一次预加载转交给广告 SDK.</summary>
    public interface IAdLoader
    {
        /// <summary>为指定单元发出一次加载请求. 适配层按原格式和 ID 回传最终结果, 仅在无法发出请求时同步抛出异常.</summary>
        /// <param name="format">决定调用哪种广告格式的加载接口.</param>
        /// <param name="adUnitId">传给广告 SDK 的单元 ID, 区分大小写.</param>
        void Load(AdFormat format, string adUnitId);
    }
}
