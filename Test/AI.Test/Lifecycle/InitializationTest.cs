using System;
using System.Collections.Generic;
using System.Threading;
using LSFramework.Ads.Lifecycle;
using LSFramework.Ads.Platform.Attribution;
using LSFramework.Ads.Platform.Contracts;
using LSFramework.Ads.Platform.Firebase;
using LSFramework.Ads.Storage.KeyValue;
using LSFramework.Ads.Test.Simulated;
using LSFramework.Ads.Tests.AI.Test.Unity;
using LSFramework.Ads.Tests.Support;
using LSFramework.Ads.Tracking;
using LSFramework.Ads.Tracking.Firebase;

namespace LSFramework.Ads.Tests.AI.Test.Lifecycle
{
    /// <summary>验证 Firebase、Adjust 与 MAX 的固定帧顺序、失败隔离、迟到回调和公开初始化入口.</summary>
    internal static class InitializationTest
    {
        /// <summary>验证 Gate 后 0 帧 Firebase、+5 帧 Adjust、+10 帧 MAX 与 MAX 就绪后 +5 帧预加载.</summary>
        internal static void FixedFrameOrder()
        {
            // 初始状态: Firebase 依赖保持挂起, MAX 需要真正调用初始化并由用例手工完成回调.
            using var fixture = new InitializationFixture(config => config.Firebase.DependencyTimeout = TimeSpan.Zero);
            MaxSdk.Initialized = false;
            MaxSdk.AutoCompleteInitialization = false;
            fixture.Start();
            TestAssert.That(fixture.Firebase.DependencyCheckCalls == 1 && fixture.Attribution.InitializeCalls == 0 &&
                MaxSdk.InitializeCalls == 0 && MaxSdk.GetConfigurationCalls == 0 && fixture.Loader.Requests.Count == 0,
                "启动受理后应只发起 Firebase 依赖检查.");
            TestAssert.That(!fixture.Runtime.State.FirebaseReady && !fixture.Runtime.State.AttributionReady &&
                !fixture.Runtime.State.MaxReady, "初始状态不应提前标记任何平台就绪.");

            // 推进四帧后仍停留在 Firebase 阶段, Adjust 必须等到相对起点第 5 帧才启动.
            fixture.Frames.Advance(4);
            TestAssert.That(fixture.Attribution.InitializeCalls == 0 && MaxSdk.InitializeCalls == 0,
                "第 4 帧不应提前启动后续平台.");
            fixture.Frames.Advance(1);
            TestAssert.That(fixture.Attribution.InitializeCalls == 1 && fixture.Runtime.State.AttributionReady &&
                fixture.Attribution.ReceivedConfig.AppToken == "test-adjust-token" &&
                MaxSdk.InitializeCalls == 0 && fixture.Loader.Requests.Count == 0,
                "第 5 帧应只启动一次 Adjust 初始化.");

            // Adjust 后再等五帧才到累计第 10 帧, 此时 MAX 只应调用一次 InitializeSdk 并等待回调.
            fixture.Frames.Advance(4);
            TestAssert.That(MaxSdk.InitializeCalls == 0, "第 9 帧不应提前启动 MAX.");
            fixture.Frames.Advance(1);
            TestAssert.That(MaxSdk.InitializeCalls == 1 && MaxSdk.GetConfigurationCalls == 0 &&
                !fixture.Runtime.State.MaxReady && fixture.Loader.Requests.Count == 0,
                "第 10 帧应只发起一次 MAX 初始化.");

            // MAX 回调成功只发布就绪状态, 首轮全屏预加载仍需等待就绪后 5 帧延迟.
            MaxSdk.CompleteInitialization();
            TestAssert.That(fixture.Runtime.State.MaxReady && fixture.Runtime.State.CountryCode == "US" &&
                fixture.Runtime.State.ConsentFlowGeography == AdConsentFlowGeography.Other &&
                fixture.Runtime.State.AppTrackingStatus == AdAppTrackingStatus.Authorized &&
                fixture.Runtime.ActiveFlow == null && fixture.Loader.Requests.Count == 0,
                "MAX 回调后应先发布状态, 不立即预加载.");
            fixture.Frames.Advance(4);
            TestAssert.That(fixture.Loader.Requests.Count == 0 && fixture.Runtime.ActiveFlow == null,
                "MAX 就绪后第 4 帧不应开放预加载.");
            fixture.Frames.Advance(1);
            TestAssert.That(fixture.Runtime.ActiveFlow != null && fixture.Loader.Requests.Count == 2 &&
                fixture.Loader.Requests[0].AdUnitId == "rv-base" &&
                fixture.Loader.Requests[1].AdUnitId == "inter-base",
                "MAX 就绪后第 5 帧应开放流程并预加载已启用的两种格式.");

            // 继续推进帧和重复完成通知都不能重复初始化平台或再次发出预加载.
            fixture.Frames.Advance(20);
            MaxSdk.CompleteInitialization();
            TestAssert.That(fixture.Firebase.DependencyCheckCalls == 1 && fixture.Attribution.InitializeCalls == 1 &&
                MaxSdk.InitializeCalls == 1 && fixture.Loader.Requests.Count == 2,
                "初始化完成后的重复推进与通知应保持幂等.");
        }

        /// <summary>登记失败时顺序推进余下阶段, 调度器后来交付的原任务不能重复启动或预加载.</summary>
        internal static void FrameScheduleFailureDoesNotStall()
        {
            // 三个帧步骤都在保存回调后抛错, 模拟已排队但调用方无法获知是否登记成功的情况.
            using var fixture = new InitializationFixture();
            fixture.Frames.ThrowAfterEnqueue = true;
            MaxSdk.Initialized = false;
            fixture.Start();

            // 不能让 Init 已受理却永远等不到 MAX. 每个阶段各执行一次, 首轮各格式只发一单.
            TestAssert.That(fixture.Attribution.InitializeCalls == 1 && MaxSdk.InitializeCalls == 1 &&
                fixture.Runtime.ActiveFlow != null && fixture.Loader.Requests.Count == 2,
                "帧调度异常中断了归因、MAX 或预加载.");

            // 推进到足以跑完正常时序的时刻. 迟到回调不能再次安排后续步骤.
            fixture.Frames.ThrowAfterEnqueue = false;
            fixture.Frames.Advance(20);
            TestAssert.That(fixture.Attribution.InitializeCalls == 1 && MaxSdk.InitializeCalls == 1 &&
                fixture.Loader.Requests.Count == 2, "登记异常后的迟到任务重复执行.");
        }

