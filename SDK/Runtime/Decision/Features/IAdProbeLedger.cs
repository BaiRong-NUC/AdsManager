namespace LSFramework.Ads.Decision.Features
{
    /// <summary>按格式登记真实上探, 只读统计和远程埋点都不能代替发单登记.</summary>
    internal interface IAdProbeLedger
    {
        /// <summary>取得加载权后复核原展示和额度, 在平台回调前保存本轮发单.</summary>
        /// <param name="format">广告格式.</param>
        /// <param name="decisionId">正式采用的上探决策.</param>
        /// <param name="showId">触发决策的上一笔确认展示.</param>
        /// <param name="startedUtcMs">加载权取得时的 UTC 毫秒, 与请求事件共用.</param>
        /// <returns>本次允许调用平台时为真.</returns>
        bool TryStart(AdFormat format, string decisionId, string showId, long startedUtcMs);

        /// <summary>结束匹配的上探, 保存该格式重新积累普通展示的起点.</summary>
        /// <param name="format">广告格式.</param>
        /// <param name="decisionId">需要结束的上探决策.</param>
        /// <param name="result">首个机会结果或提前结束原因.</param>
        void Finish(AdFormat format, string decisionId, string result);
    }
}
