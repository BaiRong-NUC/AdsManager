using System;
using System.Collections.Generic;
using System.Threading;
using LSFramework.Ads.Platform.Contracts;
using LSFramework.Ads.Tests.AI.Test.Lifecycle;
using LSFramework.Ads.Tests.AI.Test.Unity;
using LSFramework.Ads.Tests.Support;
using LSFramework.Ads.Tracking.Firebase;

namespace LSFramework.Ads.Tests.AI.Test.Flow
{
    /// <summary>按真实启动顺序验证 Banner 首载、刷新、显隐和单次收益, 只向内存回放.</summary>
    internal static class BannerFlowTest
    {
        /// <summary>验证就绪后第五帧只创建一次, 提前显示、隐藏与加载交错时使用最后一次意图.</summary>
        internal static void StartAndVisibility()
        {
            // 禁用自动成功, 在 MAX 已经就绪且离预加载还剩一帧时提前请求显示.
            using var fixture = new InitializationFixture(config => config.Banner = new BannerConfig { AdUnitId = "bn" });
            fixture.Banner.AutoLoad = false;
            fixture.Start();
            fixture.Frames.Advance(14);
            var banner = fixture.Runtime.Banner;
            TestAssert.That(!banner.Show() && fixture.Banner.Creates == 0 && !banner.IsShowing,
                "未到第十五帧就提前创建或显示 Banner.");

            // 变更宿主原对象不能覆盖已冻结参数. 创建时已触发首载, 重复请求不得补发.
            fixture.Config.Banner.AdUnitId = "changed";
            fixture.Config.Banner.Width = 999;
            fixture.Frames.Advance(1);
            banner.Start();
            var actual = fixture.Banner.Config;
            TestAssert.That(fixture.Banner.Creates == 1 && fixture.Banner.Loads == 1 &&
                actual.AdUnitId == "bn" && actual.Width.Equals(330f) && banner.Height.Equals(100f) &&
                actual.Position == BannerPosition.BottomCenter && actual.BackgroundColor.Alpha.Equals(0f) &&
                actual.Placement == "MY_PLACEMENT" && banner.Show() && fixture.Banner.Shows == 0 &&
                fixture.Loader.Requests.Count == 2, "Banner 首载、冻结配置或全屏预加载数量错误.");

            // 等待加载时先取消, 回调到达后继续隐藏. 再次显示只提交一次, 重复隐藏只停止一次刷新.
            banner.Hide();
            fixture.Banner.Complete();
            TestAssert.That(!banner.IsShowing && !fixture.Banner.Refreshing, "迟到加载覆盖了已取消的显示意图.");
            TestAssert.That(banner.Show() && banner.Show() && banner.IsShowing && fixture.Banner.Shows == 1 &&
                fixture.Banner.Refreshing, "连续显示造成重复创建或刷新.");
            banner.Hide();
            banner.Hide();
            TestAssert.That(fixture.Banner.Hides == 1 && !fixture.Banner.Refreshing && !banner.IsShowing,
                "重复隐藏未保持幂等.");
        }

        /// <summary>验证同步创建失败、刷新失败、手动重试、显示异常与退出时清理.</summary>
        internal static void FailureIsolation()
        {
            // 创建失败的视图立即释放, 其他格式仍正常首载.
            using (var failed = new InitializationFixture(config => config.Banner = new BannerConfig { AdUnitId = "fail" }))
            {
                failed.Banner.FailCreation = true;
                failed.Start();
                failed.Frames.Advance(15);
                TestAssert.That(!failed.Runtime.Banner.Show() && failed.Loader.Requests.Count == 2 &&
                    failed.Banner.Disposals == 1, "创建失败影响全屏或遗留视图.");
            }

            // 本次配置覆盖位置、背景、尺寸和刷新选项. 同步加载完成也要等视图配置完再展示.
            using var fixture = new InitializationFixture(config => config.Banner = new BannerConfig
            {
                AdUnitId = "bn",
                Width = 420,
                Height = 60,
                BackgroundColor = new BannerColor(1, 0, 0, 0.5f),
                Position = BannerPosition.TopRight,
                AutoRefreshOnShow = false,
                Placement = "Top"
            });
            fixture.Start();
            var banner = fixture.Runtime.Banner;
            banner.Show();
            fixture.Frames.Advance(15);
            var actual = fixture.Banner.Config;
            TestAssert.That(banner.IsShowing && !fixture.Banner.Refreshing && actual.Placement == "Top" &&
                actual.Width.Equals(420f) && banner.Height.Equals(60f) && actual.Position == BannerPosition.TopRight &&
                actual.BackgroundColor.Red.Equals(1f) && actual.BackgroundColor.Green.Equals(0f) &&
                actual.BackgroundColor.Blue.Equals(0f) && actual.BackgroundColor.Alpha.Equals(0.5f), "未应用 Banner 覆盖参数或初次同步成功未展示.");

            // 刷新失败后重复点击只发一笔重试. 重试成功时模拟显示抛错, 下一次请求可以安全恢复.
            fixture.Banner.AutoLoad = false;
            fixture.Banner.Fail();
            TestAssert.That(!banner.IsShowing && banner.Show() && banner.Show() && fixture.Banner.Loads == 2,
                "加载失败后未隐藏或重试重复.");
            fixture.Banner.FailShow = true;
            fixture.Banner.Complete();
            TestAssert.That(!banner.IsShowing, "原生显示异常后仍保留可见状态.");
            fixture.Banner.FailShow = false;
            TestAssert.That(banner.Show(), "显示失败后未允许重试.");

            // 退出后迟到的加载、失败和显示请求都不能重新打开视图.
            fixture.Runtime.Dispose();
            fixture.Banner.Complete();
            fixture.Banner.Fail();
            TestAssert.That(!banner.Show() && !banner.IsShowing && fixture.Banner.Disposals == 1,
                "退出后 Banner 仍响应回调或重复释放.");
        }

