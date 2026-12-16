using System.Threading.Tasks;
using LSFramework.Ads.Decision.Data;

namespace LSFramework.Ads.Decision.Model
{
    /// <summary>根据本轮已知特征预测下一次同格式广告的价格.</summary>
    /// <param name="input">推理开始前冻结的输入.</param>
    /// <returns>美元 eCPM, 无有效预测时返回空值.</returns>
    public delegate Task<double?> AdTierModel(AdTierModelInput input);
}