        /// <summary>验证 Firebase 返回失败、同步抛错或缺失任务时仍按固定帧推进 Adjust 与 MAX.</summary>
        internal static void FirebaseFailureModesDoNotBlockSchedule()
        {
            foreach (var mode in new[] { "status", "throw", "null" })
            {
                // 每种失败模式都使用独立夹具, 只注入 Firebase 发起阶段的失败.
                using var fixture = new InitializationFixture(config => config.Firebase.DependencyTimeout = TimeSpan.Zero);
                if (mode == "status")
                    fixture.Firebase.SetDependencyResult(FirebaseDependencyStatus.Invalid);
                else if (mode == "throw")
                    fixture.Firebase.ThrowOnDependencyCheck = true;
                else
                    fixture.Firebase.ReturnNullDependencyTask = true;

                // Firebase 失败只记录错误, 不阻塞后续已排定的两个平台帧步骤.
                fixture.Start();
                TestAssert.That(fixture.Firebase.DependencyCheckCalls == 1 && !fixture.Runtime.State.FirebaseReady &&
                    !string.IsNullOrEmpty(fixture.Runtime.State.FirebaseError),
                    $"Firebase 失败未正确暴露错误, mode={mode}.");
                fixture.Frames.Advance(5);
                TestAssert.That(fixture.Attribution.InitializeCalls == 1 && fixture.Runtime.State.AttributionReady,
                    $"Firebase 失败阻塞了 Adjust, mode={mode}.");
                fixture.Frames.Advance(5);
                TestAssert.That(MaxSdk.GetConfigurationCalls == 1 && fixture.Runtime.State.MaxReady &&
                    !fixture.Runtime.State.FirebaseReady,
                    $"Firebase 失败阻塞了 MAX 或错误改变 Firebase 状态, mode={mode}.");
                fixture.Frames.Advance(5);
                TestAssert.That(fixture.Loader.Requests.Count == 2 && fixture.Firebase.SetDefaultsCalls == 0 &&
                    fixture.Firebase.FetchCalls == 0 && fixture.Firebase.ActivateCalls == 0,
                    $"Firebase 失败后仍应完成首轮预加载且不启动 Remote Config, mode={mode}.");
            }
        }

        /// <summary>验证 Firebase 超时后 Adjust、MAX 与预加载照常完成, 迟到成功只更新状态并继续基础配置.</summary>
        internal static void FirebaseTimeoutAndLateSuccess()
        {
            // 初始状态: Firebase 依赖挂起并设置 2 秒超时, 其他平台使用默认已初始化的 MAX.
            using var fixture = new InitializationFixture(config =>
            {
                config.Firebase.DependencyTimeout = TimeSpan.FromSeconds(2);
                config.Firebase.Crashlytics.ReportUncaughtExceptionsAsFatal = false;
                config.Firebase.InitialUserProperties = () => new Dictionary<string, string> { ["initial"] = "yes" };
                config.Firebase.RemoteConfig.Defaults = new Dictionary<string, object> { ["group"] = 3 };
            });
            fixture.Start();

            // 在依赖检查仍挂起时推进全部帧步骤, 验证超时前其他平台和预加载都不被阻塞.
            fixture.Frames.Advance(15);
            TestAssert.That(!fixture.Runtime.State.FirebaseReady && fixture.Runtime.State.FirebaseError == null &&
                fixture.Attribution.InitializeCalls == 1 && MaxSdk.GetConfigurationCalls == 1 &&
                fixture.Loader.Requests.Count == 2 && fixture.Firebase.SetDefaultsCalls == 0,
                "Firebase 挂起期间不应阻塞 Adjust、MAX 与预加载.");

            // 模拟时钟到期只记录依赖超时, 不撤销已完成的帧步骤.
            fixture.Timeouts.AdvanceBy(TimeSpan.FromSeconds(2));
            TestAssert.That(!fixture.Runtime.State.FirebaseReady &&
                !string.IsNullOrEmpty(fixture.Runtime.State.FirebaseError) &&
                fixture.Attribution.InitializeCalls == 1 && MaxSdk.GetConfigurationCalls == 1,
                "Firebase 超时应只更新失败原因.");

            // 迟到成功允许采集并补齐 Crashlytics、首次版本、初始属性与 Remote Config, 不重复初始化其他平台.
            fixture.Firebase.SetDependencyResult(FirebaseDependencyStatus.Available);
            TestAssert.That(fixture.Runtime.State.FirebaseReady && fixture.Runtime.State.RemoteConfigApplied,
                "Firebase 迟到成功未完成基础配置.");
            TestAssert.That(fixture.Runtime.State.FirebaseError == null && fixture.Runtime.State.RemoteConfigError == null &&
                fixture.Firebase.CrashlyticsSetCalls == 1 && !fixture.Firebase.CrashlyticsFatalEnabled &&
                fixture.Firebase.SetDefaultsCalls == 1 && fixture.Firebase.FetchCalls == 1 &&
                fixture.Firebase.ActivateCalls == 1, "Firebase 迟到成功后的配置步骤不完整.");
            TestAssert.That(fixture.Store.GetString("FirstVersion") == "1.0.0" &&
                fixture.Firebase.UserProperties["first_version"] == "1.0.0" &&
                fixture.Firebase.UserProperties["initial"] == "yes",
                "Firebase 迟到成功后未补齐首次版本或初始用户属性.");
            TestAssert.That(fixture.Firebase.DependencyCheckCalls == 1 && fixture.Attribution.InitializeCalls == 1 &&
                MaxSdk.GetConfigurationCalls == 1 && fixture.Loader.Requests.Count == 2,
                "Firebase 迟到成功不得重复初始化其他平台或重放预加载.");
        }

        /// <summary>验证 Remote Config 成功时冻结配置、同步字段属性并只通知一次业务回调.</summary>
        internal static void RemoteConfigAppliesFrozenConfiguration()
        {
            // 配置构造完成后再修改宿主集合, 运行时必须继续使用初始化时复制的值.
            var applied = new List<RemoteConfigSnapshot>();
            using var fixture = new InitializationFixture(config =>
            {
                config.Firebase.DependencyTimeout = TimeSpan.Zero;
                config.Firebase.RemoteConfig = new RemoteConfigConfig
                {
                    Defaults = new Dictionary<string, object>
                    {
                        ["ab_group"] = 1,
                        ["flag"] = false,
                        ["drop"] = "x"
                    },
                    CacheHours = 6,
                    FetchTimeout = TimeSpan.Zero,
                    Fields = new List<RemoteConfigField>
                    {
                        new RemoteConfigField
                        {
                            Key = "ab_group",
                            PropertyName = "ab_group_prop",
                            Normalize = value => value.LongValue > 0 ? "g" + value.LongValue : null
                        },
                        new RemoteConfigField { Key = "flag" },
                        new RemoteConfigField { Key = "drop", Normalize = _ => null },
                        new RemoteConfigField { Key = "remote_only", PropertyName = "remote_prop" }
                    },
                    OnApplied = applied.Add
                };
            });
            fixture.Config.Firebase.RemoteConfig.Defaults["ab_group"] = 99;
            fixture.Config.Firebase.RemoteConfig.Defaults["mutated"] = "bad";
            fixture.Config.Firebase.RemoteConfig.CacheHours = 99;
            fixture.Config.Firebase.RemoteConfig.Fields.Clear();
            fixture.Config.Firebase.RemoteConfig.OnApplied = null;

            // 提供已激活的远程值和同步依赖结果, 走正常拉取与字段归一化路径.
            fixture.Firebase.SetRemoteValue("ab_group", 3);
            fixture.Firebase.SetRemoteValue("flag", true);
            fixture.Firebase.SetRemoteValue("remote_only", "abc");
            fixture.Firebase.SetDependencyResult(FirebaseDependencyStatus.Available);
            fixture.Start();
            TestAssert.That(fixture.Runtime.State.RemoteConfigApplied,
                "Remote Config 未完成应用.");

            // 核对远程值、缓存时长和默认值副本都来自冻结配置, 宿主后续修改不影响本次结果.
            TestAssert.That(applied.Count == 1 && !applied[0].IsFallback && applied[0].FailureReason == null &&
                applied[0].GetLong("ab_group") == 3 && applied[0].GetBool("flag") &&
                applied[0].GetString("remote_only") == "abc" && !applied[0].ContainsKey("mutated"),
                "Remote Config 快照未使用远程值或读取了未冻结配置.");
            TestAssert.That(fixture.Firebase.LastCacheExpiration == TimeSpan.FromHours(6) &&
                fixture.Firebase.SetDefaultsCalls == 1 && fixture.Firebase.FetchCalls == 1 &&
                fixture.Firebase.ActivateCalls == 1 &&
                fixture.Firebase.LastDefaults["ab_group"].Equals(1) &&
                !fixture.Firebase.LastDefaults.ContainsKey("mutated"),
                "Remote Config 缓存时长、默认值或调用次数不符合预期.");

            // 按字段映射写入归一化后的属性, 跳过空归一化结果, 并发布无降级的就绪状态.
            TestAssert.That(fixture.Firebase.UserProperties["ab_group_prop"] == "g3" &&
                fixture.Firebase.UserProperties["flag"] == "true" &&
                fixture.Firebase.UserProperties["remote_prop"] == "abc" &&
                !fixture.Firebase.UserProperties.ContainsKey("drop") &&
                fixture.Runtime.State.RemoteConfigApplied && fixture.Runtime.State.RemoteConfigError == null,
                "Remote Config 字段映射、属性同步或状态不正确.");
        }

