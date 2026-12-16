using System;
using System.Collections.Generic;
using LSFramework.Ads.Flow.Show;
using LSFramework.Ads.Platform.Contracts;

namespace LSFramework.Ads.Tests.AI.Test.Flow
{
    /// <summary>记录平台收到的每次展示, 用例可通过原会话模拟同步或迟到的 SDK 回调.</summary>
    internal sealed class RecordingAdPresenter : IAdPresenter
    {
        internal List<AdShowSession> Requests { get; } = new();
        internal Action<AdShowSession> OnShow { private get; set; }

        /// <summary>记录平台收到的会话后执行该场景指定的同步操作.</summary>
        /// <param name="session">核心交给平台的本次展示参数和回调入口.</param>
        public void Show(AdShowSession session)
        {
            // 先记录调用再模拟平台行为, 这样即使同步回调或抛错也能核对调用次数与顺序.
            Requests.Add(session);
            OnShow?.Invoke(session);
        }
    }
}
