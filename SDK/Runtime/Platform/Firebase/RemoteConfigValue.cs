using System;
using System.Globalization;

namespace LSFramework.Ads.Platform.Firebase
{
    /// <summary>Remote Config 单个键的字符串、整数、数值和布尔视图.</summary>
    public readonly struct RemoteConfigValue
    {
        private readonly string _stringValue; // Firebase 返回的字符串视图, 空值统一暴露为空字符串.
        private readonly long _longValue; // Firebase 返回的整数视图.
        private readonly double _doubleValue; // Firebase 返回的浮点视图.
        private readonly bool _booleanValue; // Firebase 返回的布尔视图.

        /// <summary>保存同一配置键的四种标量视图.</summary>
        /// <param name="stringValue">配置的字符串值.</param>
        /// <param name="longValue">配置的整数视图.</param>
        /// <param name="doubleValue">配置的浮点视图.</param>
        /// <param name="booleanValue">配置的布尔视图.</param>
        public RemoteConfigValue(string stringValue, long longValue, double doubleValue, bool booleanValue)
        {
            this._stringValue = stringValue;
            this._longValue = longValue;
            this._doubleValue = doubleValue;
            this._booleanValue = booleanValue;
        }

        /// <summary>区分平台未找到字段与明确提供的空字符串或零值.</summary>
        internal bool HasValue => this._stringValue != null;

        /// <summary>配置的字符串视图, 缺失时为空字符串.</summary>
        public string StringValue => this._stringValue ?? string.Empty;

        /// <summary>配置的整数视图, 缺失时为 0.</summary>
        public long LongValue => this._longValue;

        /// <summary>配置的浮点视图, 缺失时为 0.</summary>
        public double DoubleValue => this._doubleValue;

        /// <summary>配置的布尔视图, 缺失时为 false.</summary>
        public bool BooleanValue => this._booleanValue;

        /// <summary>把默认值字典中的对象转换为统一的四种标量视图.</summary>
        /// <param name="value">默认值字典中的原始值.</param>
        /// <returns>用于默认值回退快照的配置值.</returns>
        internal static RemoteConfigValue FromDefault(object value)
        {
            // 字符串和布尔值保留原始语义, 数值按不受区域设置影响的格式生成字符串视图.
            switch (value)
            {
                case null:
                    return default;
                case string text:
                    return new RemoteConfigValue(text, ParseLong(text), ParseDouble(text), ParseBoolean(text));
                case bool flag:
                    return new RemoteConfigValue(flag ? "true" : "false", flag ? 1L : 0L, flag ? 1d : 0d, flag);
                case sbyte number:
                    return FromNumber(number, number);
                case byte number:
                    return FromNumber(number, number);
                case short number:
                    return FromNumber(number, number);
                case ushort number:
                    return FromNumber(number, number);
                case int number:
                    return FromNumber(number, number);
                case uint number:
                    return FromNumber(number, number);
                case long number:
                    return FromNumber(number, number);
                case ulong number:
                    return new RemoteConfigValue(number.ToString(CultureInfo.InvariantCulture),
                        number <= long.MaxValue ? (long)number : 0L, number, number != 0);
                case float number:
                    return new RemoteConfigValue(number.ToString("R", CultureInfo.InvariantCulture), 0L, number, number != 0);
                case double number:
                    return new RemoteConfigValue(number.ToString("R", CultureInfo.InvariantCulture), 0L, number, number != 0);
                case decimal number:
                    return new RemoteConfigValue(number.ToString(CultureInfo.InvariantCulture), 0L, (double)number, number != 0);
                default:
                    return new RemoteConfigValue(value.ToString(), 0L, 0d, false);
            }
        }

        /// <summary>为整数型默认值同时填充字符串与精确整数视图.</summary>
        /// <param name="text">用于整数格式化的原始数值.</param>
        /// <param name="number">同时作为整数和浮点视图的数值.</param>
        /// <returns>包含统一字符串视图的配置值.</returns>
        private static RemoteConfigValue FromNumber(IFormattable text, long number)
        {
            return new RemoteConfigValue(text.ToString(null, CultureInfo.InvariantCulture), number, number, number != 0);
        }

        /// <summary>尝试按整数解析默认字符串.</summary>
        /// <param name="text">待解析文本.</param>
        /// <returns>可解析时为对应整数, 否则为 0.</returns>
        private static long ParseLong(string text)
        {
            return long.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out var value) ? value : 0L;
        }

        /// <summary>尝试按浮点数解析默认字符串.</summary>
        /// <param name="text">待解析文本.</param>
        /// <returns>可解析时为对应浮点数, 否则为 0.</returns>
        private static double ParseDouble(string text)
        {
            return double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var value) ? value : 0d;
        }

        /// <summary>按 Firebase 的布尔字符串口径解析, 无效值沿用调用方提供的回退值.</summary>
        /// <param name="text">平台或宿主提供的字符串值.</param>
        /// <param name="fallback">字段缺失或格式无效时的返回值.</param>
        /// <returns>配置中的布尔值或显式回退值.</returns>
        internal static bool ParseBoolean(string text, bool fallback = false)
        {
            switch (text?.Trim().ToLowerInvariant())
            {
                case "1":
                case "true":
                case "t":
                case "yes":
                case "y":
                case "on":
                    return true;
                case "0":
                case "false":
                case "f":
                case "no":
                case "n":
                case "off":
                    return false;
                default:
                    return fallback;
            }
        }
    }
}
