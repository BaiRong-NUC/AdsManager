using System;
using LSFramework.Ads.Tests.AI.Test.Decision;
using LSFramework.Ads.Tests.AI.Test.Flow;
using LSFramework.Ads.Tests.AI.Test.Unity;
using LSFramework.Ads.Tests.AI.Test.Inventory;
using LSFramework.Ads.Tests.AI.Test.Lifecycle;
using LSFramework.Ads.Tests.AI.Test.Preload;
using LSFramework.Ads.Tests.AI.Test.Scheduling;
using LSFramework.Ads.Tests.AI.Test.Tracking;
using LSFramework.Ads.Tests.AI.Test.Statistics;
using LSFramework.Ads.Utils.Logging;

namespace LSFramework.Ads.Tests
{
    internal static class TestRunner
    {
        /// <summary>依次运行启用的广告用例. 用例抛出异常时, 测试进程以失败状态退出.</summary>
        /// <param name="args">训练端离线联调时使用 --export-sdk-events 和一个新的临时文件路径.</param>
        public static void Main(string[] args)
        {
            // Python 只需要一次受控回放的原始 Firebase 参数, 普通全量回归仍在内存检查相同场景.
            if (args is ["--export-sdk-events", var destination])
            {
                AdSdkEventsTest.Replay(destination);
                return;
            }

            // 先验证模拟时间和真实宿主投递, 再执行广告业务用例.
            Run("模拟计时", SchedulerTest.AdvanceManualClock);
            Run("宿主调度", SchedulerTest.DispatchOnHost);
            Run("调度退出", SchedulerTest.StopPendingTasks);

            // 先核对 SDK 统一初始化顺序和平台失败隔离, 后续业务用例复用同一生命周期.
            Run("初始化帧序", InitializationTest.FixedFrameOrder);
            Run("初始化调度异常与迟到任务", InitializationTest.FrameScheduleFailureDoesNotStall);
            Run("Firebase 失败隔离", InitializationTest.FirebaseFailureModesDoNotBlockSchedule);
            Run("Firebase 超时与迟到成功", InitializationTest.FirebaseTimeoutAndLateSuccess);
            // 真实托管入口先等 MAX, 再验证 Firebase 早到、迟到和授权变化时的首轮决策归属.
            Run("首轮选档等待 MAX 与国家码", StartupDecisionTest.ReadyBeforeLoad);
            Run("Firebase 迟到与首轮快照冻结", StartupDecisionTest.LateFirebase);
            Run("首轮决策授权与退出隔离", StartupDecisionTest.ConsentAndShutdown);
            Run("自定义出口与异步首轮预测", StartupDecisionTest.AsyncAndCustomSink);
            Run("Remote Config 成功与冻结配置", InitializationTest.RemoteConfigAppliesFrozenConfiguration);
            Run("Remote Config 失败回退", InitializationTest.RemoteConfigFetchFailureFallsBackOnce);
            Run("Remote Config 超时回退", InitializationTest.RemoteConfigTimeoutFallsBackOnce);
            Run("Remote Config 注册与读取失败隔离", InitializationTest.RemoteConfigFailureIsolation);
            Run("Remote Config 分阶段超时", InitializationTest.RemoteConfigTimeoutAtEachStage);
            Run("首次版本与用户属性", InitializationTest.FirstVersionPersistsAcrossRuns);
            Run("Adjust 失败隔离", InitializationTest.AttributionFailureModesDoNotBlockMax);
            Run("Adjust 属性映射与去重", InitializationTest.AttributionSyncsPropertiesAndDeduplicates);
            Run("Adjust 未就绪事件门禁", InitializationTest.AttributionEventWaitsForFirebaseAndDoesNotReplay);
            Run("格式配置独立降级", InitializationTest.InvalidUnitsStayLocal);
            Run("MAX 已初始化配置恢复", InitializationTest.RecoverInvalidExistingMax);
            Run("MAX 订阅期间同步就绪", ImmediateMaxPlatform.ReadyDuringSubscription);
            Run("MAX 复用配置", InitializationTest.MaxReuseUsesExistingConfiguration);
            Run("MAX 初始化超时与迟到成功", InitializationTest.MaxInitializationTimeoutAndLateSuccess);
            Run("MAX 失败回调与后续成功", InitializationTest.MaxFailedCallbackAllowsLaterSuccess);
            Run("初始化状态回调异常", InitializationTest.StateCallbackFailureDoesNotBlock);
            Run("初始化释放隔离", InitializationTest.DisposeStopsReentrantAndLateCallbacks);
            Run("归因业务事件去重与重试", InitializationTest.AttributionEventDeduplication);
            Run("Firebase 公共事件和属性出口", InitializationTest.SharedFirebaseOutput);
            Run("公开入口初始化与幂等", InitializationTest.PublicInitExposesStateAndIsIdempotent);

            // Banner 走独立的创建和显隐流程, 收益通过本地接收器核对.
            Run("Banner 创建与显隐", BannerFlowTest.StartAndVisibility);
            Run("Banner 失败、重试与释放", BannerFlowTest.FailureIsolation);
            Run("Banner 网络退避与恢复", BannerFlowTest.NetworkRetry);
            Run("Banner 网络重试取消与隔离", BannerFlowTest.NetworkRetryCancellation);
            Run("Banner 刷新与收入", BannerFlowTest.RevenuePerRefresh);
            Run("Banner 公开入口", BannerFlowTest.PublicEntry);
            Run("Taichi 阈值与旧余额", AdRevenueTest.ThresholdAndRestart);
            Run("全屏与 Banner 收入映射", AdRevenueTest.RevenueOutputs);
            Run("本地广告调用日志与阈值事件", AdRevenueTest.LocalAdReceipts);

            // 先核对 SDK 内的真实模型资源, 再执行推理和广告流程测试.
            Run("内置模型身份与结构", EcpmModelReaderTest.Bundled);
            Run("模型损坏和版本校验", EcpmModelReaderTest.Corrupted);
            Run("对称树条件和叶下标", EcpmModelTest.Score);
            Run("双格式模型输入投影", EcpmModelTest.Projection);
            Run("价格目标还原与实模预测", EcpmModelTest.Prices);
            Run("模型冷启动和结算回退", EcpmFallbackTest.Settlement);
            Run("模型异常与回退价归属", EcpmFallbackTest.Failures);
            Run("Python 交付样本和价格档位一致性", EcpmParityTest.Examples);
            Run("内置模型耗时与分配量", EcpmParityTest.Measure);

            // 在接入广告业务前独立验证事件身份、快照和投递隔离.
            Run("采集标识", AdTrackerTest.UniqueIds);
            Run("采集快照", AdTrackerTest.Snapshot);
            Run("采集异常隔离", AdTrackerTest.ReentrantFailure);
            Run("采集并发顺序", AdTrackerTest.ConcurrentOrder);
            Run("采集配置", AdTrackerTest.SinkConfiguration);

            // 通过真实业务入口验证加载关联, 包含异步决策、重试和跨轮库存.
            Run("双档采集", AdLoadTrackingTest.DualLoadAndRetry);
            Run("退避采集", AdLoadTrackingTest.RetryLimitAndExit);
            Run("跨轮库存采集", AdLoadTrackingTest.CrossRoundExpiration);
            Run("换档采集", AdLoadTrackingTest.ChangeTargetAndRecover);
            Run("同步回调采集", AdLoadTrackingTest.SynchronousCallbacks);
            Run("异步决策采集", AdLoadTrackingTest.DelayedDecision);
            Run("可选采集", AdLoadTrackingTest.OptionalTracking);
            Run("跨请求迟到回调", AdLoadIsolationTest.LateCallbacks);
            Run("MAX 同名单元回调归属", AdLoadIsolationTest.MaxCallbacks);
            Run("展示机会与迟到收益", AdOpportunityTest.AttributeRevenue);
            Run("跨国家库存与迟到激励收益", AdOpportunityTest.CrossCountryRevenue);
            Run("兜底原因与平台复核次数", AdOpportunityTest.FallbackChecks);
            Run("决策明细按需读取", AdLocalTrackingTest.SnapshotScope);
            Run("自动上报复用选档输入", AdLocalTrackingTest.StrategyScope);
            Run("地区代码与模型输入一致性", AdLocalTrackingTest.CountryInputs);
            Run("预测前历史与异步采用隔离", AdLocalTrackingTest.FreezePrediction);
            Run("重入选档与待分发收益截止序号", AdLocalTrackingTest.QueuedRevenueCutoff);
            Run("候选禁用与可请求状态", AdLocalTrackingTest.DisabledCandidate);
            Run("本地决策快照反读", AdLocalTrackingTest.ReadBack);
            Run("SDK 自动上报七个广告点位", AdProtocolTest.AllowedEvents);
            Run("发单决策与版本来源", AdProtocolTest.EventSources);
            Run("双格式快照完整字段与库存编码", AdLocalTrackingTest.CompactSnapshot);
            Run("快照缺失状态和发送隔离", AdLocalTrackingTest.SnapshotFailures);
            Run("跨实例加载与收益关联", AdProtocolTest.Attribute);
            Run("MAX 收益直报映射", AdProtocolTest.DirectRevenue);
            Run("连续失败与展示失败", AdProtocolTest.Failures);
            Run("竞价响应分片", AdProtocolTest.Encode);

            // 使用默认映射和本地接收器验证国家输入、跨轮兜底和未就绪时的失败归属.
            Run("多国选档摘要", AdProtocolTest.StrategyDecisions);
            Run("跨轮兜底机会", AdProtocolTest.FallbackOpportunity);
            Run("拦截和展示失败", AdProtocolTest.OpportunityFailures);

            // 验证本地统计与事件明细独立, 存储不可用时不丢失内存计数.
            Run("展示序列与跨日", AdStatisticsTest.LoadAndDisplay);
            Run("首版统计存档与三笔展示恢复", AdStatisticsTest.ConfirmedWindow);
            Run("无效统计存档重建", AdStatisticsTest.InvalidSnapshot);
            Run("统计恢复与异常隔离", AdStatisticsTest.Persistence);

            Run("库存", AdUnitInventoryTest.LateTargetLoadDoesNotChangeReservedFallback);
            Run("库存", AdInventoryTest.LoadCallbackFindsFallbackById);
            Run("预加载", AdPreloaderTest.PreloadRetriesOnlyAfterFailure);
            Run("预加载", AdPreloaderTest.LoadExceptionReleasesInventory);

            // 用模拟时间检查独立退避、换档和退出时旧任务的归属.
            Run("基准退避", AdLoadRetryTest.BaseDelayAndReset);
            Run("独立重试", AdLoadRetryTest.IndependentLimits);
            Run("兜底换档", AdLoadRetryTest.FallbackChangesTarget);
            Run("重试反馈", AdLoadRetryTest.SuccessfulRetryChangesBranch);
            Run("跨轮额度", AdLoadRetryTest.SameTargetNewRound);
            Run("跨轮退避", AdLoadRetryTest.SameTargetKeepsDeadline);
            Run("重试异常", AdLoadRetryTest.ExceptionAndInvalidUnit);
            Run("重试退出", AdLoadRetryTest.ExitCancelsBoth);

            // 用模拟时钟验证一分钟复核以及失效与展示、退避、退出交错的场景.
            Run("定时复核", AdExpirationTest.PeriodicCheck);
            Run("失效退避", AdExpirationTest.QueryAndRetry);
            Run("失效兜底", AdExpirationTest.FallbackBeforeRefill);
            Run("双档失效", AdExpirationTest.BothExpired);
            Run("库存替换", AdExpirationTest.ReplacedDuringQuery);
            Run("前台复核", AdExpirationTest.ForegroundAndExit);

            // 真实目标结果决定下一轮, 候选本身不会向平台发请求.
            Run("每轮只预测一次", AdPreloadFlowTest.OncePerRound);
            Run("双格式串行加载与回调重入", AdGradientFlowTest.SerialRequests);
            Run("梯度补货共用发单上限", AdGradientFlowTest.RefillLimit);
            Run("双格式就绪库存估值选择", AdGradientFlowTest.PreferValue);
            Run("退档和基准兜底归因", AdPreloadFlowTest.LowerAfterFailure);
            Run("迟到预测与退出", AdPreloadFlowTest.StaleResults);
            Run("十梯度价格分界", AdPreloadFlowTest.Bands);
            Run("美国插屏单元映射", AdProbeConfigTest.UsInterstitial);
            Run("上探开关与底价确认", AdProbeConfigTest.Eligibility);
            Run("连跌窗口与提档上限", AdProbePolicyTest.Candidate);
            Run("按格式滚动上探额度", AdProbePolicyTest.RollingLimit);
            Run("上探存档与重启恢复", AdProbePolicyTest.Restart);
            Run("上探真实发单登记", AdProbePolicyTest.RequestGate);
            Run("双格式先预测再上探与冻结后备档", AdProbePredictionTest.PriceBands);
            Run("等待预测后的窗口、授权及异常", AdProbePredictionTest.AwaitPrediction);
            Run("预测未返回时基准垫播和换轮", AdProbePredictionTest.StalePrediction);
            Run("上探两档失败及跨轮兜底", AdProbeFlowTest.FailedBothTiers);
            Run("上探恢复原常规档及实收归属", AdProbeFlowTest.NormalAfterProbe);
            Run("基准与结算前置条件", AdProbeFlowTest.SkipConditions);
            Run("双候选库存限制", AdProbeFlowTest.CandidateStock);
            Run("上探迟到库存复用", AdProbeFlowTest.ReuseLateStock);
            Run("上探在途及基准展示期间迟到终态", AdProbeFlowTest.BoundFallback);
            Run("上探过期与展示失败恢复", AdProbeFlowTest.Readiness);
            Run("上探到期与绑定会话隔离", AdProbeFlowTest.Lifetime);
            Run("异常回退基准", AdPreloadFlowTest.InvalidPrediction);
            Run("特征与历史恢复", AdPreloadFlowTest.RestoreLocalHistory);

            // 模拟玩家点击时的选档、平台复核和重复占用, 核对实际交给展示流程的 ID.
            Run("展示占用", AdShowReservationTest.TargetFailureReservesFallbackOnlyOnce);
            Run("展示占用", AdShowReservationTest.BothReadyPrefersTarget);
            Run("展示占用", AdShowReservationTest.ExpiredTargetUsesFallback);
            Run("展示占用", AdShowReservationTest.FailedReadinessQueryAllowsRetry);

            // 从占用走到平台展示, 验证复活版位、全屏互斥、奖励和各种结束路径.
            Run("展示流程", AdShowFlowTest.TargetFailureShowsFallbackForRevive);
            Run("展示流程", AdShowFlowTest.FullScreenBlocksSecondRequestBeforeReservation);
            Run("展示流程", AdShowFlowTest.ShowExceptionReleasesOnlyItsOwnSession);

            // 验证失败只恢复实际库存, 重复回调与调用异常不能干扰后续展示.
            Run("目标展示恢复", AdShowRecoveryTest.TargetFailureOnce);
            Run("兜底展示恢复", AdShowRecoveryTest.FallbackAndOtherFormat);
            Run("展示异常退避", AdShowRecoveryTest.ExceptionRetryAndReview);
            Run("展示恢复退出", AdShowRecoveryTest.ManualRefillAndExit);
            Run("关闭后抛错", AdShowRecoveryTest.ClosedBeforeThrow);

            // 通过宿主可用的流程入口验证目标加载失败后的兜底展示和关闭补货.
            Run("插屏与激励", AdFlowTest.InterstitialFailureReleasesRewarded);
            Run("可选格式与档位", AdFlowTest.OptionalFormatsAndLevels);

            // 从游戏公开入口逐步推进模拟平台, 核对未就绪点击和奖励前后的结束通知.
            Run("Unity 接入", UnityAdsManagerTest.ReviveOnMainThread);
            Run("宿主预览双格式库存", AdSdkHostTest.Readiness);
            Run("双格式展示互斥与提示后失效", AdSdkHostTest.ShowAfterPreview);
            Run("宿主点击、关闭和收入归属", AdSdkHostTest.ShowEvents);
            Run("MAX 单格式订阅与单元隔离", MaxCallbackTest.SingleFormat);
            // 激励结果在会话结束时只交付一次, 覆盖先隐藏后发奖、重复回调及退出时仍有等待任务.
            Run("公开入口激励结算与重入", AdSdkHostTest.RewardedResults);
            Run("MAX 隐藏后单帧补奖与提前关闭", MaxCallbackTest.RewardAfterHidden);
            Run("MAX 同版位激励回调隔离", MaxSessionIsolationTest.RepeatedPlacement);
            Run("MAX 同版位插屏迟到结算", MaxSessionIsolationTest.LateInterstitial);
            Run("MAX 激励等待异常与退出", MaxCallbackTest.RewardWaitLifecycle);
            Run("内置模型绑定与自定义覆盖", EcpmEntryTest.Binding);
            Run("公开入口双格式模型推理与重启", EcpmEntryTest.BothFormats);
            Run("公开入口内置模型待结算与迟到实收", EcpmEntryTest.PendingRevenue);
            Run("公开入口内置模型关闭统计", EcpmEntryTest.StatisticsDisabled);
            Run("公开入口美国插屏冷启动上探", AdProbeEntryTest.UsColdStart);
            Run("公开入口双格式互斥与独立开关", AdProbeEntryTest.DualFormat);
            Run("公开入口切换地区与重启冷却", AdProbeEntryTest.RegionAndRestart);
            Run("公开入口单激励到期与失败恢复", AdProbeEntryTest.RewardedOnly);
            Run("公开入口停用上探与手动恢复", AdProbeEntryTest.ManualRecovery);
            Run("公开入口异步预测与垫播换轮", AdSdkEntryTest.AsyncPrediction);
            Run("公开入口双格式串行退档与请求上限", AdSdkEntryTest.SerialFallback);
            Run("公开入口跨轮迟到梯度与实收归属", AdSdkEntryTest.LateGradient);
            Run("公开入口双库存估值与失效复核", AdSdkEntryTest.CompareReadyValues);
            Run("公开入口双格式跨日重启与滚动限次", AdSdkEntryTest.RollingLimits);
            Run("公开入口提前与迟到收益及未确认终态", AdSdkEntryTest.RevenueOrder);
            Run("公开入口内置模型双格式七点位", () => AdSdkEventsTest.Replay());
        }

        /// <summary>执行一个用例, 成功后记录用例名称.</summary>
        /// <param name="category">日志中显示的测试类别.</param>
        /// <param name="test">要执行的测试方法.</param>
        private static void Run(string category, Action test)
        {
            test();
            AdsLog.Info($"{category}测试通过：{test.Method.Name}");
        }
    }
}
