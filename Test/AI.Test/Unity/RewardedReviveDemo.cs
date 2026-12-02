#if UNITY_6000_0_OR_NEWER
using LSFramework.Ads.Host.Unity;
using UnityEngine;

namespace LSFramework.Ads.Tests.AI.Test.Unity
{
    /// <summary>挂在空场景的游戏对象上, 在 Game 视图中点击复活并核对回调次数.</summary>
    public sealed class RewardedReviveDemo : MonoBehaviour
    {
        private int _revives;
        private int _closes;
        private bool _waitingForClose;

        /// <summary>模拟游戏启动代码, 用两个模拟单元开始首轮预加载.</summary>
        private void Awake()
        {
            UnityAdsManager.Configure(new AdsConfig("demo-rewarded-target", "demo-rewarded-fallback"));
            UnityAdsManager.Init();
        }

        /// <summary>显示复活入口和交付次数, 等待广告期间避免重复点击.</summary>
        private void OnGUI()
        {
            // 按钮只在游戏没有等待当前广告关闭时可用.
            GUILayout.BeginArea(new Rect(20, 20, 360, 160), GUI.skin.box);
            GUILayout.Label("模拟激励广告 / level_revive");
            GUI.enabled = !this._waitingForClose;
            if (GUILayout.Button("看广告复活"))
            {
                // 先锁住游戏入口, 未就绪导致的同步关闭也能正常解锁.
                this._waitingForClose = true;
                UnityAdsManager.TryShowRewarded("level_revive", OnReward, OnClose);
            }

            // 回调计数来自游戏侧, 连续两次成功可验证关闭后的库存补充.
            GUI.enabled = true;
            GUILayout.Label($"复活次数 {this._revives}    关闭次数 {this._closes}");
            GUILayout.EndArea();
        }

        /// <summary>收到奖励时为本次展示增加一次复活.</summary>
        private void OnReward()
        {
            this._revives++;
        }

        /// <summary>本次点击结束, 恢复游戏入口并记录关闭次数.</summary>
        private void OnClose()
        {
            this._waitingForClose = false;
            this._closes++;
        }
    }
}
#endif