        /// <summary>验证 Remote Config 拉取失败时使用默认值、标记降级并只通知一次业务回调.</summary>
        internal static void RemoteConfigFetchFailureFallsBackOnce()
        {
            // 准备默认值字段映射与失败注入, 远程拉取应失败后直接生成默认值快照.
            var applied = new List<RemoteConfigSnapshot>();
            using var fixture = new InitializationFixture(config =>
            {
                config.Firebase.DependencyTimeout = TimeSpan.Zero;
                config.Firebase.RemoteConfig = new RemoteConfigConfig
                {
                    Defaults = new Dictionary<string, object>
                    {
                        ["ab_group"] = 2,
                        ["enabled"] = true
                    },
                    FetchTimeout = TimeSpan.Zero,
                    Fields = new List<RemoteConfigField>
                    {
                        new RemoteConfigField
                        {
                            Key = "ab_group",
                            PropertyName = "ab_group_prop",
                            Normalize = value => "g" + value.LongValue
                        }
                    },
                    OnApplied = applied.Add
                };
            });
            fixture.Firebase.FailFetch = true;
            fixture.Firebase.SetDependencyResult(FirebaseDependencyStatus.Available);
            fixture.Start();
            TestAssert.That(fixture.Runtime.State.RemoteConfigApplied,
                "Remote Config 失败后未回退默认值.");

            // 快照应给出确定的默认值、降级原因和映射属性, 拉取失败后不再尝试激活.
            TestAssert.That(applied.Count == 1 && applied[0].IsFallback &&
                !string.IsNullOrEmpty(applied[0].FailureReason) && applied[0].GetLong("ab_group") == 2 &&
                applied[0].GetBool("enabled") &&
                fixture.Firebase.SetDefaultsCalls == 1 && fixture.Firebase.FetchCalls == 1 &&
                fixture.Firebase.ActivateCalls == 0 &&
                fixture.Firebase.UserProperties["ab_group_prop"] == "g2" &&
                !fixture.Firebase.UserProperties.ContainsKey("enabled") &&
                !string.IsNullOrEmpty(fixture.Runtime.State.RemoteConfigError),
                "Remote Config 失败回退快照、属性或状态不正确.");

            // 继续推进模拟时间不应重复通知业务或重试本次拉取.
            fixture.Timeouts.AdvanceBy(TimeSpan.FromMinutes(1));
            TestAssert.That(applied.Count == 1 && fixture.Firebase.FetchCalls == 1,
                "Remote Config 失败后重复通知或重新拉取.");
        }

        /// <summary>验证 Remote Config 超时先应用默认值, 迟到完成不再次激活或通知业务.</summary>
        internal static void RemoteConfigTimeoutFallsBackOnce()
        {
            // 拉取任务保持挂起并设置 2 秒总超时.
            var applied = new List<RemoteConfigSnapshot>();
            using var fixture = new InitializationFixture(config =>
            {
                config.Firebase.DependencyTimeout = TimeSpan.Zero;
                config.Firebase.RemoteConfig = new RemoteConfigConfig
                {
                    Defaults = new Dictionary<string, object> { ["ab"] = 5 },
                    FetchTimeout = TimeSpan.FromSeconds(2),
                    Fields = new List<RemoteConfigField>
                    {
                        new RemoteConfigField
                        {
                            Key = "ab",
                            PropertyName = "ab_prop",
                            Normalize = value => "g" + value.LongValue
                        }
                    },
                    OnApplied = applied.Add
                };
            });
            fixture.Firebase.BlockFetch = true;
            fixture.Firebase.SetDependencyResult(FirebaseDependencyStatus.Available);
            fixture.Start();
            TestAssert.That(fixture.Firebase.FetchCalls == 1 && !fixture.Runtime.State.RemoteConfigApplied,
                "挂起的拉取不应提前应用远程配置.");

            // 超时只结束一次配置等待, 使用默认值并保留失败原因.
            fixture.Timeouts.AdvanceBy(TimeSpan.FromSeconds(2));
            TestAssert.That(applied.Count == 1 && applied[0].IsFallback &&
                applied[0].GetLong("ab") == 5 && fixture.Runtime.State.RemoteConfigApplied &&
                !string.IsNullOrEmpty(fixture.Runtime.State.RemoteConfigError) &&
                fixture.Firebase.UserProperties["ab_prop"] == "g5" &&
                fixture.Firebase.ActivateCalls == 0,
                "Remote Config 超时未回退默认值或生成降级状态.");

            // 让原拉取任务迟到完成, 本次等待已结束, 不得继续激活或再次回调.
            fixture.Firebase.ReleaseFetch();
            fixture.Timeouts.AdvanceBy(TimeSpan.FromSeconds(5));
            TestAssert.That(applied.Count == 1 && fixture.Firebase.ActivateCalls == 0,
                "Remote Config 超时后的迟到完成被重复应用.");
        }

        /// <summary>验证首次版本只写一次本地键和用户属性, 已存在时后续运行不覆盖.</summary>
        internal static void FirstVersionPersistsAcrossRuns()
        {
            // 首次运行应用版本 2.3.4, 同时核对 Crashlytics 开关和 Firebase 初始用户属性.
            var store = new MemoryKeyValueStore();
            using (var first = new InitializationFixture(config =>
            {
                config.Firebase.DependencyTimeout = TimeSpan.Zero;
                config.Firebase.Crashlytics.ReportUncaughtExceptionsAsFatal = false;
                config.Firebase.InitialUserProperties = () =>
                    new Dictionary<string, string> { ["sound"] = "on" };
            }, store))
            {
                first.Firebase.ApplicationVersion = "2.3.4";
                first.Firebase.SetDependencyResult(FirebaseDependencyStatus.Available);
                first.Start();
                TestAssert.That(first.Runtime.State.FirebaseReady && first.Runtime.State.RemoteConfigApplied,
                    "首次运行 Firebase 未完成基础配置.");
                TestAssert.That(store.GetString("FirstVersion") == "2.3.4" &&
                    first.Firebase.UserProperties["first_version"] == "2.3.4" &&
                    first.Firebase.UserProperties["sound"] == "on" &&
                    first.Firebase.CrashlyticsSetCalls == 1 && !first.Firebase.CrashlyticsFatalEnabled,
                    "首次版本、Crashlytics 或初始用户属性写入不正确.");
            }

            // 第二次运行使用新版本号但共享存储, 已存在的首次版本应保持不变且不再写入属性.
            using (var second = new InitializationFixture(config => config.Firebase.DependencyTimeout = TimeSpan.Zero, store))
            {
                second.Firebase.ApplicationVersion = "9.9.9";
                second.Firebase.SetDependencyResult(FirebaseDependencyStatus.Available);
                second.Start();
                TestAssert.That(second.Runtime.State.RemoteConfigApplied,
                    "第二次运行 Firebase 未完成基础配置.");
                TestAssert.That(store.GetString("FirstVersion") == "2.3.4" &&
                    second.Firebase.PropertyWrites.Count == 0,
                    "已存在的首次版本被覆盖或重复写入属性.");
            }
        }

