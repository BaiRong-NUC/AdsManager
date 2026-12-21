using System;

namespace LSFramework.Ads.Platform.Contracts
{
    /// <summary>Banner 屏幕锚点, 由平台实现映射到厂商枚举.</summary>
    public enum BannerPosition
    {
        TopLeft,
        TopCenter,
        TopRight,
        Centered,
        CenterLeft,
        CenterRight,
        BottomLeft,
        BottomCenter,
        BottomRight
    }

    /// <summary>平台无关的 RGBA 颜色. 每个分量范围为 0 至 1, 默认完全透明.</summary>
    public readonly struct BannerColor
    {
        public float Red { get; } // 红色分量.
        public float Green { get; } // 绿色分量.
        public float Blue { get; } // 蓝色分量.
        public float Alpha { get; } // 不透明度.

        /// <summary>平台要求四个通道都在闭区间 [0, 1] 内, 同时拒绝非有限值.</summary>
        internal bool IsValid => Red >= 0 && Red <= 1 && Green >= 0 && Green <= 1 &&
            Blue >= 0 && Blue <= 1 && Alpha >= 0 && Alpha <= 1;

        /// <summary>构造不可变的 Banner 背景色.</summary>
        /// <param name="red">红色分量.</param>
        /// <param name="green">绿色分量.</param>
        /// <param name="blue">蓝色分量.</param>
        /// <param name="alpha">不透明度.</param>
        public BannerColor(float red, float green, float blue, float alpha)
        {
            Red = red;
            Green = green;
            Blue = blue;
            Alpha = alpha;
        }
    }

    /// <summary>单个 Banner 的启动配置. 单元由宿主提供, 布局和刷新默认值与 Ant 旧版一致.</summary>
    public sealed class BannerConfig
    {
        public string AdUnitId { get; set; } // 当前构建平台的唯一 Banner 单元, 留空时停用.
        public BannerPosition Position { get; set; } = BannerPosition.BottomCenter; // 屏幕锚点.
        public float Width { get; set; } = 330f; // 传给 MAX 的宽度.
        public float Height { get; set; } = 100f; // 宿主界面预留高度, 实际广告高度由 MAX 决定.
        public string Placement { get; set; } = "MY_PLACEMENT"; // 独立于全屏业务版位的 Banner 版位.
        public BannerColor BackgroundColor { get; set; } // 背景默认透明.
        public bool AutoRefreshOnShow { get; set; } = true; // 只在展示期间自动刷新.

        /// <summary>视图尺寸、位置和颜色全部有效时才允许创建原生 Banner.</summary>
        internal bool IsValid => Width > 0 && Width <= float.MaxValue && Height > 0 && Height <= float.MaxValue &&
            Enum.IsDefined(typeof(BannerPosition), Position) && BackgroundColor.IsValid;

        /// <summary>冻结本轮的单元及 UI 参数, 宿主后续修改只影响下一轮.</summary>
        /// <returns>只包含值类型与只读字符串的独立副本.</returns>
        internal BannerConfig Clone() => (BannerConfig)MemberwiseClone();
    }
}
