#if UNITY_5_3_OR_NEWER
using System.Linq;
using System.Reflection;
using AntGame;
using AntGame.Sdk.Ads;
using AntGame.Sdk.IAP;
using AntGame.UI;
using Core.Economy;
using Core.GamePlay;
using GameKit.Framework;
using LongSuo.Log;
using LSFramework.Ads;
using UnityEngine;
using UnityEngine.UI;

public sealed partial class AntPlacementPlayback
{
    private static string[] _products; // 游戏在锁定商品表时实际注册的商品.
    private static string _purchase; // 当前从真实购买按钮到达计费层的商品.

    /// <summary>核对原生启动路径恢复本地权益, 再为各个展示场景准备未购买的测试玩家.</summary>
    private static void VerifyRestoredEntitlement()
    {
        // 启动器恢复旧钱包以后, 先查永久权益和活动秒数, 再单独撤销去广告以测试付费前行为.
        _step = "冷启动恢复钱包";
        var wallet = WalletService.Instance;
        Require(AntAdsService.HasRemoveAds && !IAPService.CanBuyRemoveAds && wallet.Get(CurrencyType.NoAds) == 1 &&
            PlayerPrefs.GetInt("RemoveAD") == 1 && !PlaybackPlatform.BannerVisible, "冷启动未恢复永久权益");
        Require(wallet.Get(CurrencyType.InfiniteLife) == 900, "冷启动丢失旧钱包的无限生命秒数");
        wallet.Set(CurrencyType.NoAds, 0);
        PlayerPrefs.DeleteKey("RemoveAD");
        Game.Save.Flush();
        Debug.Log("ANT_PLAY restore PASS cold start");
    }

    /// <summary>由独立工程代替商店初始化, 验证真实注册的商品清单.</summary>
    /// <param name="products">加载场景和动态按钮注册的全部商品.</param>
    public static void RegisterProducts(string[] products) => _products = products;

    /// <summary>代替商店的下单接口, 由本地回放控制发货或取消的时点.</summary>
    /// <param name="id">本次 UI 请求的商品键.</param>
    public static void CapturePurchase(string id)
    {
        Require(_purchase == null, "重复提交购买");
        _purchase = id;
    }

    /// <summary>从商店提交普通礼包与限时礼包, 验证关页后仍能按实际订单发奖.</summary>
    /// <returns>支付失败可重试且两类礼包均已交付时结束.</returns>
    private static async Awaitable VerifyShopDelivery()
    {
        var wallet = WalletService.Instance;
        foreach (var id in new[] { "small_bundle", "limited_bundle" })
        {
            // 普通礼包的第一次支付在关页后失败. 同一按钮重新打开时应可重试, 且余额不变.
            _step = "商店延迟交付 " + id;
            var shop = UiHub.Show<ShopView>();
            await Wait(0.7f);
            var product = shop.GetComponentsInChildren<IAPProductButton>(true).Single(item => item.ProductId == id);
            var button = Read<Button>(product, "_button");
            var coins = wallet.Get(CurrencyType.Coins);
            var speed = FastSpeedService.RemainingSeconds;
            var life = LifeService.InfiniteSeconds;
            if (id == "small_bundle")
            {
                Click(button);
                UiHub.Hide<ShopView>();
                Require(_purchase == id, "常规礼包未到达计费层");
                _purchase = null;
                BillingManager.Instance.OnPurchaseFailed(id);
                UiHub.Hide<IapFailView>();
                Require(!Read<bool>(product, "_subscribed") && wallet.Get(CurrencyType.Coins) == coins &&
                    LifeService.InfiniteSeconds == life && FastSpeedService.RemainingSeconds == speed,
                    "关页后失败仍在订阅或发放了奖励");
                UiHub.Show<ShopView>();
                await Wait(0.7f);
            }

            // 原订单仍在计费时, 另一个商品的迟到失败不能解除这笔购买. 再次点击也不能重复下单.
            Click(button);
            UiHub.Hide<ShopView>();
            BillingManager.Instance.OnPurchaseFailed("coin_1000");
            UiHub.Hide<IapFailView>();
            product.Buy();
            Require(_purchase == id && Read<bool>(product, "_awaitingDelivery"), "其他订单失败干扰了在途商品");
            BillingManager.Instance.onReceivedPurchaseCallback(new[] { _purchase });
            _purchase = null;

            // 测试时使用真实商店预制体, 只替换商店付款出口. 发货必须按分钟换算, 并释放已经隐藏的订阅.
            Require(!Read<bool>(product, "_subscribed") && wallet.Get(CurrencyType.Coins) == coins + product.CoinReward &&
                LifeService.InfiniteSeconds == life + product.LifeMinutes * 60 &&
                FastSpeedService.RemainingSeconds == speed + product.FastSpeedMinutes * 60 &&
                AntAdsService.HasRemoveAds == (id == "limited_bundle"), "商店隐藏后交付错误 " + id);
        }
        Debug.Log("ANT_PLAY shop PASS hidden delivery and per-product failure");
    }

