using System;
using System.Collections.Generic;
using LSFramework.Ads.Contracts;

namespace LSFramework.Ads.Tests.AI.Test.Preload
{
    /// <summary>记录核心发出的加载指令, 供测试核对请求次数和目标单元.</summary>
    internal sealed class RecordingAdLoader : IAdLoader
    {
        public List<(AdFormat Format, string AdUnitId)> Requests { get; } = [];
        public Exception LoadFailure { private get; set; }

        /// <summary>记录一次平台加载调用, 供测试单独模拟结果回调.</summary>
        /// <param name="format">核心指定的广告格式.</param>
        /// <param name="adUnitId">核心指定的广告单元 ID.</param>
        public void Load(AdFormat format, string adUnitId)
        {
            if (LoadFailure != null)
            {
                throw LoadFailure;
            }

            Requests.Add((format, adUnitId));
        }
    }
}
