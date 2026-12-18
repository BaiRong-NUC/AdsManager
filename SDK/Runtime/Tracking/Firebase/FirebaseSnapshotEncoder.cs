using System.Collections.Generic;
using System.Globalization;
using System.Text;
using LSFramework.Ads.Tracking.Events;
using LSFramework.Ads.Utils.Logging;
using static LSFramework.Ads.Tracking.Firebase.FirebaseEventSink;

namespace LSFramework.Ads.Tracking.Firebase
{
    /// <summary>把同一次正式选档的冻结数据转换成 Firebase 标量, 版本与本地文件独立.</summary>
    internal static class FirebaseSnapshotEncoder
    {
        /// <summary>提取预测前的真实输入和两个时点的库存, 国家和格式由同键决策提供.</summary>
        /// <param name="data">已校验决策标识的正式选档事件.</param>
        /// <returns>最多 24 项的首版快照, 未知值省略.</returns>
        internal static Dictionary<string, object> Encode(AdEventData data)
        {
            // 输入状态描述是否构造了模型参数. 推理抛错或返回非法价格仍可能有完整输入.
            var before = data.PredictionInput;
            var input = before?.ModelInput;
            var row = new Dictionary<string, object>(24);
            Add(row, "decision_id", data.DecisionId);
            Add(row, "snapshot_version", 1L);
            Add(row, "model_version", data.DecisionSummary?.ModelVersion ?? before?.ModelVersion ?? "UNKNOWN");
            Add(row, "through_sequence", before?.ThroughSequence);
            Add(row, "input_status", InputStatus(before, data.SelectionReason));
            Add(row, "inventory_state", Inventory(before?.Candidates, data.Adopted?.Candidates));
            Add(row, "recent_shows", RecentShows(before));
            if (input == null)
                return row;

            // 按模型看到的类别和数值原样发送, 保留合法零值和缺失的区别.
            Add(row, "device_brand", input.DeviceBrand);
            Add(row, "os_version", input.OsVersion);
            Add(row, "language", input.Language);
            Add(row, "install_days", input.InstallDays);
            Add(row, "active_days_7d", input.ActiveDays7D);
            Add(row, "session_duration", input.SessionSeconds);
            Add(row, "play_time_today", input.TodayPlayTime);

            // 价格按有效收益排序, 展示计数包括尚未结算的确认展示.
            Add(row, "ecpm_lag_1", input.LastEcpm);
            Add(row, "ecpm_lag_2", input.SecondEcpm);
            Add(row, "ecpm_lag_3", input.ThirdEcpm);
            Add(row, "ecpm_mean_3", input.MeanLast3Ecpm);
            Add(row, "ecpm_mean_10", input.MeanLast10Ecpm);
            Add(row, "ecpm_std_10", input.StdLast10Ecpm);
            Add(row, "seconds_since_last_ad", input.SecondsSinceLast);
            Add(row, "session_ad_count", input.SessionAdCount);
            Add(row, "today_ad_count", input.TodayAdCount);
            Add(row, "history_ad_count", input.HistoryAdCount);
            return row;
        }

        /// <summary>区分跳过推理、读取失败、统计缺失和真实冷启动.</summary>
        /// <param name="before">选档前快照.</param>
        /// <param name="reason">正式采用目标时确定的原因.</param>
        /// <returns>训练端识别的输入状态.</returns>
        private static string InputStatus(AdDecisionSnapshot before, string reason)
        {
            if (before == null)
                return "unavailable";
            if (before.ModelInput == null)
                return reason == "PredictionFailed" ? "input_error" : "skipped";
            return before.ModelInput.HistoryAdCount.HasValue ? "ready" : "no_statistics";
        }

        /// <summary>按配置顺序将两次库存观测拼成一个字段, 任一段无效时整体省略.</summary>
        /// <param name="before">预测前的档位列表.</param>
        /// <param name="adopted">正式采用时的档位列表.</param>
        /// <returns>以竖线分隔的等长状态串, 不截掉尾部档位.</returns>
        private static string Inventory(AdCandidate[] before, AdCandidate[] adopted)
        {
            if (before == null || adopted == null || before.Length == 0)
                return null;

            // 每档两个字符, 两段加一个分隔符, 25 档会超过 100 字符.
            if (before.Length != adopted.Length || before.Length > 24)
            {
                AdsLog.Warn($"快照档位数不一致或过多, before={before.Length}, adopted={adopted.Length}, 省略库存.");
                return null;
            }
            var result = new StringBuilder(before.Length * 4 + 1);
            if (!AppendStates(result, before) || !AppendStates(result.Append('|'), adopted))
            {
                AdsLog.Warn("快照库存状态或档位顺序无效, 省略库存.");
                return null;
            }
            return result.ToString();
        }

        /// <summary>编码每档的状态与可请求、退避、禁用三个独立标记.</summary>
        /// <param name="result">同一轮两段状态的缓冲区.</param>
        /// <param name="candidates">按档位升序排列的单次观测.</param>
        /// <returns>所有档位都能用当前版本表示时为真.</returns>
        private static bool AppendStates(StringBuilder result, AdCandidate[] candidates)
        {
            for (var index = 0; index < candidates.Length; index++)
            {
                // 固定协议码, 避免业务枚举重排改变已上报数据的含义.
                var candidate = candidates[index];
                var state = candidate.State switch
                {
                    "Idle" => '0',
                    "Loading" => '1',
                    "Ready" => '2',
                    "Reserved" => '3',
                    _ => '?'
                };
                if (state == '?' || candidate.Tier != index + 1)
                    return false;

                // 标志位最多为 7, 用单个十六进制字符保留全部组合.
                var flags = (candidate.CanRequest ? 1 : 0) | (candidate.IsRetrying ? 2 : 0) | (candidate.IsDisabled ? 4 : 0);
                result.Append(state).Append((char)('0' + flags));
            }
            return true;
        }

        /// <summary>按确认顺序从新到旧编码最近三次展示, 待结算展示保留原位置.</summary>
        /// <param name="before">仅使用预测前可见的展示窗口.</param>
        /// <returns>每次展示的间隔毫秒、来源和结算标志, 已知空窗口写 none.</returns>
        private static string RecentShows(AdDecisionSnapshot before)
        {
            var shows = before?.RecentShows;
            if (shows == null)
                return null;
            if (shows.Length == 0)
                return "none";

            // 时间回拨时无法确定窗口跨度, 省略整段以防剩余记录被误判为连续展示.
            var entries = new string[shows.Length];
            var latest = before.CapturedUtcMs;
            for (var index = 0; index < shows.Length; index++)
            {
                var show = shows[index];
                if (show.DisplayedUtcMs < 0 || show.DisplayedUtcMs > latest)
                {
                    AdsLog.Warn("快照展示时间顺序异常, 省略近期展示.");
                    return null;
                }
                latest = show.DisplayedUtcMs;
                var age = before.CapturedUtcMs - show.DisplayedUtcMs;
                entries[index] = string.Format(CultureInfo.InvariantCulture, "{0},{1},{2}",
                    age, (int)show.Source, show.IsSettled ? 1 : 0);
            }
            return string.Join("|", entries);
        }
    }
}
