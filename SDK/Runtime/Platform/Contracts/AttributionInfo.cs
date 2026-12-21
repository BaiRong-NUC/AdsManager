namespace LSFramework.Ads.Platform.Contracts
{
    /// <summary>归因平台首次有效回调的厂商无关信息.</summary>
    public sealed class AttributionInfo
    {
        /// <summary>归因渠道 Tracker Token.</summary>
        public string TrackerToken { get; set; }

        /// <summary>归因渠道 Tracker 名称.</summary>
        public string TrackerName { get; set; }

        /// <summary>归因网络.</summary>
        public string Network { get; set; }

        /// <summary>推广活动.</summary>
        public string Campaign { get; set; }

        /// <summary>广告组.</summary>
        public string Adgroup { get; set; }

        /// <summary>创意.</summary>
        public string Creative { get; set; }

        /// <summary>点击标签.</summary>
        public string ClickLabel { get; set; }

        /// <summary>成本类型.</summary>
        public string CostType { get; set; }

        /// <summary>成本金额的字符串表示.</summary>
        public string CostAmount { get; set; }

        /// <summary>成本币种.</summary>
        public string CostCurrency { get; set; }

        /// <summary>读取标准字段的原始值.</summary>
        /// <param name="field">需要读取的归因字段.</param>
        /// <returns>字段值, 未提供时为空.</returns>
        internal string GetField(AttributionField field)
        {
            return field switch
            {
                AttributionField.TrackerToken => this.TrackerToken,
                AttributionField.TrackerName => this.TrackerName,
                AttributionField.Network => this.Network,
                AttributionField.Campaign => this.Campaign,
                AttributionField.Adgroup => this.Adgroup,
                AttributionField.Creative => this.Creative,
                AttributionField.ClickLabel => this.ClickLabel,
                AttributionField.CostType => this.CostType,
                AttributionField.CostAmount => this.CostAmount,
                AttributionField.CostCurrency => this.CostCurrency,
                _ => null
            };
        }

        /// <summary>复制归因回调快照, 防止平台后续修改原对象影响已分发结果.</summary>
        /// <returns>字段值完全相同的独立归因对象.</returns>
        internal AttributionInfo Clone()
        {
            return new AttributionInfo
            {
                TrackerToken = this.TrackerToken,
                TrackerName = this.TrackerName,
                Network = this.Network,
                Campaign = this.Campaign,
                Adgroup = this.Adgroup,
                Creative = this.Creative,
                ClickLabel = this.ClickLabel,
                CostType = this.CostType,
                CostAmount = this.CostAmount,
                CostCurrency = this.CostCurrency
            };
        }
    }
}