        /// <summary>验证 Adjust 缺少 Token 或初始化抛错时记录状态但不阻塞 MAX.</summary>
        internal static void AttributionFailureModesDoNotBlockMax()
        {
            foreach (var mode in new[] { "missing", "throw" })
            {
                // 缺少 Token 时不调用平台, 抛错模式则调用一次并记录初始化失败.
                using var fixture = new InitializationFixture(config =>
                {
                    config.Firebase.DependencyTimeout = TimeSpan.Zero;
                    if (mode == "missing")
                        config.Attribution.AppToken = null;
                });
                fixture.Firebase.SetDependencyResult(FirebaseDependencyStatus.Available);
                if (mode == "throw")
                    fixture.Attribution.ThrowOnInitialize = true;
                fixture.Start();
                fixture.Frames.Advance(5);
                var expectedCalls = mode == "missing" ? 0 : 1;
                TestAssert.That(fixture.Attribution.InitializeCalls == expectedCalls &&
                    fixture.Runtime.State.FirebaseReady && !fixture.Runtime.State.AttributionReady &&
                    !string.IsNullOrEmpty(fixture.Runtime.State.AttributionError),
                    $"Adjust 失败状态或初始化调用次数不正确, mode={mode}.");

                // 即使 Adjust 未就绪, 累计第 10 帧仍要复用 MAX 并在 MAX 就绪后 5 帧完成预加载.
                fixture.Frames.Advance(5);
                TestAssert.That(MaxSdk.GetConfigurationCalls == 1 && fixture.Runtime.State.MaxReady &&
                    fixture.Loader.Requests.Count == 0, $"Adjust 失败阻塞了 MAX, mode={mode}.");
                fixture.Frames.Advance(5);
                TestAssert.That(fixture.Loader.Requests.Count == 2,
                    $"Adjust 失败后 MAX 未触达首轮预加载, mode={mode}.");
            }
        }

        /// <summary>验证归因属性默认值、首次有效回调覆盖、事件参数以及重复回调去重.</summary>
        internal static void AttributionSyncsPropertiesAndDeduplicates()
        {
            // 配置 Firebase 与归因两组初始属性及多个字段绑定, 记录业务回调收到的快照.
            var callbacks = new List<AttributionInfo>();
            using var fixture = new InitializationFixture(config =>
            {
                config.Firebase.DependencyTimeout = TimeSpan.Zero;
                config.Firebase.InitialUserProperties = () =>
                    new Dictionary<string, string> { ["fb_initial"] = "fb" };
                config.Attribution.InitialUserProperties = () =>
                    new Dictionary<string, string> { ["adj_initial"] = "adj" };
                config.Attribution.UserPropertyBindings = new List<AttributionUserPropertyBinding>
                {
                    new AttributionUserPropertyBinding { PropertyName = "network", Field = AttributionField.Network },
                    new AttributionUserPropertyBinding { PropertyName = "campaign", Field = AttributionField.Campaign },
                    new AttributionUserPropertyBinding
                    {
                        PropertyName = "ad_group",
                        Field = AttributionField.Adgroup,
                        DefaultValue = "none"
                    },
                    new AttributionUserPropertyBinding
                    {
                        PropertyName = "cost_type",
                        Field = AttributionField.CostType,
                        DefaultValue = string.Empty
                    },
                    new AttributionUserPropertyBinding
                    {
                        PropertyName = "cost_currency",
                        Field = AttributionField.CostCurrency,
                        DefaultValue = string.Empty
                    },
                    new AttributionUserPropertyBinding { PropertyName = "cost_amount", Field = AttributionField.CostAmount }
                };
                config.Attribution.OnAttribution = info => callbacks.Add(info);
            });
            fixture.Firebase.SetDependencyResult(FirebaseDependencyStatus.Available);
            fixture.Start();
            TestAssert.That(fixture.Runtime.State.FirebaseReady && fixture.Runtime.State.RemoteConfigApplied,
                "Firebase 未在归因属性测试中完成就绪.");

            // Firebase 先于 Adjust 就绪时, 应写入两组初始属性以及未收到归因前的稳定默认值.
            TestAssert.That(fixture.Firebase.UserProperties["fb_initial"] == "fb" &&
                fixture.Firebase.UserProperties["adj_initial"] == "adj" &&
                fixture.Firebase.UserProperties["network"] == "null" &&
                fixture.Firebase.UserProperties["campaign"] == "null" &&
                fixture.Firebase.UserProperties["ad_group"] == "none" &&
                fixture.Firebase.UserProperties["cost_type"] == string.Empty &&
                fixture.Firebase.UserProperties["cost_currency"] == string.Empty &&
                fixture.Firebase.UserProperties["cost_amount"] == "null",
                "Firebase 就绪后未写入初始用户属性或归因默认值.");

            // 第 5 帧启动 Adjust 后投递首次非空归因, 业务回调收到独立快照且原对象后续修改不影响已交付内容.
            fixture.Frames.Advance(5);
            TestAssert.That(fixture.Runtime.State.AttributionReady && fixture.Attribution.InitializeCalls == 1,
                "Adjust 未在指定帧启动.");
            var attribution = new AttributionInfo
            {
                Network = "Google",
                Campaign = string.Empty,
                Adgroup = "group-1",
                CostType = "cpi",
                CostAmount = "1.25",
                CostCurrency = "USD"
            };
            fixture.Attribution.EmitAttribution(attribution);
            attribution.Network = "Mutated";
            TestAssert.That(callbacks.Count == 1 && callbacks[0].Network == "Google" &&
                callbacks[0].Adgroup == "group-1",
                "首次归因业务回调未收到独立快照.");

            // 首次归因覆盖绑定属性, 并按旧口径向 Firebase 出口发送一次 ls_adjust_callback.
            TestAssert.That(fixture.Firebase.UserProperties["network"] == "Google" &&
                fixture.Firebase.UserProperties["campaign"] == "null" &&
                fixture.Firebase.UserProperties["ad_group"] == "group-1" &&
                fixture.Firebase.UserProperties["cost_type"] == "cpi" &&
                fixture.Firebase.UserProperties["cost_currency"] == "USD" &&
                fixture.Firebase.UserProperties["cost_amount"] == "1.25",
                "首次归因未覆盖用户属性.");
            TestAssert.That(fixture.AttributionEvents.Count == 1 &&
                fixture.AttributionEvents[0].Name == "ls_adjust_callback",
                "首次归因未发送唯一一条 ls_adjust_callback.");
            var parameters = fixture.AttributionEvents[0].Parameters;
            TestAssert.That((string)parameters["network"] == "Google" &&
                (string)parameters["campaign"] == "null" &&
                (string)parameters["ad_group"] == "group-1" &&
                (string)parameters["creative"] == "null" &&
                (string)parameters["cost_type"] == "cpi" &&
                (string)parameters["cost_amount"] == "1.25" &&
                (string)parameters["cost_currency"] == "USD",
                "ls_adjust_callback 参数口径不正确.");

            // 重复归因、后续变化和空归因都必须忽略, 不再触发业务回调、事件或属性写入.
            var settledWrites = fixture.Firebase.PropertyWrites.Count;
            fixture.Attribution.EmitAttribution(new AttributionInfo { Network = "Other", Campaign = "Second" });
            fixture.Attribution.EmitAttribution(new AttributionInfo());
            fixture.Attribution.EmitAttribution(new AttributionInfo { TrackerToken = "duplicate" });
            TestAssert.That(callbacks.Count == 1 && fixture.AttributionEvents.Count == 1 &&
                fixture.Firebase.PropertyWrites.Count == settledWrites &&
                fixture.Firebase.UserProperties["network"] == "Google",
                "重复或空归因改变了首次归因结果.");
        }

