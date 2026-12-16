namespace LSFramework.Ads.Flow.Show
{
    /// <summary>展示请求时由宿主传入的业务快照, 按值绑定到本次机会.</summary>
    public struct AdShowContext
    {
        public string LevelId { get; set; } // 关卡标识, 保留前导零.
        public string UnitId { get; set; } // 对局标识, 与广告单元无关.
        public string Flag { get; set; } // 关卡类型, 例如 normal 或 daily.
        public string RewardType { get; set; } // 本次激励的业务奖励类型, 例如 magic 或 slot, 不从版位推断.
    }
}
