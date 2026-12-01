using System;
using System.Globalization;
using System.IO;
using System.Runtime.CompilerServices;

namespace LSFramework.Ads.Utils.Logging
{
    /// <summary>
    /// 各模块共用的日志入口. 统一记录 [AdsManager] 前缀、本地时间以及调用处的源码文件名和行号.
    /// </summary>
    public static class AdsLog
    {
        private const string Prefix = "[AdsManager] ";

        // 集中绑定各级日志的输出方式. Unity Console 自带级别标记, 普通控制台用文本标记警告和错误.
#if UNITY_5_3_OR_NEWER
        private static Action<string> WriteInfo { get; } = message => UnityEngine.Debug.Log(Prefix + message);
        private static Action<string> WriteWarning { get; } = message => UnityEngine.Debug.LogWarning(Prefix + message);
        private static Action<string> WriteError { get; } = message => UnityEngine.Debug.LogError(Prefix + message);
#else
        private static Action<string> WriteInfo { get; } = message => Console.WriteLine(Prefix + message);
        private static Action<string> WriteWarning { get; } = message => Console.Error.WriteLine(Prefix + "[WARN] " + message);
        private static Action<string> WriteError { get; } = message => Console.Error.WriteLine(Prefix + "[ERROR] " + message);
#endif

        /// <summary>打印普通运行信息, 例如发起加载或收到展示回调.</summary>
        /// <param name="message">本次操作或状态变化的说明.</param>
        /// <param name="filePath">编译器自动提供的调用处源码路径.</param>
        /// <param name="lineNumber">编译器自动提供的调用处行号.</param>
        public static void Info(string message, [CallerFilePath] string filePath = "", [CallerLineNumber] int lineNumber = 0)
        {
            WriteInfo(FormatMessage(message, filePath, lineNumber));
        }

        /// <summary>打印可恢复的异常情况, 例如加载超时后切换兜底单元.</summary>
        /// <param name="message">发生的问题以及接下来采取的处理.</param>
        /// <param name="filePath">编译器自动提供的调用处源码路径.</param>
        /// <param name="lineNumber">编译器自动提供的调用处行号.</param>
        public static void Warn(string message, [CallerFilePath] string filePath = "", [CallerLineNumber] int lineNumber = 0)
        {
            WriteWarning(FormatMessage(message, filePath, lineNumber));
        }

        /// <summary>打印导致当前操作失败的错误, 例如缺少必需的广告单元配置.</summary>
        /// <param name="message">失败原因及定位问题所需的上下文.</param>
        /// <param name="filePath">编译器自动提供的调用处源码路径.</param>
        /// <param name="lineNumber">编译器自动提供的调用处行号.</param>
        public static void Error(string message, [CallerFilePath] string filePath = "", [CallerLineNumber] int lineNumber = 0)
        {
            WriteError(FormatMessage(message, filePath, lineNumber));
        }

        /// <summary>为日志正文添加本地时间和调用位置, 供控制台和 Unity 共用.</summary>
        /// <param name="message">调用方传入的日志正文.</param>
        /// <param name="filePath">调用日志入口的源码路径.</param>
        /// <param name="lineNumber">调用日志入口时所在的源码行号.</param>
        /// <returns>包含毫秒级时间、文件名、行号和正文的日志文本.</returns>
        private static string FormatMessage(string message, string filePath, int lineNumber)
        {
            // 固定日期和时间格式, 方便对照同一设备上连续发生的请求和回调.
            var timestamp = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss.fff", CultureInfo.InvariantCulture);

            // 源码路径来自编译机器. 统一分隔符后取文件名, 使移动端也能正确处理 Windows 构建的路径.
            var fileName = Path.GetFileName(filePath?.Replace('\\', '/'));
            return $"[{timestamp}] [{fileName}:{lineNumber}] {message}";
        }
    }
}