        /// <summary>验证 Firebase 未就绪时归因事件丢弃不补发, 就绪后只同步当前属性.</summary>
        internal static void AttributionEventWaitsForFirebaseAndDoesNotReplay()
        {
            // Firebase 依赖保持挂起, Adjust 先在 +5 帧就绪并收到首次归因.
            var callbacks = new List<AttributionInfo>();
            using var fixture = new InitializationFixture(config =>
            {
                config.Firebase.DependencyTimeout = TimeSpan.Zero;
                config.Firebase.FirstVersion.PlayerPrefsKey = string.Empty;
                config.Attribution.UserPropertyBindings = new List<AttributionUserPropertyBinding>
                {
                    new AttributionUserPropertyBinding { PropertyName = "network", Field = AttributionField.Network }
                };
                config.Attribution.OnAttribution = info => callbacks.Add(info);
            });
            fixture.Start();
            fixture.Frames.Advance(5);
            TestAssert.That(fixture.Runtime.State.AttributionReady && !fixture.Runtime.State.FirebaseReady,
                "Adjust 应在 Firebase 未就绪时独立启动.");
            fixture.Attribution.EmitAttribution(new AttributionInfo { Network = "Google" });
            TestAssert.That(callbacks.Count == 1 && fixture.AttributionEvents.Count == 0 &&
                fixture.Firebase.PropertyWrites.Count == 0,
                "Firebase 未就绪时不应发送归因事件或写入用户属性.");

            // Firebase 迟到就绪后只按当前归因补写属性, 被门禁丢弃的归因事件不得补发.
            fixture.Firebase.SetDependencyResult(FirebaseDependencyStatus.Available);
            TestAssert.That(fixture.Runtime.State.FirebaseReady && fixture.Runtime.State.RemoteConfigApplied,
                "Firebase 未完成迟到就绪.");
            TestAssert.That(fixture.AttributionEvents.Count == 0 &&
                fixture.Firebase.PropertyWrites.Count == 1 &&
                fixture.Firebase.UserProperties["network"] == "Google",
                "Firebase 就绪后错误补发旧归因事件或未同步当前属性.");

            // 就绪后再次收到同进程重复归因仍应忽略, 不产生第二条事件或其他属性写入.
            fixture.Attribution.EmitAttribution(new AttributionInfo { Network = "Other" });
            TestAssert.That(callbacks.Count == 1 && fixture.AttributionEvents.Count == 0 &&
                fixture.Firebase.PropertyWrites.Count == 1,
                "Firebase 就绪后的重复归因未被去重.");
        }

        /// <summary>覆盖设置默认值失败、单键读取失败和已就绪回调内释放.</summary>
        internal static void RemoteConfigFailureIsolation()
        {
            // 默认值注册失败后, 远程端可能没有对应键. 使用冻结的默认值并保留失败原因.
            var applied = new List<RemoteConfigSnapshot>();
            using (var fixture = new InitializationFixture(config =>
            {
                config.Firebase.RemoteConfig.Defaults["group"] = 7;
                config.Firebase.RemoteConfig.OnApplied = applied.Add;
            }))
            {
                fixture.Firebase.FailDefaults = true;
                fixture.Firebase.SetDependencyResult(FirebaseDependencyStatus.Available);
                fixture.Start();
                TestAssert.That(applied.Count == 1 && applied[0].IsFallback && applied[0].GetLong("group") == 7 &&
                    fixture.Firebase.FetchCalls == 0 && !string.IsNullOrEmpty(fixture.Runtime.State.RemoteConfigError),
                    "注册失败时缺失的实验组被误读成 0 或未发布降级原因.");
            }

            // 只有一个键异常时, 同批次可用的零值和 false 仍应按远程值交付.
            applied.Clear();
            using (var fixture = new InitializationFixture(config =>
            {
                config.Firebase.RemoteConfig.Defaults["group"] = 7;
                config.Firebase.RemoteConfig.Defaults["zero"] = 3;
                config.Firebase.RemoteConfig.Defaults["flag"] = true;
                config.Firebase.RemoteConfig.Fields.Add(new RemoteConfigField { Key = "bad" });
                config.Firebase.RemoteConfig.OnApplied = applied.Add;
            }))
            {
                fixture.Firebase.InvalidKey = "group";
                fixture.Firebase.SetRemoteValue("zero", 0);
                fixture.Firebase.SetRemoteValue("flag", false);
                fixture.Firebase.SetRemoteValue("bad", "oops");
                fixture.Firebase.SetDependencyResult(FirebaseDependencyStatus.Available);
                fixture.Start();
                var snapshot = applied[0];
                TestAssert.That(applied.Count == 1 && snapshot.IsFallback && snapshot.GetLong("group") == 7 &&
                    snapshot.GetLong("zero", 9) == 0 && !snapshot.GetBool("flag", true) &&
                    snapshot.GetLong("bad", 8) == 8 && snapshot.GetDouble(null, 2).Equals(2d) && snapshot.GetBool("bad", true),
                    "单键回退丢失真实零值或没有遵守显式默认值.");
            }

            // 状态通知可以同步释放运行时. 退出后不得再调用同一轮的 OnApplied.
            applied.Clear();
            using var stopped = new InitializationFixture(
                config => config.Firebase.RemoteConfig.OnApplied = applied.Add,
                disposeWhen: state => state.RemoteConfigApplied);
            stopped.Firebase.SetDependencyResult(FirebaseDependencyStatus.Available);
            stopped.Start();
            stopped.Frames.Advance(15);
            TestAssert.That(applied.Count == 0 && stopped.Loader.Requests.Count == 0,
                "状态回调内退出后仍交付远程配置或启动库存.");
        }

