using LSFramework.Ads.Decision.Data;

namespace LSFramework.Ads.Contracts
{
    /// <summary>决策层在宿主线程读取设备和各格式历史, 模型只接触读取后的快照.</summary>
    public interface IAdDecisionRuntime
    {
        string Device { get; }

        /// <summary>恢复上一会话的真实历史.</summary>
        /// <param name="format">历史所属格式.</param>
        /// <returns>已保存的快照, 首次使用时可返回 null.</returns>
        AdDecisionHistory Read(AdFormat format);

        /// <summary>替换指定格式的最近历史.</summary>
        /// <param name="format">历史所属格式.</param>
        /// <param name="history">已确认的真实反馈.</param>
        void Save(AdFormat format, AdDecisionHistory history);
    }
}
