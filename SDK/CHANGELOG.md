# 更新记录

## 1.0.0

- 统一 Unity 入口为 `LSFramework.Ads.AdsManager.Init(config)`，替代 `UnityAdsManager.Configure` 和无参初始化。对局通过 `UpdateGameContext` 更新。
- 合并运行时程序集，按职责迁移接口。保留按格式存档和日志，默认启用本地统计及失败退档。
- Firebase 默认上报三项新增事件、原展示请求和更新后的展示收益。移除训练快照远程映射和单参数接收器，内部事件继续驱动本地历史。
