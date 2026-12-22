using System;
using System.Threading.Tasks;
using LSFramework.Ads.Decision.Configuration;
using LSFramework.Ads.Decision.Data;
using LSFramework.Ads.Decision.Model;
using LSFramework.Ads.Flow;
using LSFramework.Ads.Lifecycle;
using LSFramework.Ads.Platform.Attribution;
using LSFramework.Ads.Platform.Contracts;
using LSFramework.Ads.Platform.Firebase;
using LSFramework.Ads.Tracking;
using LSFramework.Ads.Tracking.Analytics;
using LSFramework.Ads.Utils.Logging;

namespace LSFramework.Ads
{
    /// <summary>游戏在启动时提供的分格式广告配置.</summary>
    public sealed class AdsConfig
    {
        public AdTierModel Model { get; set; } // 可选的宿主预测入口, 留空时为有效梯度自动加载 SDK 内置模型.
        public Func<AdModelContext> ModelContext { get; set; } // 每次预测前读取游戏与设备数据.
        public bool LowerOnLoadFailure { get; set; } = true; // 常规首档失败只退一档, 关闭时最多同档重试一次. 上探独立回到原常规档.
        public string[] RewardedIds { get; set; } // 激励单元, 首项是基准.
        public string[] InterstitialIds { get; set; } // 插屏单元, 首项是基准.
        public double[] RewardedBoundaries { get; set; } // 激励梯度之间的美元 eCPM 分界.
        public double[] InterstitialBoundaries { get; set; } // 插屏梯度之间的美元 eCPM 分界.
        public AdProbeConfig RewardedProbe { get; } = new AdProbeConfig(); // 激励独立的上探开关和地区底价确认.
        public AdProbeConfig InterstitialProbe { get; } = new AdProbeConfig(); // 插屏独立的上探开关和地区底价确认.
        public AdTrackingOptions Tracking { get; } = new AdTrackingOptions(); // 初始化时绑定的采集选项.
        public AdRevenueConfig Revenue { get; set; } // 可选的 Taichi 与 Adjust 收入上报配置.
        public BannerConfig Banner { get; set; } // 可选的单 Banner, 未配置时停用且不创建原生视图.
        public FirebaseConfig Firebase { get; set; } = new FirebaseConfig(); // SDK 托管的 Firebase App、Analytics、Remote Config 与 Crashlytics 配置.
        public AttributionConfig Attribution { get; set; } = new AttributionConfig(); // SDK 托管的归因初始化、属性映射与业务回调.
        public TimeSpan MaxInitializationTimeout { get; set; } = TimeSpan.FromSeconds(15); // 等待 MAX 初始化回调的最长时间, 小于等于零时关闭超时.
        public Action<AdSdkState> OnStateChanged { get; set; } // 初始化与平台就绪状态变化时由 SDK 回调的可选宿主入口.

        /// <summary>分别配置激励和插屏, 省略单元或传入空数组时停用对应格式.</summary>
        /// <param name="rewardedIds">激励单元数组, 下标 0 为基准.</param>
        /// <param name="interstitialIds">插屏单元数组, 下标 0 为基准.</param>
        /// <param name="rewardedBoundaries">激励梯度间的美元 eCPM 分界.</param>
        /// <param name="interstitialBoundaries">插屏梯度间的美元 eCPM 分界.</param>
        public AdsConfig(
            string[] rewardedIds = null,
            string[] interstitialIds = null, double[] rewardedBoundaries = null, double[] interstitialBoundaries = null)
        {
            RewardedIds = rewardedIds;
            InterstitialIds = interstitialIds;
            RewardedBoundaries = rewardedBoundaries;
            InterstitialBoundaries = interstitialBoundaries;
        }

        /// <summary>初始化时校验单元并冻结本次运行的流程配置.</summary>
        /// <returns>两种格式共享的流程配置.</returns>
        internal AdFlowConfig BuildFlowConfig()
        {
            return new AdFlowConfig(RewardedIds, InterstitialIds, RewardedBoundaries, InterstitialBoundaries,
                RewardedProbe, InterstitialProbe)
            {
                // AdsManager 先组装运行时, 到 MAX 就绪后的首载帧才允许读取国家并正式选档.
                WaitForFirstPreload = true,
                LowerOnLoadFailure = LowerOnLoadFailure,
                ModelContext = ReadContext,
                Diagnostics = Tracking
            };
        }

        /// <summary>为本次启动选择价格入口, 由两个格式共用同一个只读模型实例.</summary>
        /// <param name="flow">已完成单元校验的本次流程配置, 用来固定实际模型版本.</param>
        /// <param name="readAsset">在初始化线程读取内置资源的方法.</param>
        /// <returns>宿主预测函数、内置预测函数或模型不可用时的空值.</returns>
        internal AdTierModel ResolveModel(AdFlowConfig flow, Func<byte[]> readAsset)
        {
            // 显式注入沿用宿主的版本和异步语义. 两种格式均无有效梯度时无需读取模型资源.
            if (Model != null || flow.Interstitial?.PriceBoundaries == null && flow.Rewarded?.PriceBoundaries == null)
                return Model;

            try
            {
                // 先完整解析并绑定特征, 再把版本和预测函数一起交给 Flow. 推理期间只访问冻结输入.
                var model = EcpmModelReader.Read(readAsset());
                var predictor = new EcpmPredictor(model);
                flow.LocalModelVersion = model.Version;
                return input => Task.FromResult(predictor.Predict(input));
            }
            catch (Exception exception)
            {
                // 资源损坏仍然允许启动广告和采集, 后续由同一套常规选档逻辑决定末价或 Base.
                flow.LocalModelVersion = "UNKNOWN";
                AdsLog.Warn($"内置 eCPM 模型加载失败, 本次运行使用同格式末价或 Base. {exception}");
                return null;
            }
        }

        /// <summary>只在本轮确实需要推理时补充系统版本.</summary>
        /// <returns>宿主当前可见的数据副本.</returns>
        private AdModelContext ReadContext()
        {
            var context = ModelContext?.Invoke() ?? default;
#if UNITY_5_3_OR_NEWER
            context.OsVersion ??= UnityEngine.SystemInfo.operatingSystem;
#endif
            return context;
        }
    }
}
