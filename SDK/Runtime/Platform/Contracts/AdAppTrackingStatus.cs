namespace LSFramework.Ads.Platform.Contracts
{
    /// <summary>平台返回的应用跟踪授权状态, 非 iOS 或未取得时保持 Unknown.</summary>
    public enum AdAppTrackingStatus
    {
        Unknown,
        Unavailable,
        NotDetermined,
        Restricted,
        Denied,
        Authorized
    }
}
