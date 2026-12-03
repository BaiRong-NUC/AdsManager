using System;
using System.Collections.Generic;
using System.Threading;
using LSFramework.Ads.Configuration;
using LSFramework.Ads.Flow;
using LSFramework.Ads.Host.Unity;
using LSFramework.Ads.Tests.Support;

namespace LSFramework.Ads.Tests.AI.Test.Unity
{
    internal static class UnityAdsManagerTest
    {
        /// <summary>核对宿主和核心的旧构造调用写法, 以及反射绑定需要的可选参数元数据.</summary>
        internal static void LegacyConfigConstructorsKeepOptionalIds()
        {
            // 让编译器分别绑定省略参数、单数组、命名插屏和双数组这些已有调用.
            var ids = new[] { "unit" };
            _ = new AdsConfig();
            _ = new AdsConfig(ids);
            _ = new AdsConfig(interstitialIds: ids);
            _ = new AdsConfig(ids, ids);
            TestAssert.That(!new AdFlowConfig().HasEnabledFormats && new AdFlowConfig(ids).HasEnabledFormats &&
                new AdFlowConfig(interstitialIds: ids).HasEnabledFormats && new AdFlowConfig(ids, ids).HasEnabledFormats,
                "旧核心构造入口应按传入的数组启用格式.");

            // 绑定原双数组签名并像已有反射调用方一样省略两个实参, 要求二者仍可替换为 null.
            foreach (var type in new[] { typeof(AdsConfig), typeof(AdFlowConfig) })
            {
                var constructor = type.GetConstructor(new[] { typeof(string[]), typeof(string[]) })
                    ?? throw new InvalidOperationException($"{type.Name} 应保留双数组构造签名.");
                foreach (var parameter in constructor.GetParameters())
                {
                    TestAssert.That(parameter.IsOptional && parameter.HasDefaultValue && parameter.DefaultValue == null,
                        $"{type.Name} 的 {parameter.Name} 应保留可选的 null 默认值.");
                }

                var config = constructor.Invoke(new[] { Type.Missing, Type.Missing });
                TestAssert.That(type.IsInstanceOfType(config), $"{type.Name} 应支持通过 Type.Missing 构造默认配置.");
            }
        }

        /// <summary>从启动到关闭逐步投递模拟事件, 验证每次点击归属的游戏回调.</summary>
        internal static void ReviveOnMainThread()
        {
            // 用可单步推进的主线程队列运行宿主, 使加载、奖励和关闭分别处于可观察的状态.
            var original = SynchronizationContext.Current;
            var context = new GameContext();
            SynchronizationContext.SetSynchronizationContext(context);
            try
            {
                // 未初始化和加载中的点击各自立即结束. 重复初始化和预加载不能多排一次加载.
                var closes = 0;
                var rewards = 0;
                Action close = () => closes++;
                Action reward = () => rewards++;
                TestAssert.That(!UnityAdsManager.TryShowRewarded("revive", reward, close) && closes == 1, "未初始化应结束点击.");
                UnityAdsManager.Configure(new AdsConfig(
                    rewardedIds: new[] { "test-fallback", "test-target" },
                    interstitialIds: new[] { "inter-base", "inter-target" },
                    rewardedStartupMode: AdStartupPreloadMode.BaseAndHighest,
                    interstitialStartupMode: AdStartupPreloadMode.HighestOnly));
                TestAssert.That(UnityAdsManager.Init() && UnityAdsManager.Init(), "重复初始化应复用已启动的宿主.");
                TestAssert.That(context.PendingCount == 3, "宿主首轮应安排两个激励单元及一个插屏单元.");
                TestAssert.That(!UnityAdsManager.TryPreloadRewarded(), "首轮在途应合并重复预加载.");
                TestAssert.That(!UnityAdsManager.TryShowRewarded("revive", reward, close) && closes == 2, "尚未就绪应立即结束点击.");

                // 按入队顺序投递激励基准、激励最高档和插屏最高档的加载结果, 再展示已就绪的激励.
                context.Advance();
                context.Advance();
                context.Advance();
                TestAssert.That(UnityAdsManager.TryShowRewarded("revive", reward, close) && rewards == 0, "开始展示时应继续等候奖励.");

                // 奖励先到, 关闭前的再次点击仍需立即结束且不能发奖.
                context.Advance();
                TestAssert.That(rewards == 1 && closes == 2, "发奖后仍应等待本次展示关闭.");
                TestAssert.That(!UnityAdsManager.TryShowRewarded("again", reward, close) && closes == 3, "展示中重复点击应独立结束.");

                // 投递关闭和补货, 核对原会话独立结束, 新的展示可以再次交付完整奖励和关闭.
                context.Advance();
                TestAssert.That(closes == 4 && rewards == 1, "原会话应单独收到一次关闭.");
                context.Advance();
                TestAssert.That(UnityAdsManager.TryShowRewarded("revive", reward, close), "补货后应能再次展示.");
                context.Advance();
                context.Advance();
                TestAssert.That(rewards == 2 && closes == 5, "第二次展示也应各交付一次奖励和关闭.");
            }
            finally
            {
                // 恢复测试进程原有的调度上下文, 后续用例可继续使用自己的队列.
                SynchronizationContext.SetSynchronizationContext(original);
            }
        }

        private sealed class GameContext : SynchronizationContext
        {
            private readonly Queue<Action> _pending = new();

            /// <summary>等待主线程处理的模拟平台事件数.</summary>
            internal int PendingCount => this._pending.Count;

            /// <summary>记录一次异步投递, 等待测试推进主线程.</summary>
            /// <param name="d">要执行的回调.</param>
            /// <param name="state">传给回调的状态.</param>
            public override void Post(SendOrPostCallback d, object state)
            {
                this._pending.Enqueue(() => d(state));
            }

            /// <summary>执行队首事件, 保留此次执行期间新增的后续事件.</summary>
            internal void Advance()
            {
                this._pending.Dequeue().Invoke();
            }
        }
    }
}
