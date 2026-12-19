using System;
using System.IO;
using LSFramework.Ads.Decision.Data;

namespace LSFramework.Ads.Decision.Model
{
    /// <summary>初始化时绑定模型列和 SDK 冻结输入, 每轮只投影入选的特征.</summary>
    internal sealed class EcpmPredictor
    {
        private readonly EcpmModel _model; // 两种格式共享的模型参数.
        private readonly Func<AdTierModelInput, double?>[] _numbers; // 按文件列序绑定的取值函数, 类别位置为空.

        /// <summary>按导出顺序绑定列, 在首轮推理之前拒绝未知字段或类型不一致的条件.</summary>
        /// <param name="model">通过文件结构检查的模型.</param>
        internal EcpmPredictor(EcpmModel model)
        {
            this._model = model;
            this._numbers = Array.ConvertAll(model.Features, Bind);
            if (Array.IndexOf(model.Features, "country") < 0 || Array.IndexOf(model.Features, "ad_format") < 0 ||
                Array.IndexOf(model.Features, "ecpm_lag_1") < 0)
                throw new InvalidDataException("模型必须包含地区、广告格式和上次实收价.");

            // 两个类别输入均从当前请求读取, 数值列只能做阈值判断.
            foreach (var tree in model.Trees)
            {
                foreach (var split in tree.Splits)
                {
                    var isCategory = this._numbers[split.Index] == null;
                    if (isCategory != (split.Category != null))
                        throw new InvalidDataException($"模型分裂类型与字段 {model.Features[split.Index]} 不一致.");
                }
            }
        }

        /// <summary>将训练端允许入模的数值列映射到 SDK 属性, 两个类别直接传递原文.</summary>
        /// <param name="name">模型文件中的训练字段名.</param>
        /// <returns>数值读取方法, 国家与格式返回空.</returns>
        private static Func<AdTierModelInput, double?> Bind(string name)
        {
            // 对齐 Prepare 的特征白名单. 宿主品牌、系统和语言仍由 19 项快照保留.
            return name switch
            {
                "country" => null,
                "ad_format" => null,
                "install_days" => input => input.InstallDays,
                "active_days_7d" => input => input.ActiveDays7D,
                "session_duration" => input => input.SessionSeconds,
                "play_time_today" => input => input.TodayPlayTime,
                "ecpm_lag_1" => input => input.LastEcpm,
                "ecpm_lag_2" => input => input.SecondEcpm,
                "ecpm_lag_3" => input => input.ThirdEcpm,
                "ecpm_mean_3" => input => input.MeanLast3Ecpm,
                "ecpm_mean_10" => input => input.MeanLast10Ecpm,
                "ecpm_std_10" => input => input.StdLast10Ecpm,
                "seconds_since_last_ad" => input => input.SecondsSinceLast,
                "session_ad_count" => input => input.SessionAdCount,
                "today_ad_count" => input => input.TodayAdCount,
                "history_ad_count" => input => input.HistoryAdCount,
                _ => throw new InvalidDataException($"模型包含未支持的特征 {name}.")
            };
        }

        /// <summary>从冻结的同格式输入预测下一次展示的美元 eCPM.</summary>
        /// <param name="input">同一时点读取的模型输入, 包含最近一笔已结算价格.</param>
        /// <returns>还原后的非负价格, 缺少历史或结果非有限时为空.</returns>
        internal double? Predict(AdTierModelInput input)
        {
            // 最新确认展示待结算时, 价格序列的第一项属于更早的展示. 交给选档流程使用末价回退.
            if (input.LatestPending || !(input.LastEcpm is { } last) || !(last >= 0 && last <= double.MaxValue))
                return null;
            var raw = Score(input);
            return Restore(this._model.Target, raw, last);
        }

        /// <summary>按导出的训练目标还原价格, 与 Training/Ecpm/Train/targets.py 保持同一口径.</summary>
        /// <param name="target">文件中记录的目标类型.</param>
        /// <param name="raw">所有树计算出的原始分数.</param>
        /// <param name="last">原始双精度末价, 单位为美元 eCPM.</param>
        /// <returns>有效价格下限为零, 无效计算结果为空.</returns>
        internal static double? Restore(string target, double raw, double last)
        {
            if (double.IsNaN(raw) || double.IsInfinity(raw))
                return null;

            // 变化量允许为负, 先用原精度相加再截断. 超出浮点范围的结果不能当作最低价.
            var price = target switch
            {
                "delta" => last + raw,
                "direct" => raw,
                "log" => Math.Exp(raw) - 1d,
                _ => throw new InvalidDataException($"无法还原目标 {target}.")
            };
            if (double.IsNaN(price) || double.IsInfinity(price))
                return null;
            return Math.Max(0d, price);
        }

        /// <summary>从已归一化的同轮快照计算原始分数, 并发推理各自使用独立栈空间.</summary>
        /// <param name="input">调用前已经固定的国家、格式与同格式统计.</param>
        /// <returns>尚未还原的模型输出.</returns>
        internal double Score(AdTierModelInput input)
        {
            var format = input.Format switch
            {
                AdFormat.INTER => nameof(AdFormat.INTER),
                AdFormat.REWARDED => nameof(AdFormat.REWARDED),
                _ => throw new ArgumentException("模型只支持插屏和激励.", nameof(input))
            };

            // 缺少第二、三笔价格时保留 NaN. 零价参与正常比较, 末价还原继续使用原始双精度值.
            Span<float> numbers = stackalloc float[this._numbers.Length];
            for (var index = 0; index < numbers.Length; index++)
            {
                var read = this._numbers[index];
                var number = read?.Invoke(input);
                if (number.HasValue && !(number >= 0 && number <= float.MaxValue))
                    throw new InvalidDataException($"模型输入 {this._model.Features[index]} 超出有效范围.");
                numbers[index] = (float)(number ?? double.NaN);
            }
            return this._model.Score(numbers, input.Country, format);
        }
    }
}