        /// <summary>复现首载网络失败后页面持续等待的情况, 检查重试间隔、次数上限与手动恢复.</summary>
        internal static void NetworkRetry()
        {
            // 在首载回调之前请求显示. 不重复打开页面, 只推进模拟时钟触发网络重试.
            using var fixture = new InitializationFixture(config => config.Banner = new BannerConfig { AdUnitId = "bn" });
            fixture.Banner.AutoLoad = false;
            fixture.Start();
            fixture.Frames.Advance(15);
            var banner = fixture.Runtime.Banner;
            banner.Show();

            // 连续失败期间重复回调及刷新 HUD 都不能提前发单, 每个到期点只补发一次.
            foreach (var seconds in new[] { 2, 4, 8 })
            {
                var loads = fixture.Banner.Loads;
                fixture.Banner.Fail(network: true);
                fixture.Banner.Fail(network: true);
                fixture.Timeouts.AdvanceBy(TimeSpan.FromSeconds(seconds - 1));
                TestAssert.That(banner.Show() && !banner.IsShowing && fixture.Banner.Loads == loads,
                    $"Banner 在 {seconds} 秒退避到期前重复加载.");
                fixture.Timeouts.AdvanceBy(TimeSpan.FromSeconds(1));
                TestAssert.That(fixture.Banner.Loads == loads + 1, $"Banner 在 {seconds} 秒到期时未准确重试一次.");
            }

            // 第三次补发仍失败时停止自动请求, 新的显示请求可以恢复并开启原生刷新.
            fixture.Banner.Fail(network: true);
            fixture.Timeouts.AdvanceBy(TimeSpan.FromMinutes(1));
            TestAssert.That(fixture.Banner.Loads == 4, "Banner 网络故障超过三次自动重试上限.");
            fixture.Banner.AutoLoad = true;
            TestAssert.That(banner.Show() && fixture.Banner.Loads == 5 && banner.IsShowing && fixture.Banner.Refreshing,
                "重试耗尽后未能通过下一次显示请求恢复 Banner.");

            // 自动刷新失败时先停刷新, 成功后的新一轮从两秒开始, 无需再次请求显示.
            fixture.Banner.Fail(network: true);
            TestAssert.That(!banner.IsShowing && !fixture.Banner.Refreshing, "网络失败时仍在刷新 Banner.");
            fixture.Timeouts.AdvanceBy(TimeSpan.FromSeconds(2));
            TestAssert.That(fixture.Banner.Loads == 6 && banner.IsShowing && fixture.Banner.Refreshing,
                "Banner 网络恢复后没有自动重新显示.");
        }

        /// <summary>验证网络重试只服务当前显示意图, 在隐藏、迟到成功、退出时撤销.</summary>
        internal static void NetworkRetryCancellation()
        {
            // 未请求展示时首载遇到网络异常, 保持隐藏. 之后主动重试遇到普通失败也不自动补发.
            using var fixture = new InitializationFixture(config => config.Banner = new BannerConfig { AdUnitId = "bn" });
            fixture.Banner.AutoLoad = false;
            fixture.Start();
            fixture.Frames.Advance(15);
            var banner = fixture.Runtime.Banner;
            var wait = TimeSpan.FromSeconds(10);
            fixture.Banner.Fail(network: true);
            fixture.Timeouts.AdvanceBy(wait);
            TestAssert.That(fixture.Banner.Loads == 1, "未请求显示也自动重试了隐藏的 Banner.");
            banner.Show();
            fixture.Banner.Fail();
            fixture.Timeouts.AdvanceBy(wait);
            TestAssert.That(fixture.Banner.Loads == 2, "把普通 Banner 失败当成网络故障自动重试.");

            // 已安排重试后用户离开页面, 即使原视图还没有显示也必须取消计时器.
            banner.Show();
            fixture.Banner.Fail(network: true);
            banner.Hide();
            fixture.Timeouts.AdvanceBy(wait);
            TestAssert.That(!banner.IsShowing && fixture.Banner.Loads == 3, "隐藏后仍自动加载 Banner.");

            // 返回页面后在退避中收到成功回调, 采用本次成功, 避免到期后覆盖已展示的素材.
            banner.Show();
            fixture.Banner.Fail(network: true);
            fixture.Banner.Complete();
            fixture.Timeouts.AdvanceBy(wait);
            TestAssert.That(banner.IsShowing && fixture.Banner.Loads == 4 && fixture.Banner.Shows == 1,
                "成功回调没有取消等待中的 Banner 网络重试.");

            // 发生下一次刷新失败后立即退出, 保留模拟时钟验证旧视图不会再发单.
            fixture.Banner.Fail(network: true);
            fixture.Runtime.Dispose();
            fixture.Timeouts.AdvanceBy(wait);
            TestAssert.That(!banner.IsShowing && fixture.Banner.Loads == 4 && fixture.Banner.Disposals == 1,
                "退出后重试仍访问已销毁的 Banner.");
        }