        /// <summary>默认值和激活阶段挂起时也受同一总超时控制, 迟到完成不能重复交付.</summary>
        internal static void RemoteConfigTimeoutAtEachStage()
        {
            foreach (var waitForDefaults in new[] { true, false })
            {
                // 除指定步骤外均立即完成, 保证覆盖首尾两个等待点.
                var applied = new List<RemoteConfigSnapshot>();
                using var fixture = new InitializationFixture(config =>
                {
                    config.Firebase.RemoteConfig.Defaults["group"] = 7;
                    config.Firebase.RemoteConfig.FetchTimeout = TimeSpan.FromSeconds(1);
                    config.Firebase.RemoteConfig.OnApplied = applied.Add;
                });
                fixture.Firebase.BlockSetDefaults = waitForDefaults;
                fixture.Firebase.BlockActivate = !waitForDefaults;
                fixture.Firebase.SetDependencyResult(FirebaseDependencyStatus.Available);
                fixture.Start();
                TestAssert.That(applied.Count == 0, "挂起任务尚未到期就通知了业务.");

                // 超时先交付默认值, 再完成平台任务. 旧任务不能发起下一阶段或改写本轮快照.
                fixture.Timeouts.AdvanceBy(TimeSpan.FromSeconds(1));
                fixture.Firebase.ReleaseDefaults();
                fixture.Firebase.ReleaseActivate();
                TestAssert.That(applied.Count == 1 && applied[0].IsFallback && applied[0].GetLong("group") == 7 &&
                    fixture.Firebase.ActivateCalls == (waitForDefaults ? 0 : 1), "迟到任务改变已回退的 Remote Config.");
            }
        }

        /// <summary>验证 MAX 已初始化时复用配置并等待就绪后 5 帧再触发预加载.</summary>
        internal static void MaxReuseUsesExistingConfiguration()
        {
            // MAX 模拟为已初始化, 通过配置快照返回国家码、地理区域与 iOS ATT 状态.
            using var fixture = new InitializationFixture(config => config.Firebase.DependencyTimeout = TimeSpan.Zero);
            fixture.Firebase.SetDependencyResult(FirebaseDependencyStatus.Available);
            MaxSdk.CountryCode = "gb";
            MaxSdk.ConsentFlowGeography = MaxSdkBase.ConsentFlowUserGeography.Gdpr;
            MaxSdk.TrackingStatus = MaxSdkBase.AppTrackingStatus.Denied;
            fixture.Start();
            fixture.Frames.Advance(10);
            TestAssert.That(MaxSdk.GetConfigurationCalls == 1 && MaxSdk.InitializeCalls == 0 &&
                fixture.Runtime.State.MaxReady && fixture.Runtime.State.CountryCode == "GB" &&
                fixture.Runtime.State.ConsentFlowGeography == AdConsentFlowGeography.Gdpr &&
                fixture.Runtime.State.AppTrackingStatus == AdAppTrackingStatus.Denied &&
                MaxSdkCallbacks.OnSdkInitializedEvent == null,
                "MAX 已初始化时应复用配置且不重复订阅.");
            TestAssert.That(fixture.Loader.Requests.Count == 0,
                "MAX 复用就绪后不应立刻预加载.");

            // 就绪后仍需等待五个逻辑帧再开放流程与预加载.
            fixture.Frames.Advance(4);
            TestAssert.That(fixture.Loader.Requests.Count == 0 && fixture.Runtime.ActiveFlow == null,
                "MAX 复用后第 4 帧不应开放预加载.");
            fixture.Frames.Advance(1);
            TestAssert.That(fixture.Loader.Requests.Count == 2 && fixture.Runtime.ActiveFlow != null,
                "MAX 复用后第 5 帧未完成首轮预加载.");
            fixture.Frames.Advance(10);
            TestAssert.That(fixture.Loader.Requests.Count == 2 && MaxSdk.GetConfigurationCalls == 1,
                "MAX 复用后的后续步骤应保持幂等.");
        }

        /// <summary>验证 MAX 未初始化时超时记录错误, 迟到成功恢复环境快照并继续首轮预加载.</summary>
        internal static void MaxInitializationTimeoutAndLateSuccess()
        {
            // 配置三秒初始化超时, MAX 挂起回调并返回德国 GDPR 与 ATT 拒绝状态.
            using var fixture = new InitializationFixture(config =>
            {
                config.Firebase.DependencyTimeout = TimeSpan.Zero;
                config.MaxInitializationTimeout = TimeSpan.FromSeconds(3);
            });
            fixture.Firebase.SetDependencyResult(FirebaseDependencyStatus.Available);
            MaxSdk.Initialized = false;
            MaxSdk.AutoCompleteInitialization = false;
            MaxSdk.CountryCode = "DE";
            MaxSdk.ConsentFlowGeography = MaxSdkBase.ConsentFlowUserGeography.Gdpr;
            MaxSdk.TrackingStatus = MaxSdkBase.AppTrackingStatus.Denied;
            fixture.Start();
            fixture.Frames.Advance(10);
            TestAssert.That(MaxSdk.InitializeCalls == 1 && MaxSdk.GetConfigurationCalls == 0 &&
                !fixture.Runtime.State.MaxReady && fixture.Runtime.State.MaxError == null &&
                MaxSdkCallbacks.OnSdkInitializedEvent != null,
                "MAX 发起初始化后应等待回调并保留订阅.");

            // 超时只记录错误, 未就绪前即使帧继续推进也不能触发预加载.
            fixture.Timeouts.AdvanceBy(TimeSpan.FromSeconds(3));
            TestAssert.That(!fixture.Runtime.State.MaxReady &&
                !string.IsNullOrEmpty(fixture.Runtime.State.MaxError) &&
                fixture.Loader.Requests.Count == 0,
                "MAX 超时未记录失败原因.");
            fixture.Frames.Advance(20);
            TestAssert.That(fixture.Loader.Requests.Count == 0,
                "MAX 超时后错误触发了预加载.");

            // 迟到成功更新环境快照并解除订阅, 再等五帧才开放活动流程和首轮预加载.
            MaxSdk.CompleteInitialization();
            TestAssert.That(fixture.Runtime.State.MaxReady && fixture.Runtime.State.MaxError == null &&
                fixture.Runtime.State.CountryCode == "DE" &&
                fixture.Runtime.State.ConsentFlowGeography == AdConsentFlowGeography.Gdpr &&
                fixture.Runtime.State.AppTrackingStatus == AdAppTrackingStatus.Denied &&
                MaxSdkCallbacks.OnSdkInitializedEvent == null && fixture.Loader.Requests.Count == 0,
                "MAX 迟到成功未恢复状态或提前预加载.");
            fixture.Frames.Advance(4);
            TestAssert.That(fixture.Loader.Requests.Count == 0, "MAX 迟到成功后的第 4 帧不应预加载.");
            fixture.Frames.Advance(1);
            TestAssert.That(fixture.Loader.Requests.Count == 2 && MaxSdk.InitializeCalls == 1,
                "MAX 迟到成功后的第 5 帧未完成首轮预加载或重复初始化.");
        }

