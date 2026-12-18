using System;
using System.Collections.Generic;
using LSFramework.Ads.Platform.Contracts;

namespace LSFramework.Ads.Tests.AI.Test.Preload
{
    /// <summary>预加载测试里用的模拟广告平台. 记录核心发出的加载指令, 供测试核对请求次数和目标单元.</summary>
    internal sealed class RecordingAdLoader : IAdLoader
    {
        public bool ReturnsLoadId { get; init; } // 默认模拟 MAX 按格式和单元回调, 也可测试要求回传标识的平台.
        internal string LastLoadId { get; private set; } // 最近一次收到的加载标识, 供回调归属测试核对.

        /// <summary>按调用顺序保存已接收的加载指令. 每条记录对应一次请求, 加载结果由用例另行模拟.</summary>
        public List<(AdFormat Format, string AdUnitId)> Requests { get; } = new();

        /// <summary>测试设置此异常可模拟平台无法发出请求, 清空后可模拟平台恢复.</summary>
        public Exception LoadFailure { private get; set; }

        /// <summary>测试可指定在 Load 返回前回传的结果, 模拟平台同步回调.</summary>
        public Action<AdFormat, string> OnRequest { private get; set; }

        /// <summary>记录一次平台加载调用, 供测试单独模拟结果回调.</summary>
        /// <param name="format">核心指定的广告格式.</param>
        /// <param name="adUnitId">核心指定的广告单元 ID.</param>
        /// <param name="loadId">SDK 生成的加载标识, 模拟 MAX 时由库存保留.</param>
        public void Load(AdFormat format, string adUnitId, string loadId)
        {
            // 发不出请求时立即抛错, 这样异常用例能验证预加载器是否允许对同一单元重试.
            if (LoadFailure != null)
            {
                throw LoadFailure;
            }

            // 先记录平台接收了指令, 再按用例选择立即回调或等待手动回调, 使嵌套请求也按实际顺序记录.
            LastLoadId = loadId;
            Requests.Add((format, adUnitId));
            OnRequest?.Invoke(format, adUnitId);
        }
    }
}
