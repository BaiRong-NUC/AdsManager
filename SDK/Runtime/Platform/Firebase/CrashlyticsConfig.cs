namespace LSFramework.Ads.Platform.Firebase
{
    /// <summary>Firebase Crashlytics 初始化选项.</summary>
    public sealed class CrashlyticsConfig
    {
        /// <summary>未捕获异常是否按致命错误上报, 默认沿用旧 SDK 的开启状态.</summary>
        public bool ReportUncaughtExceptionsAsFatal { get; set; } = true;

        /// <summary>复制初始化时冻结的 Crashlytics 配置.</summary>
        /// <returns>与宿主对象不再共享引用的配置副本.</returns>
        internal CrashlyticsConfig Clone()
        {
            return new CrashlyticsConfig
            {
                ReportUncaughtExceptionsAsFatal = this.ReportUncaughtExceptionsAsFatal
            };
        }
    }
}
