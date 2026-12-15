using System.Threading.Tasks;
using LSFramework.Ads.Decision.Data;

namespace LSFramework.Ads.Tests.AI.Test
{
    internal static class TestPrices
    {
        /// <summary>为测试提供首个价格区间内的固定预测.</summary>
        /// <param name="input">本轮特征.</param>
        /// <returns>固定为一美元 eCPM.</returns>
        internal static Task<double?> First(AdTierModelInput input) => Task.FromResult<double?>(1);
    }
}
