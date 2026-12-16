namespace LSFramework.Ads.Platform.Contracts
{
    /// <summary>支持原样回传请求 ID 的平台实现此接口, 两种结果都必须携带发单时的 ID.</summary>
    public interface IAdRequestLoader : IAdLoader
    {
        /// <summary>在真实请求上绑定标识, 禁止从单元最近一次请求反查旧回调的标识.</summary>
        /// <param name="format">广告格式.</param>
        /// <param name="adUnitId">请求单元.</param>
        /// <param name="loadId">仅属于本次加载的标识.</param>
        void Load(AdFormat format, string adUnitId, string loadId);
    }
}
