namespace LSFramework.Ads.Decision.Data
{
    /// <summary>模型输出的档位编号, 从 1 开始. 更多档位按单元表顺序继续编号.</summary>
    public enum AdTier
    {
        Base = 1 // 唯一固定档位, 各价格梯度按配置依次编号为 2 至 N + 1.
    }
}