        /// <summary>验证 MAX 回调声明初始化失败时保留订阅, 后续成功回调能够恢复就绪.</summary>
        internal static void MaxFailedCallbackAllowsLaterSuccess()
        {
            // 首次回调携带初始化失败标记, 生命周期应只发布失败状态而不解除静态订阅.
            using var fixture = new InitializationFixture(config => config.Firebase.DependencyTimeout = TimeSpan.Zero);
            fixture.Firebase.SetDependencyResult(FirebaseDependencyStatus.Available);
            MaxSdk.Initialized = false;
            MaxSdk.AutoCompleteInitialization = false;
            MaxSdk.InitializationSucceeded = false;
            fixture.Start();
            fixture.Frames.Advance(10);
            MaxSdk.CompleteInitialization();
            TestAssert.That(MaxSdk.InitializeCalls == 1 && !fixture.Runtime.State.MaxReady &&
                !string.IsNullOrEmpty(fixture.Runtime.State.MaxError) &&
                MaxSdkCallbacks.OnSdkInitializedEvent != null,
                "MAX 失败回调未暴露错误或过早解除订阅.");

            // 同一订阅收到后续成功回调后应清除错误并正常完成就绪后五帧预加载.
            MaxSdk.InitializationSucceeded = true;
            MaxSdk.CompleteInitialization();
            TestAssert.That(fixture.Runtime.State.MaxReady && fixture.Runtime.State.MaxError == null &&
                MaxSdkCallbacks.OnSdkInitializedEvent == null,
                "MAX 后续成功回调未恢复就绪.");
            fixture.Frames.Advance(5);
            TestAssert.That(fixture.Loader.Requests.Count == 2 && fixture.Runtime.State.CountryCode == "US",
                "MAX 恢复就绪后未完成首轮预加载.");
        }

        /// <summary>验证宿主状态回调抛错不会中断初始化, 后续平台与预加载仍正常完成.</summary>
        internal static void StateCallbackFailureDoesNotBlock()
        {
            // 每个状态变化都记录快照并抛出异常, 运行时必须捕获并继续推进.
            var seen = new List<AdSdkState>();
            using var fixture = new InitializationFixture(config =>
            {
                config.Firebase.DependencyTimeout = TimeSpan.Zero;
                config.OnStateChanged = state =>
                {
                    seen.Add(state);
                    throw new InvalidOperationException("模拟状态回调异常.");
                };
            });
            fixture.Firebase.SetDependencyResult(FirebaseDependencyStatus.Available);
            fixture.Start();
            fixture.Frames.Advance(15);
            TestAssert.That(seen.Count >= 4 && seen.Exists(state => state.FirebaseReady) &&
                seen.Exists(state => state.RemoteConfigApplied) &&
                seen.Exists(state => state.AttributionReady) &&
                seen[seen.Count - 1].MaxReady && seen[seen.Count - 1].FirebaseReady &&
                seen[seen.Count - 1].AttributionReady && seen[seen.Count - 1].RemoteConfigApplied,
                "状态回调异常影响了初始化状态发布.");
            TestAssert.That(fixture.Loader.Requests.Count == 2 && fixture.Runtime.ActiveFlow != null &&
                MaxSdk.GetConfigurationCalls == 1,
                "状态回调异常中断了后续初始化或预加载.");
        }

        /// <summary>验证状态回调内释放运行时以及退出后的迟到平台回调均不再更新状态或触发预加载.</summary>
        internal static void DisposeStopsReentrantAndLateCallbacks()
        {
            // 第一部分: Firebase 首次状态回调同步释放运行时, 后续帧步骤与 Remote Config 都不得再启动.
            var reentrant = new InitializationFixture(
                config => config.Firebase.DependencyTimeout = TimeSpan.Zero,
                disposeWhen: state => state.FirebaseReady);
            reentrant.Firebase.SetDependencyResult(FirebaseDependencyStatus.Available);
            reentrant.Start();
            reentrant.Frames.Advance(20);
            TestAssert.That(reentrant.Attribution.InitializeCalls == 0 && MaxSdk.GetConfigurationCalls == 0 &&
                reentrant.Firebase.SetDefaultsCalls == 0 && reentrant.Loader.Requests.Count == 0,
                "状态回调内释放运行时后仍继续启动后续平台.");
            reentrant.Dispose();

            // 第二部分: 初始化进行到 MAX 挂起后显式释放, 再投递所有迟到成功和归因回调.
            var attributionCallbacks = new List<AttributionInfo>();
            using var fixture = new InitializationFixture(config =>
            {
                config.Firebase.DependencyTimeout = TimeSpan.FromSeconds(30);
                config.MaxInitializationTimeout = TimeSpan.FromSeconds(30);
                config.Attribution.OnAttribution = info => attributionCallbacks.Add(info);
            });
            MaxSdk.Initialized = false;
            MaxSdk.AutoCompleteInitialization = false;
            fixture.Start();
            fixture.Frames.Advance(10);
            TestAssert.That(fixture.Runtime.State.AttributionReady && !fixture.Runtime.State.MaxReady &&
                !fixture.Runtime.State.FirebaseReady && MaxSdkCallbacks.OnSdkInitializedEvent != null &&
                fixture.Attribution.InitializeCalls == 1 && MaxSdk.InitializeCalls == 1,
                "释放前初始化未进入预期的挂起状态.");
            fixture.Runtime.Dispose();
            TestAssert.That(MaxSdkCallbacks.OnSdkInitializedEvent == null,
                "释放运行时后未解除 MAX 静态订阅.");

            // 释放后迟到完成 Firebase 依赖、MAX 初始化、归因回调与全部计时器和帧任务.
            fixture.Firebase.SetDependencyResult(FirebaseDependencyStatus.Available);
            MaxSdk.CompleteInitialization();
            fixture.Attribution.EmitAttribution(new AttributionInfo { Network = "late" });
            fixture.Frames.Advance(20);
            fixture.Timeouts.AdvanceBy(TimeSpan.FromMinutes(1));
            TestAssert.That(fixture.Firebase.PropertyWrites.Count == 0 && fixture.Firebase.SetDefaultsCalls == 0 &&
                fixture.AttributionEvents.Count == 0 && attributionCallbacks.Count == 0 &&
                fixture.Loader.Requests.Count == 0 && !fixture.Runtime.State.FirebaseReady &&
                !fixture.Runtime.State.MaxReady,
                "释放运行时后的迟到回调仍更新状态或触发业务.");
        }

        /// <summary>非法梯度只影响当前格式, 验证公开启动链路仍能完成并准备有效库存.</summary>
        internal static void InvalidUnitsStayLocal()
        {
            foreach (var ids in new[] { new[] { "base", "tier", "tier" }, new[] { "base", "" }, new[] { "base", "base" } })
            {
                // 插屏含重复或空梯度, 激励单元完好. 首轮应保留两个 Base, 只使用有效的广告单元.
                using var fixture = new InitializationFixture(config => config.InterstitialIds = ids);
                fixture.Firebase.SetDependencyResult(FirebaseDependencyStatus.Available);
                fixture.Start();
                fixture.Frames.Advance(15);
                var units = fixture.Config.BuildFlowConfig().Interstitial;
                TestAssert.That(fixture.Runtime.State.FirebaseReady && fixture.Runtime.State.MaxReady &&
                    fixture.Loader.Requests.Count == 2 && fixture.Loader.Requests[1].AdUnitId == "base" &&
                    units.AdUnitIds.Count == 1 && units.PriceBoundaries == null && !units.CanProbe("US"),
                    "无效插屏梯度阻塞了整套初始化或错误启用了梯度.");
            }

            // Base 本身缺失时不能把下一档当作 Base, 也不能影响另一格式的正常启动.
            using var missing = new InitializationFixture(config => config.RewardedIds = [" ", "rv-high"]);
            missing.Start();
            missing.Frames.Advance(15);
            TestAssert.That(missing.Runtime.State.MaxReady && missing.Loader.Requests.Count == 1 &&
                missing.Loader.Requests[0].AdUnitId == "inter-base" && !missing.Runtime.ActiveFlow.TryPreloadRewarded(),
                "缺少激励 Base 时未单独停用激励.");
        }