    /// <summary>验证两种商品绑定、购买失败解锁、关页后发货、去广告权益和重启恢复.</summary>
    /// <returns>购买后跨关与用户主动选择的激励均已验证时结束.</returns>
    private static async Awaitable VerifyPurchases()
    {
        _step = "去广告购买";
        Require(_products != null && _products.Contains(IAPService.RemoveAdsProductId) &&
            _products.Contains(IAPService.RemoveAdsBundleProductId), "去广告商品未注册");

        // 先校验商店独立发货的礼包, 再为两款去广告商品恢复未购买状态, 不影响已经到账的时长和道具.
        await VerifyShopDelivery();
        WalletService.Instance.Set(CurrencyType.NoAds, 0);
        PlayerPrefs.DeleteKey("RemoveAD");
        Game.Save.Flush();
        // 经由主页去广告图案发起购买, 复核结算重返大厅后也只打开购买面板.
        var artwork = RemoveAdsEntry().GetComponentInChildren<Spine.Unity.SkeletonGraphic>();
        Click(artwork.GetComponentInParent<Button>());
        Require(UiHub.IsShown<RemoveAdsView>() && !UiHub.IsShown<TreetopView>(), "去广告图标误开其他活动");
        await Wait(0.5f);
        var view = UiHub.Get<RemoveAdsView>();
        var normal = Read<Button>(view, "purchaseButton");
        var bundle = Read<Button>(view, "bundlePurchaseButton");
        await Capture("Purchase");
        Click(normal);
        Require(_purchase == IAPService.RemoveAdsProductId && !normal.interactable && !bundle.interactable,
            "购买时未同时禁用两个按钮");
        BillingManager.Instance.OnPurchaseFailed("small_bundle");
        UiHub.Hide<IapFailView>();
        Require(!normal.interactable && !bundle.interactable, "其他商品失败释放了去广告交易");
        _purchase = null;
        BillingManager.Instance.OnPurchaseFailed();
        Require(normal.interactable && bundle.interactable && !AntAdsService.HasRemoveAds, "购买失败未恢复原状态");
        UiHub.Hide<IapFailView>();
        await Wait(0.5f);

        // 发起礼包购买后先关页面. 计费层延迟交付仍要更新钱包和去广告状态.
        var wallet = WalletService.Instance;
        var before = wallet.Get(CurrencyType.Coins);
        var speedBefore = FastSpeedService.RemainingSeconds;
        var lifeBefore = LifeService.InfiniteSeconds;
        var types = new[] { BoosterType.AddSlot, BoosterType.Shuffle, BoosterType.Balloon, BoosterType.Vacuum };
        var counts = types.Select(BoosterInventory.GetCount).ToArray();
        Click(bundle);
        Require(_purchase == IAPService.RemoveAdsBundleProductId, "礼包按钮商品不符");
        Click(Read<Button>(view, "closeButton"));
        await Until(() => !view.IsShown, "等待购买窗关闭");
        // 进入商店后同一笔去广告交易仍然锁定两个入口, 常规金币商品继续沿用自己的状态.
        var shop = UiHub.Show<ShopView>();
        await Wait(0.7f);
        var offers = shop.GetComponentsInChildren<IAPProductButton>(true)
            .Where(item => IAPService.IsRemoveAdsOffer(item.ProductId)).ToArray();
        Require(offers.Length == 2 && offers.All(item => !Read<Button>(item, "_button").interactable),
            "去广告交易未锁定商店的两个重复入口");
        // 商店和独立去广告页使用同一个订单. 先对照真实预制体, 避免服务和测试同时沿用旧的礼包常量.
        var product = offers.Single(item => item.ProductId == IAPService.RemoveAdsBundleProductId);
        Require(product.CoinReward == 1000 && product.FastSpeedMinutes == 30 && product.LifeMinutes == 120,
            "去广告礼包与 3.5.0 商店配置不一致");
        foreach (var item in offers)
            item.Buy();
        Require(_purchase == IAPService.RemoveAdsBundleProductId, "商店覆盖了仍在等待的原始订单");
        BillingManager.Instance.onReceivedPurchaseCallback(new[] { _purchase });
        _purchase = null;
        Require(offers.All(item => !Read<Button>(item, "_button").interactable), "购买成功后商店仍可重新购买");
        UiHub.Hide<ShopView>();
        Require(AntAdsService.HasRemoveAds && wallet.Get(CurrencyType.NoAds) == 1 &&
            wallet.Get(CurrencyType.Coins) == before + product.CoinReward &&
            FastSpeedService.RemainingSeconds == speedBefore + product.FastSpeedMinutes * 60 &&
            LifeService.InfiniteSeconds == lifeBefore + product.LifeMinutes * 60, "关页后礼包发货错误");
        Require(int.TryParse(PlayerPrefs.GetString("wallet_102"), out var savedSeconds) &&
            savedSeconds == LifeService.InfiniteSeconds && int.TryParse(PlayerPrefs.GetString("life_infinite_tick_unix"),
                out var savedTime) && savedTime == LifeTime, "礼包交付时生命与倒计时没有同时保存");
        for (var i = 0; i < types.Length; i++)
            Require(BoosterInventory.GetCount(types[i]) == counts[i] + IAPService.RemoveAdsBundleBoosterCount, "礼包道具错误");
        RemoveAdsView.Open();
        await Wait(0.5f);
        Require(!normal.interactable && !bundle.interactable, "已购用户仍可重复购买");
        await Capture("Purchased");
        Click(Read<Button>(view, "closeButton"));

        // 模拟旧档的两种缺失情况. 还原永久权益不得重复补发礼包金币和道具.
        var restore = typeof(IAPService).GetMethod("RestoreRemoveAds", BindingFlags.NonPublic | BindingFlags.Static)
            ?? throw new System.MissingMethodException(nameof(IAPService), "RestoreRemoveAds");
        wallet.Set(CurrencyType.NoAds, 0);
        restore.Invoke(null, null);
        Require(wallet.Get(CurrencyType.NoAds) == 1, "旧 RemoveAD 标记未恢复到钱包");
        PlayerPrefs.DeleteKey("RemoveAD");
        restore.Invoke(null, null);
        Require(AntAdsService.HasRemoveAds && PlayerPrefs.GetInt("RemoveAD") == 1,
            "只有钱包权益的升级玩家未恢复去广告标记");
        BillingManager.Instance.onReceivedPurchaseCallback(new[] { IAPService.RemoveAdsProductId });
        Require(wallet.Get(CurrencyType.NoAds) == 1 && wallet.Get(CurrencyType.Coins) == before + product.CoinReward &&
            FastSpeedService.RemainingSeconds == speedBefore + product.FastSpeedMinutes * 60 &&
            LifeService.InfiniteSeconds == lifeBefore + product.LifeMinutes * 60, "恢复重复入账");

        // 已购后新开高关卡, 复核 Banner、插屏和主动激励各自的权益边界.
        await Enter(42);
        AllowInterstitial();
        var closed = 0;
        var show = AntAdsService.Current.ShowInterstitial("Purchased", () => closed++);
        Require(!show.MoveNext() && closed == 1 && !PlaybackPlatform.BannerVisible && !AdsManager.IsBannerShowing,
            "已购用户仍出现强制广告");
        var granted = 0;
        AntAdsService.Current.ShowRewarded("Voluntary", MsgLogger.RewardType.Speed, () => granted++, null, null);
        var voluntary = PlaybackPlatform.Take();
        Confirm(voluntary, "speed");
        voluntary.OnRewardReceived();
        voluntary.OnAdClosed();
        Require(granted == 1, "去广告权益错误拦截了主动激励");

        // 再经由结算页的真实领取按钮回厅. 即便已经越过冷却也不能出现提示或消耗库存.
        AllowInterstitial();
        var shows = PlaybackPlatform.Shows;
        var win = await Win();
        Click(Read<Button>(win, "_rewardButton"));
        Require(!UiHub.IsShown<ADSTimeView>() && !Busy(), "购买去广告后出现结算插屏提示");
        await Until(() => !GameSession.IsBusy && UiHub.IsShown<HomeView>() && !win.IsShown, "已购用户正常领取并返回大厅");
        Require(PlaybackPlatform.Shows == shows && !PlaybackPlatform.BannerVisible, "已购用户被动展示了广告");
        Debug.Log("ANT_PLAY purchase PASS failure, bundle, restore and continued rewarded eligibility");
    }
}
#endif
