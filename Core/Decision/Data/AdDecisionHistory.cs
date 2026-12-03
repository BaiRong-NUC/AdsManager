namespace LSFramework.Ads.Decision.Data
{
    /// <summary>本地模型的输入快照. 推测只修改副本, 不会进入真实历史.</summary>
    public sealed class AdDecisionHistory
    {
        public int LastTarget { get; set; }
        public bool TargetAvailable { get; set; }
        public int LastLoadTarget { get; set; }
        public int LastRequestedTier { get; set; }
        public bool LastLoadSucceeded { get; set; }
        public int LastFailedTier { get; set; }
        public string FailureReason { get; set; }
        public int LastDisplayTarget { get; set; }
        public int LastDisplayedTier { get; set; }
        public int LastPaidTarget { get; set; }
        public int LastPaidTier { get; set; }
        public double LastRevenueUsd { get; set; }
        public double? LastEcpm { get; set; }
        public string LastPaidUnit { get; set; }
        public string LastPaidPlacement { get; set; }
        public string Network { get; set; }
        public string Precision { get; set; }

        /// <summary>复制标量和不可变字符串, 隔离异步推理期间的新反馈.</summary>
        /// <returns>用于一次推理或保存的独立快照.</returns>
        internal AdDecisionHistory Copy() => (AdDecisionHistory)MemberwiseClone();
    }
}
