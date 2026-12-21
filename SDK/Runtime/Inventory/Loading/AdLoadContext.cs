using System;
using LSFramework.Ads.Decision.Data;
using LSFramework.Ads.Platform.Contracts;
using LSFramework.Ads.Tracking.Events;

namespace LSFramework.Ads.Inventory.Loading
{
    /// <summary>取得库存加载权前的备货意图, 不分配请求 ID.</summary>
    internal readonly struct AdLoadPlan
    {
        internal AdDecisionOrigin Origin { get; } // 备货时的只读来源, 异步推理期间允许缺少决策 ID.
        internal AdTier? Target { get; } // 计划制定时的目标档位.
        internal AdTier? Actual { get; } // 本次要准备的档位.
        internal AdLoadReason Reason { get; } // 触发备货的来源.
        internal AdLoadContext Parent { get; } // 自动重试前的失败请求, 仅发单时读取.

        internal double? PredictedEcpm { get; } // 预测梯度的原始价格, 基准为空.

        /// <summary>固定发单前的单元选择, 直接按单元预加载时可省略决策字段.</summary>
        /// <param name="reason">备货原因.</param>
        /// <param name="origin">已知的决策来源.</param>
        /// <param name="target">目标档位.</param>
        /// <param name="actual">单元对应的实际档位.</param>
        /// <param name="parent">本次重试对应的原始失败请求.</param>
        /// <param name="predictedEcpm">梯度预测价, 美元每千次展示.</param>
        internal AdLoadPlan(AdLoadReason reason, AdDecisionOrigin origin = null, AdTier? target = null,
            AdTier? actual = null, AdLoadContext parent = null, double? predictedEcpm = null)
        {
            Reason = reason;
            Origin = origin;
            Target = target;
            Actual = actual;
            Parent = parent;
            PredictedEcpm = predictedEcpm;
        }
    }

    /// <summary>一次真实加载的来源快照, 不引用库存、流程或上一次请求对象.</summary>
    internal sealed class AdLoadContext
    {
        internal AdFormat Format { get; } // 本次请求的广告格式.
        internal string AdUnitId { get; } // 实际请求的广告单元.
        internal AdDecisionOrigin Origin { get; } // 发单时的只读来源, 跨轮和迟到回调均复用该对象.
        internal AdTier? TargetTier { get; } // 发单时的目标档位.
        internal double? PredictedEcpm { get; } // 发单时记录的预测价.
        internal AdTier? ActualTier { get; } // 实际加载档位, 直接按 ID 加载时未知.
        internal AdLoadReason LoadReason { get; } // 触发本次加载的业务原因.
        internal string LoadId { get; } // 已取得加载权的请求标识.
        internal string ParentLoadId { get; } // 自动重试所对应的上一次失败请求.
        internal int RetryCount { get; } // 真实重试序号, 不受退避指数上限影响.
        internal TimeSpan StartedAt { get; } // 发单前的单调时钟读数.
        internal TimeSpan? LoadedAt { get; private set; } // 成功回调时刻, 未成功时为空.
        internal double? ValueUsd { get; private set; } // 加载成功时的平台单次美元估值, 仅用于比较可展示库存.
        internal string CreativeIdentifier { get; private set; } // 加载成功时的素材标识, 仅用于展示回调归属.
        internal string Network { get; private set; } // 加载成功时的广告渠道, 随真实库存保留到展示.

        /// <summary>取得加载资格后固定当时的决策与重试来源.</summary>
        /// <param name="format">请求格式.</param>
        /// <param name="adUnitId">实际单元 ID.</param>
        /// <param name="plan">备货计划, 只复制必要字段.</param>
        /// <param name="loadId">采集或平台请求关联需要的唯一 ID.</param>
        /// <param name="startedAt">本次加载的起始时刻.</param>
        internal AdLoadContext(AdFormat format, string adUnitId, AdLoadPlan plan, string loadId, TimeSpan startedAt)
        {
            Format = format;
            AdUnitId = adUnitId;
            Origin = plan.Origin;
            TargetTier = plan.Target;
            PredictedEcpm = plan.PredictedEcpm;
            ActualTier = plan.Actual;
            LoadReason = plan.Reason;

            // 基准档可持续重试, 避免沿引用链保留所有历史请求.
            LoadId = loadId;
            ParentLoadId = plan.Parent?.LoadId;
            RetryCount = plan.Parent == null ? 0 : plan.Parent.RetryCount + 1;
            StartedAt = startedAt;
        }

        /// <summary>生成已就绪库存的独立快照, 原请求及其关联标识保持不变.</summary>
        /// <param name="elapsed">实际收到成功回调的时刻.</param>
        /// <param name="info">与本次加载绑定的估值及素材、渠道信息.</param>
        /// <returns>包含就绪时间的库存来源.</returns>
        internal AdLoadContext WithLoadedAt(TimeSpan elapsed, AdPlatformInfo info)
        {
            var ready = (AdLoadContext)MemberwiseClone();
            ready.LoadedAt = elapsed;
            ready.ValueUsd = info.ValidValueUsd;
            ready.CreativeIdentifier = info.CreativeIdentifier;
            ready.Network = info.Network;
            return ready;
        }
    }
}
