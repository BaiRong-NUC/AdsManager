using System;
using System.Threading.Tasks;
using LSFramework.Ads.Decision.Data;

namespace LSFramework.Ads.Decision
{
    /// <summary>可替换的本地选档规则. 耗时模型应异步计算并返回任务.</summary>
    public class AdTierModel
    {
        /// <summary>冷启动选中档. 目标可用时继续该档, 失败时降低一档.</summary>
        /// <param name="input">本次选档的格式、设备和历史快照.</param>
        /// <returns>目标档位的异步结果.</returns>
        public virtual Task<AdTier> PredictAsync(AdTierModelInput input)
        {
            if (input == null)
            {
                throw new ArgumentNullException(nameof(input));
            }

            // 首版仅验证决策闭环. 启动没有历史时选中档, 单档配置自然落在基准.
            var level = input.PreviousTarget ?? AdTier.Middle;
            if (input.PreviousTarget.HasValue && !input.TargetAvailable)
            {
                level--;
            }

            // 先限制到当前格式配置的最高档, 再保证结果至少为基准档.
            var highestConfiguredTier = (AdTier)input.TierCount;
            if (level > highestConfiguredTier)
            {
                level = highestConfiguredTier;
            }
            return Task.FromResult(level < AdTier.Base ? AdTier.Base : level);
        }
    }
}
