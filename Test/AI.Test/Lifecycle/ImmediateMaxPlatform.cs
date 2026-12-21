using System;
using LSFramework.Ads.Platform.Contracts;
using LSFramework.Ads.Platform.Max;
using LSFramework.Ads.Tests.Support;

namespace LSFramework.Ads.Tests.AI.Test.Lifecycle
{
    /// <summary>模拟订阅期间已经获得有效配置的平台, 覆盖静态 SDK 难以稳定重放的同步重入.</summary>
    internal sealed class ImmediateMaxPlatform : IMaxSdkPlatform
    {
        private int _subscriptions; // 实际绑定次数.
        private int _disposals; // 实际退订次数.

        /// <summary>同步通知成功后不应再次检查已知状态.</summary>
        public bool IsInitialized => throw new InvalidOperationException("成功回调后仍查询 MAX.");

        /// <summary>绑定时先同步报告成功, 再投递同一批次已排队的失败.</summary>
        /// <param name="initialized">当前运行时的通知入口.</param>
        public void Subscribe(Action<MaxSdkConfiguration> initialized)
        {
            this._subscriptions++;
            initialized(new MaxSdkConfiguration(true, "CA", AdConsentFlowGeography.Other, AdAppTrackingStatus.Unknown));
            initialized(null);
        }

        /// <summary>订阅完成已就绪, 不应再读取旧配置.</summary>
        /// <returns>不返回配置, 被调用即表示存在重复访问.</returns>
        public MaxSdkConfiguration GetConfiguration() => throw new InvalidOperationException("重复读取 MAX 配置.");

        /// <summary>订阅完成已就绪, 不应再调用初始化.</summary>
        public void Initialize() => throw new InvalidOperationException("重复初始化 MAX.");

        /// <summary>记录每次释放, 验证成功与退出不会重复退订.</summary>
        public void Dispose() => this._disposals++;

        /// <summary>验证订阅即返回结果时无需继续启动, 同批旧通知与重复启动均被隔离.</summary>
        internal static void ReadyDuringSubscription()
        {
            // 第一次调用在 Subscribe 内同步就绪, 生命周期必须先冻结配置再处理后续动作.
            var platform = new ImmediateMaxPlatform();
            var changes = 0;
            using (var lifecycle = new MaxSdkLifecycle(platform, TimeSpan.Zero))
            {
                lifecycle.Changed += () => changes++;
                lifecycle.Start();
                lifecycle.Start();
                TestAssert.That(lifecycle.IsReady && lifecycle.CountryCode == "CA" && lifecycle.Error == null,
                    "同步成功后仍被旧失败通知覆盖.");
            }

            // 成功时释放过的适配器, 宿主退出时不能再释放第二次.
            TestAssert.That(changes == 1 && platform._subscriptions == 1 && platform._disposals == 1,
                "同步成功后重复发布状态、订阅或释放平台.");
        }
    }
}
