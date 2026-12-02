#if UNITY_EDITOR && UNITY_6000_0_OR_NEWER
using System;
using LSFramework.Ads.Host.Unity;
using LSFramework.Ads.Utils.Logging;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.SceneManagement;

namespace LSFramework.Ads.Tests.AI.Test.Unity.Editor
{
    /// <summary>供独立验证工程的 Unity batchmode 调用, 在真实主线程上核对激励复活和补货.</summary>
    public static class RewardedPlayModeTest
    {
        private const string RunKey = "AdsManager.RewardedPlayModeTest";
        private const string ScenePath = "Assets/RewardedRevive.unity";
        private static int _started;
        private static int _rewards;
        private static int _closes;

        /// <summary>在独立测试工程中准备可手动运行的复活场景, 再启动 Play Mode 验证.</summary>
        public static void Run()
        {
            // 首次执行时建立演示场景. 重跑时直接打开原场景以便复用用户的编辑器测试入口.
            if (AssetDatabase.LoadAssetAtPath<SceneAsset>(ScenePath) == null)
            {
                var scene = EditorSceneManager.NewScene(NewSceneSetup.DefaultGameObjects, NewSceneMode.Single);
                new GameObject("RewardedRevive").AddComponent<RewardedReviveDemo>();
                if (!EditorSceneManager.SaveScene(scene, ScenePath))
                {
                    throw new InvalidOperationException("无法保存复活测试场景.");
                }
            }

            EditorSceneManager.OpenScene(ScenePath, OpenSceneMode.Single);

            // SessionState 跨脚本域重载保留验证标记. 普通手动打开工程时不会执行或退出编辑器.
            SessionState.SetBool(RunKey, true);
            SessionState.SetFloat(RunKey + ".Deadline", (float)EditorApplication.timeSinceStartup + 60f);
            RegisterUpdate();
            // 等编辑器完成本轮资源导入和延迟初始化后再切换脚本域.
            EditorApplication.delayCall += EditorApplication.EnterPlaymode;
        }

        /// <summary>进入 Play Mode 重载脚本后重新订阅批处理检查.</summary>
        [InitializeOnLoadMethod]
        private static void RegisterUpdate()
        {
            if (SessionState.GetBool(RunKey, false))
            {
                EditorApplication.update -= Check;
                EditorApplication.update += Check;
            }
        }

        /// <summary>等待游戏主线程投递平台事件, 并检查两次展示之间的顺序和互斥.</summary>
        private static void Check()
        {
            try
            {
                // 限制整个批处理的等待时间, 回调未到或补货失败均应留下明确的失败结果.
                if (EditorApplication.timeSinceStartup > SessionState.GetFloat(RunKey + ".Deadline", 0f))
                {
                    throw new TimeoutException($"等待激励流程超时, 展示={_started}, 奖励={_rewards}, 关闭={_closes}.");
                }

                if (!EditorApplication.isPlaying || _started != _closes)
                {
                    return;
                }

                // 第二条完成后两次奖励和关闭均须到达, 才能判定首轮加载与关闭补货均通过.
                if (_closes == 2)
                {
                    if (_rewards != 2)
                    {
                        throw new InvalidOperationException("两次展示应分别收到一次奖励.");
                    }

                    AdsLog.Info("Play Mode 激励复活通过, 展示=2, 奖励=2, 关闭=2.");
                    Finish(0);
                    return;
                }

                // 未就绪点击的关闭同步到达. 只统计真正接受的展示, 其回调必须在后续调度到达.
                var previousCloses = _closes;
                if (!UnityAdsManager.TryShowRewarded("level_revive", () => _rewards++, () => _closes++))
                {
                    if (_closes != previousCloses + 1)
                    {
                        throw new InvalidOperationException("库存未就绪时应立即结束本次点击.");
                    }

                    _closes = previousCloses;
                    return;
                }

                // 同帧再点一次, 必须立即结束该次点击, 不能挤掉首个会话的奖励或关闭回调.
                _started++;
                var rejectedCloses = 0;
                if (UnityAdsManager.TryShowRewarded("duplicate", () => _rewards++, () => rejectedCloses++) || rejectedCloses != 1)
                {
                    throw new InvalidOperationException("重复点击应被拦截并立即收到一次关闭.");
                }
            }
            catch (Exception exception)
            {
                AdsLog.Error($"Play Mode 激励复活失败. {exception}");
                Finish(1);
            }
        }

        /// <summary>结束本次批处理, 避免手动打开同一工程时再次执行检查.</summary>
        /// <param name="exitCode">成功返回零, 失败返回非零.</param>
        private static void Finish(int exitCode)
        {
            EditorApplication.update -= Check;
            SessionState.EraseBool(RunKey);
            EditorApplication.Exit(exitCode);
        }
    }
}
#endif