        /// <summary>验证 Banner 只输出实际展示的单笔收益, 不进入模型、全屏决策和七点位关联链.</summary>
        internal static void RevenuePerRefresh()
        {
            // 捕获实际 Firebase 映射参数, 仅交给本地列表. 首次加载成功但未展示时忽略收入.
            var rows = new List<(string Name, IReadOnlyDictionary<string, object> Row)>();
            using var fixture = new InitializationFixture(config =>
            {
                // 夹具现在把全屏和 Banner 都交给同一出口. 本场景只启用 Banner, 保持收入断言独立.
                config.InterstitialIds = null;
                config.RewardedIds = null;
                config.Banner = new BannerConfig { AdUnitId = "bn" };
                config.Tracking.Sink = new FirebaseEventSink((name, row) => rows.Add((name, row)));
            });
            fixture.Start();
            fixture.Frames.Advance(15);
            fixture.Banner.Pay(0.1);
            var banner = fixture.Runtime.Banner;
            banner.Show();

            // 先发生无效金额、有效零值和重复收入. 显隐同一素材不能重新获得结算资格.
            fixture.Banner.Pay(double.NaN);
            fixture.Banner.Pay(-1);
            fixture.Banner.Pay(0);
            fixture.Banner.Pay(0.1);
            banner.Hide();
            banner.Show();
            fixture.Banner.Pay(0.1);

            // 刷新成功后再隐藏, 允许原始收入迟到一次. 释放后不再收到通知.
            fixture.Banner.Complete();
            banner.Hide();
            fixture.Banner.Pay(0.006);
            fixture.Runtime.Dispose();
            fixture.Banner.Pay(0.007);
            TestAssert.That(rows.Count == 2 && rows[0].Name == "ad_impression" && rows[0].Row["value"].Equals(0d) &&
                rows[1].Row["value"].Equals(0.006) && rows[1].Row["ad_format"].Equals("BANNER") &&
                rows[1].Row["ad_unit_name"].Equals("bn") && !rows[1].Row.ContainsKey("decision_id") &&
                !rows[1].Row.ContainsKey("ad_unique_id"), "Banner 重复计收、丢失零收入或伪造全屏关联键.");
        }

        /// <summary>从 AdsManager 公开入口覆盖禁用、非法尺寸、仅 Banner 以及释放后的调用.</summary>
        internal static void PublicEntry()
        {
            var previous = SynchronizationContext.Current;
            SynchronizationContext.SetSynchronizationContext(new GameContext());
            try
            {
                // 非法布局只停用 Banner, 有效配置可以单独运行, 不要求存在插屏或激励单元.
                foreach (var width in new[] { float.NaN, 330f })
                {
                    AdsManager.StopSimulation();
                    var config = new AdsConfig { Banner = new BannerConfig { AdUnitId = "one", Width = width } };
                    config.Tracking.LocalStatistics = false;
                    TestAssert.That(AdsManager.Init(config) && AdsManager.State.MaxReady, "Banner 配置影响平台初始化.");
                    var enabled = !float.IsNaN(width);
                    TestAssert.That(AdsManager.ShowBanner() == enabled && AdsManager.IsBannerShowing == enabled &&
                        AdsManager.BannerHeight.Equals(enabled ? 100f : 0f), "入口显隐或布局高度不符合配置.");
                    AdsManager.HideBanner();
                    TestAssert.That(!AdsManager.IsBannerShowing, "入口隐藏失败.");
                }
            }
            finally
            {
                // 退出时清理模拟视图和进程级绑定, 避免污染后续全屏测试.
                AdsManager.StopSimulation();
                SynchronizationContext.SetSynchronizationContext(previous);
            }
            TestAssert.That(!AdsManager.ShowBanner() && AdsManager.BannerHeight.Equals(0f), "退出后残留 Banner 状态.");
        }
    }
}
