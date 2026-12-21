using LSFramework.Ads.Decision.Data;

namespace LSFramework.Ads.Tracking.Events
{
    /// <summary>决策层可见的采集契约, 只提供时钟、采样和选档通知, 不暴露库存或平台.</summary>
    internal interface IAdDecisionEvents
    {
        long UtcNow { get; } // 本轮时钟, 与实际加载使用相同来源.

        /// <summary>在读取模型输入之前记录时间和版本, 避免异步预测完成时才取值.</summary>
        /// <returns>本轮的标量摘要, 是否投递由初始化时绑定的接收器决定.</returns>
        AdDecisionSummary BeginDecision();

        /// <summary>在指定业务时刻读取当时可见的特征.</summary>
        /// <param name="format">广告格式.</param>
        /// <returns>没有宿主采样入口时为空.</returns>
        AdDecisionSnapshot Snapshot(AdFormat format);

        /// <summary>仅在正式采用候选时分配编号.</summary>
        /// <returns>本轮的决策标识.</returns>
        string NewDecisionId();

        /// <summary>提交已经冻结的正式选择. 未请求时不生成加载标识.</summary>
        /// <param name="format">决策所属格式.</param>
        /// <param name="origin">本轮正式决策的不可变来源.</param>
        /// <param name="target">该轮目标.</param>
        /// <param name="prediction">预测前冻结的样本.</param>
        /// <param name="predictedEcpm">预测输出, 单位为美元每千次展示.</param>
        /// <param name="reason">选档或回退原因.</param>
        /// <param name="summary">本轮正式选档的标量摘要, 仅确认库存状态时为空.</param>
        void Selected(AdFormat format, AdDecisionOrigin origin, AdTier target, AdDecisionSnapshot prediction,
            double? predictedEcpm, string reason, AdDecisionSummary summary);
    }
}
