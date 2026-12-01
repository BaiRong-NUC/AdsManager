using System;
using System.Collections.Generic;
using LSFramework.Ads.Contracts;

namespace LSFramework.Ads.Tests.AI.Test.Preload
{
    /// <summary>预加载测试里用的模拟广告平台. 记录核心发出的加载指令, 供测试核对请求次数和目标单元.</summary>
    internal sealed class RecordingAdLoader : IAdLoader
    {
        /// <summary>按调用顺序保存已接收的加载指令. 每条记录对应一次请求, 加载结果由用例另行模拟.</summary>
        public List<(AdFormat Format, string AdUnitId)> Requests { get; } = [];

        /// <summary>测试设置此异常可模拟平台无法发出请求, 清空后可模拟平台恢复.</summary>
        public Exception LoadFailure { private get; set; }

        /// <summary>记录一次平台加载调用, 供测试单独模拟结果回调.</summary>
        /// <param name="format">核心指定的广告格式.</param>
        /// <param name="adUnitId">核心指定的广告单元 ID.</param>
        public void Load(AdFormat format, string adUnitId)
        {
            // 发不出请求时立即抛错, 这样异常用例能验证预加载器是否允许对同一单元重试.
            if (LoadFailure != null)
            {
                throw LoadFailure;
            }

            // 只记录平台接收了指令. 回调时机由用例控制, 可以在回调前模拟重复预加载.
            Requests.Add((format, adUnitId));
        }
    }
}
