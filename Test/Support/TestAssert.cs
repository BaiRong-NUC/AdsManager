using System;
using LSFramework.Ads.Utils.Logging;

namespace LSFramework.Ads.Tests.Support
{
    internal static class TestAssert
    {
        /// <summary>要求指定操作抛出预期异常, 其他异常原样交给测试入口.</summary>
        /// <typeparam name="TException">预期异常类型.</typeparam>
        /// <param name="action">待验证的操作.</param>
        /// <param name="message">操作意外成功时的断言提示.</param>
        internal static void Throws<TException>(Action action, string message) where TException : Exception
        {
            try
            {
                action();
            }
            catch (TException)
            {
                // 本用例主动构造该异常, 捕获即证明保护生效.
                return;
            }
            throw new InvalidOperationException(message);
        }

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
