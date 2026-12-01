using System;
using LSFramework.Ads.Utils.Logging;

namespace LSFramework.Ads.Tests.AI.Test.Support
{
    internal static class TestAssert
    {
        /// <summary>检查测试预期, 条件失败时记录原因并抛出异常, 使测试进程以失败状态退出.</summary>
        /// <param name="condition">测试预期成立时为 true.</param>
        /// <param name="message">条件失败时写入日志并传递给异常的说明.</param>
        /// <exception cref="InvalidOperationException">测试预期未满足时抛出.</exception>
        internal static void That(bool condition, string message)
        {
            if (!condition)
            {
                AdsLog.Error($"断言失败：{message}");
                throw new InvalidOperationException(message);
            }
        }
    }
}
