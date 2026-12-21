namespace LSFramework.Ads.Platform.Contracts
{
    /// <summary>适配器向流程回传加载与未归属收益的最小接口. 只暴露订阅范围与回调入口.</summary>
    public interface IAdPlatformCallbacks
    {
        /// <summary>MAX 仅为本次初始化实际启用的格式绑定静态事件.</summary>
        /// <param name="format">待绑定的广告格式.</param>
        /// <returns>存在对应的备货流程时为真.</returns>
        bool HandlesFormat(AdFormat format);

        /// <summary>核对本次运行已登记的格式和单元, 关闭后仍可匹配迟到的收益.</summary>
        /// <param name="format">MAX 事件所属格式.</param>
        /// <param name="id">平台回传的单元标识.</param>
        /// <returns>当前运行周期实际登记过该单元且流程仍有效时为真.</returns>
        bool OwnsUnit(AdFormat format, string id);

        /// <summary>将加载成功回调交给库存, 核验格式、单元和平台可回传的请求标识.</summary>
        /// <param name="format">广告格式.</param>
        /// <param name="adUnitId">广告单元.</param>
        /// <param name="loadId">平台回传的原始加载标识, MAX 回调缺少该字段时为空.</param>
        /// <param name="info">本次回调的渠道信息.</param>
        void OnAdLoaded(AdFormat format, string adUnitId, string loadId = null, AdPlatformInfo info = default);

        /// <summary>将平台加载失败事件交回原请求, 由决策层记录失败并准备对应的后继.</summary>
        /// <param name="format">平台回传的广告格式.</param>
        /// <param name="adUnitId">平台回传的广告单元 ID.</param>
        /// <param name="reason">平台报告的失败详情.</param>
        /// <param name="canRetry">平台确认单元配置不可用时传入 false.</param>
        /// <param name="errorCode">平台返回的可选错误码.</param>
        /// <param name="loadId">支持请求关联的平台回传发单时的标识.</param>
        /// <param name="info">本次失败的渠道响应.</param>
        void OnAdLoadFailed(AdFormat format, string adUnitId, string reason = null,
            bool canRetry = true, int? errorCode = null, string loadId = null, AdPlatformInfo info = default);

        /// <summary>单独记录无法归属的有效收入, 不影响任何展示和选档.</summary>
        /// <param name="format">广告格式.</param>
        /// <param name="unit">回调单元.</param>
        /// <param name="usd">美元收入.</param>
        /// <param name="network">渠道.</param>
        /// <param name="precision">精度.</param>
        void OnUnmatchedRevenue(AdFormat format, string unit, double usd, string network, string precision);
    }
}