        /// <summary>已有 MAX 实例暂时返回失败配置或读取异常时, 只等待后续成功并沿用原实例.</summary>
        internal static void RecoverInvalidExistingMax()
        {
            foreach (var throws in new[] { false, true })
            {
                // 平台已经初始化, 第一次取配置不成功. 不允许重复 InitializeSdk 或提前发单.
                using var fixture = new InitializationFixture();
                MaxSdk.InitializationSucceeded = false;
                MaxSdk.ThrowOnGetConfiguration = throws;
                fixture.Start();
                fixture.Frames.Advance(15);
                TestAssert.That(MaxSdk.InitializeCalls == 0 && !fixture.Runtime.State.MaxReady &&
                    fixture.Runtime.State.MaxError != null && fixture.Loader.Requests.Count == 0,
                    "无效的已初始化 MAX 配置导致重复启动或误加载.");

                // 之后同一回调恢复成功. 保留五帧延迟且只能发一次首批请求.
                MaxSdk.InitializationSucceeded = true;
                MaxSdk.CompleteInitialization();
                MaxSdk.CompleteInitialization();
                fixture.Frames.Advance(5);
                TestAssert.That(fixture.Runtime.State.MaxReady && fixture.Runtime.State.MaxError == null &&
                    MaxSdkCallbacks.OnSdkInitializedEvent == null && MaxSdk.InitializeCalls == 0 &&
                    fixture.Loader.Requests.Count == 2, "复用失败后丢失了有效回调或重复预加载.");
            }
        }

        /// <summary>验证业务事件独立于 Firebase 就绪并兼容旧存档, 首次提交失败时仅允许后续显式重试.</summary>
        internal static void AttributionEventDeduplication()
        {
            // 旧版本已经写过的通关标记不得覆盖, 新的关号使用同一个映射函数.
            var store = new MemoryKeyValueStore();
            store.SetString("adjust_event_sent_1", "1");
            var config = new AttributionConfig { AppToken = "test", ResolveEventToken = (_, level) => level.ToString() };
            var platform = new SimulatedAttributionPlatform();
            using (var runtime = new AttributionBootstrap(platform, config, store: store))
            {
                TestAssert.That(!runtime.TrackEvent("clear", 2), "平台就绪前提前发送事件.");
                runtime.Start();
                platform.FailEvent = true;
                TestAssert.That(!runtime.TrackEvent("clear", 2) && !store.HasKey("adjust_event_sent_2"),
                    "失败事件提前写入标记.");

                // 同一事件成功后再调用一次, 本轮和旧存档均应被去重.
                platform.FailEvent = false;
                TestAssert.That(runtime.TrackEvent("clear", 2) && !runtime.TrackEvent("clear", 2) &&
                    !runtime.TrackEvent("clear", 1) && platform.Tokens.Count == 1,
                    "事件重试失败或重复投递.");
            }

            // 第二次启动只有存储保留, 仍不得因为更换了运行时而重复提交.
            using var next = new AttributionBootstrap(platform, config, store: store);
            next.Start();
            TestAssert.That(!next.TrackEvent("clear", 2) && platform.Tokens.Count == 1,
                "跨次运行的归因事件标记失效.");
        }

        /// <summary>验证公共出口复用注入平台, 就绪前后和退出时均按当下条件处理.</summary>
        internal static void SharedFirebaseOutput()
        {
            // 绑定本地平台并模拟未就绪状态, 此时业务事件和属性都不能进入接收器.
            var platform = new SimulatedFirebasePlatform();
            var options = new AdTrackingOptions { CanSend = () => false };
            FirebaseReporter.Shared = new UnityFirebaseReporter(() => options.CanSend(), platform);
            try
            {
                FirebaseReporter.LogEvent("before");
                FirebaseReporter.SetUserProperty("language", "old");
                TestAssert.That(platform.Events.Count == 0 && platform.PropertyWrites.Count == 0,
                    "就绪前的调用被发送.");

                // 切换到就绪状态后只投递新事件, 显式零值不丢失. 无效名称和过滤异常均安全结束.
                options.CanSend = () => true;
                FirebaseReporter.LogEvent("after", new Dictionary<string, object> { ["value"] = 0d });
                FirebaseReporter.SetUserProperty("language", "zh");
                FirebaseReporter.LogEvent(new string('x', 41));
                options.CanSend = () => throw new InvalidOperationException("模拟过滤器异常.");
                FirebaseReporter.LogEvent("rejected");
                FirebaseReporter.SetUserProperty("language", "bad");
            }
            finally
            {
                FirebaseReporter.Shared = null;
            }

            // 释放后即使过滤条件再次允许, 也不得复用上一轮平台.
            options.CanSend = () => true;
            FirebaseReporter.LogEvent("late");
            TestAssert.That(platform.Events.Count == 1 && platform.Events[0].Name == "after" &&
                platform.Events[0].Parameters["value"].Equals(0d) && platform.PropertyWrites.Count == 1 &&
                platform.UserProperties["language"] == "zh", "公共出口补发了旧事件或错误投递属性.");
        }

        /// <summary>验证公开入口初始化幂等、状态快照可读且首轮只读取一次既有 MAX 配置.</summary>
        internal static void PublicInitExposesStateAndIsIdempotent()
        {
            // 使用隔离主线程上下文启动真实公开入口, 禁用本地文件和统计写入.
            AdsManager.StopSimulation();
            var original = SynchronizationContext.Current;
            var context = new GameContext();
            SynchronizationContext.SetSynchronizationContext(context);
            try
            {
                TestAssert.That(!AdsManager.State.FirebaseReady && !AdsManager.State.MaxReady,
                    "未初始化时公开状态应为空.");
                var config = new AdsConfig(
                    rewardedIds: new[] { "rv-base" },
                    interstitialIds: new[] { "inter-base" });
                config.Tracking.LocalStatistics = false;
                config.Tracking.LocalFiles = false;
                config.Tracking.Sink = new LifecycleNullEventSink();
                config.Attribution.AppToken = "test-token";
                TestAssert.That(AdsManager.Init(config), "主线程 Init 应受理启动请求.");
                var state = AdsManager.State;
                TestAssert.That(state.FirebaseReady && state.RemoteConfigApplied && state.AttributionReady &&
                    state.MaxReady && state.CountryCode == "US" &&
                    MaxSdk.GetConfigurationCalls == 1 && MaxSdk.InitializeCalls == 0,
                    "公开入口初始化状态或 MAX 复用结果不正确.");

                // 重复 Init 必须复用同一运行时, 不重复读取 MAX 配置或初始化平台.
                var replacement = new AdsConfig(interstitialIds: new[] { "other-base" });
                TestAssert.That(AdsManager.Init(replacement), "重复 Init 应返回已启动.");
                TestAssert.That(MaxSdk.GetConfigurationCalls == 1 && MaxSdk.InitializeCalls == 0 &&
                    AdsManager.State.CountryCode == "US",
                    "重复 Init 创建了第二份运行时或改变了状态.");
            }
            finally
            {
                // 恢复测试进程原有同步上下文, 清理静态入口与模拟平台状态.
                AdsManager.StopSimulation();
                SynchronizationContext.SetSynchronizationContext(original);
            }
        }
    }
}
