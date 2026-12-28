using Microsoft.Playwright;
using HumanTouchP3.Input;
using TaskWorker.Models;
using TaskWorker.PageActions;

namespace TaskWorker.LandingPolicy;

/// <summary>
/// 站点/页面差异化的浏览节奏配置：避免所有落地页呈现同一套机械滑动频率。
/// </summary>
internal sealed record LandingBrowseProfile
{
    public int InitialGlanceMinMs { get; init; } = 700;
    public int InitialGlanceMaxMs { get; init; } = 1500;
    public int StaticReadMinMs { get; init; } = 1500;
    public int StaticReadMaxMs { get; init; } = 2800;
    public int MinSwipes { get; init; } = 3;
    public int MaxSwipes { get; init; } = 5;
    public int LongPageMinSwipes { get; init; } = 5;
    public int LongPageMaxSwipes { get; init; } = 7;
    public SwipeIntent PrimaryIntent { get; init; } = SwipeIntent.Preview;
    /// <summary>在 PrimaryIntent 为 Preview 时，穿插 Reading 慢滑的百分比概率。</summary>
    public int ReadingMixPercent { get; init; } = 25;
    /// <summary>中途触发向上轻微回看的百分比概率。</summary>
    public int BackReviewChancePercent { get; init; } = 15;
    public int PauseMinMs { get; init; } = 850;
    public int PauseMaxMs { get; init; } = 1550;
    public int BudgetMs { get; init; } = 25000;
    public int ActiveSwipeLimitMs { get; init; } = 17000;

    /// <summary>默认列表浏览节奏（兼容旧调用方）。</summary>
    public static LandingBrowseProfile DefaultList { get; } = new();

    /// <summary>1688 / 百度爱采购等 B2B 比价列表：慢读对比价格与起批量，回看率较高。</summary>
    public static LandingBrowseProfile B2BList { get; } = new()
    {
        InitialGlanceMinMs = 900,
        InitialGlanceMaxMs = 1900,
        StaticReadMinMs = 1800,
        StaticReadMaxMs = 3200,
        MinSwipes = 3,
        MaxSwipes = 5,
        LongPageMinSwipes = 4,
        LongPageMaxSwipes = 7,
        PrimaryIntent = SwipeIntent.Reading,
        ReadingMixPercent = 70,
        BackReviewChancePercent = 28,
        PauseMinMs = 1050,
        PauseMaxMs = 2050,
    };

    /// <summary>B2B / 电商商品详情页：沉稳慢滑看主图、参数、评价与图文详情。</summary>
    public static LandingBrowseProfile ProductDetail { get; } = new()
    {
        InitialGlanceMinMs = 1200,
        InitialGlanceMaxMs = 2400,
        StaticReadMinMs = 2200,
        StaticReadMaxMs = 3800,
        MinSwipes = 3,
        MaxSwipes = 5,
        LongPageMinSwipes = 4,
        LongPageMaxSwipes = 6,
        PrimaryIntent = SwipeIntent.Reading,
        ReadingMixPercent = 85,
        BackReviewChancePercent = 30,
        PauseMinMs = 1250,
        PauseMaxMs = 2400,
    };

    /// <summary>淘宝 / 天猫种草瀑布流：略快预览挑款，偶发回看对比。</summary>
    public static LandingBrowseProfile TaobaoFeed { get; } = new()
    {
        InitialGlanceMinMs = 700,
        InitialGlanceMaxMs = 1500,
        StaticReadMinMs = 1600,
        StaticReadMaxMs = 2800,
        MinSwipes = 3,
        MaxSwipes = 6,
        LongPageMinSwipes = 5,
        LongPageMaxSwipes = 7,
        PrimaryIntent = SwipeIntent.Preview,
        ReadingMixPercent = 35,
        BackReviewChancePercent = 18,
        PauseMinMs = 800,
        PauseMaxMs = 1600,
    };

    /// <summary>京东活动会场页：按楼层节奏扫看满减与主推商品。</summary>
    public static LandingBrowseProfile JdCampaign { get; } = new()
    {
        InitialGlanceMinMs = 850,
        InitialGlanceMaxMs = 1750,
        StaticReadMinMs = 1600,
        StaticReadMaxMs = 2900,
        MinSwipes = 2,
        MaxSwipes = 4,
        LongPageMinSwipes = 4,
        LongPageMaxSwipes = 6,
        PrimaryIntent = SwipeIntent.Preview,
        ReadingMixPercent = 40,
        BackReviewChancePercent = 20,
        PauseMinMs = 950,
        PauseMaxMs = 1850,
    };

    /// <summary>京东搜索/频道列表页：中速比价。</summary>
    public static LandingBrowseProfile JdList { get; } = new()
    {
        InitialGlanceMinMs = 800,
        InitialGlanceMaxMs = 1650,
        StaticReadMinMs = 1700,
        StaticReadMaxMs = 3000,
        MinSwipes = 3,
        MaxSwipes = 5,
        LongPageMinSwipes = 4,
        LongPageMaxSwipes = 6,
        PrimaryIntent = SwipeIntent.Preview,
        ReadingMixPercent = 50,
        BackReviewChancePercent = 22,
        PauseMinMs = 950,
        PauseMaxMs = 1800,
    };

    /// <summary>游戏 APP 下载落地页：首屏端详画面，若有长图则轻快看 1~3 屏玩法/福利。</summary>
    public static LandingBrowseProfile GameDownload { get; } = new()
    {
        InitialGlanceMinMs = 1400,
        InitialGlanceMaxMs = 2600,
        StaticReadMinMs = 2200,
        StaticReadMaxMs = 3800,
        MinSwipes = 1,
        MaxSwipes = 3,
        LongPageMinSwipes = 2,
        LongPageMaxSwipes = 4,
        PrimaryIntent = SwipeIntent.Preview,
        ReadingMixPercent = 30,
        BackReviewChancePercent = 10,
        PauseMinMs = 900,
        PauseMaxMs = 1700,
        BudgetMs = 20000,
        ActiveSwipeLimitMs = 13000,
    };

    /// <summary>金融 / 借贷 / 理财 APP 落地页：审慎慢读利率、额度与资质说明，停顿较长。</summary>
    public static LandingBrowseProfile FinanceDownload { get; } = new()
    {
        InitialGlanceMinMs = 1600,
        InitialGlanceMaxMs = 3000,
        StaticReadMinMs = 2600,
        StaticReadMaxMs = 4500,
        MinSwipes = 2,
        MaxSwipes = 4,
        LongPageMinSwipes = 3,
        LongPageMaxSwipes = 5,
        PrimaryIntent = SwipeIntent.Reading,
        ReadingMixPercent = 90,
        BackReviewChancePercent = 32,
        PauseMinMs = 1400,
        PauseMaxMs = 2700,
        BudgetMs = 26000,
        ActiveSwipeLimitMs = 18000,
    };

    /// <summary>通用 APP 下载落地页：短页静止观看，长页适度浏览简介。</summary>
    public static LandingBrowseProfile GeneralAppDownload { get; } = new()
    {
        InitialGlanceMinMs = 1200,
        InitialGlanceMaxMs = 2200,
        StaticReadMinMs = 2000,
        StaticReadMaxMs = 3400,
        MinSwipes = 1,
        MaxSwipes = 3,
        LongPageMinSwipes = 2,
        LongPageMaxSwipes = 4,
        PrimaryIntent = SwipeIntent.Reading,
        ReadingMixPercent = 60,
        BackReviewChancePercent = 15,
        PauseMinMs = 1000,
        PauseMaxMs = 1900,
        BudgetMs = 20000,
        ActiveSwipeLimitMs = 13000,
    };

    /// <summary>普通资讯 / 品牌 / 商家文章页：阅读优先，步幅柔和。</summary>
    public static LandingBrowseProfile ArticleReading { get; } = new()
    {
        InitialGlanceMinMs = 1100,
        InitialGlanceMaxMs = 2100,
        StaticReadMinMs = 2000,
        StaticReadMaxMs = 3600,
        MinSwipes = 2,
        MaxSwipes = 5,
        LongPageMinSwipes = 4,
        LongPageMaxSwipes = 6,
        PrimaryIntent = SwipeIntent.Reading,
        ReadingMixPercent = 80,
        BackReviewChancePercent = 25,
        PauseMinMs = 1150,
        PauseMaxMs = 2200,
    };

    /// <summary>通用聚合列表 / 信息流 / 招商目录页：中速扫读卡片，偶发回看对比。</summary>
    public static LandingBrowseProfile GenericList { get; } = new()
    {
        InitialGlanceMinMs = 800,
        InitialGlanceMaxMs = 1600,
        StaticReadMinMs = 1700,
        StaticReadMaxMs = 3000,
        MinSwipes = 3,
        MaxSwipes = 5,
        LongPageMinSwipes = 4,
        LongPageMaxSwipes = 7,
        PrimaryIntent = SwipeIntent.Preview,
        ReadingMixPercent = 45,
        BackReviewChancePercent = 20,
        PauseMinMs = 900,
        PauseMaxMs = 1750,
    };

    /// <summary>品牌官网 / 活动激励专题页：偏慢浏览主视觉、权益与活动规则。</summary>
    public static LandingBrowseProfile BrandActivity { get; } = new()
    {
        InitialGlanceMinMs = 1200,
        InitialGlanceMaxMs = 2400,
        StaticReadMinMs = 2200,
        StaticReadMaxMs = 3600,
        MinSwipes = 2,
        MaxSwipes = 5,
        LongPageMinSwipes = 4,
        LongPageMaxSwipes = 6,
        PrimaryIntent = SwipeIntent.Reading,
        ReadingMixPercent = 70,
        BackReviewChancePercent = 22,
        PauseMinMs = 1200,
        PauseMaxMs = 2300,
    };
}

internal static class LandingPageInteractionHelper
{
    /// <summary>
    /// 尝试使用真实触屏关闭常见浮层/APP唤起横幅/弹窗，不破坏页面状态且有严格超时预算。
    /// </summary>
    internal static async Task<bool> TryDismissOverlayAsync(
        WorkerRunContext ctx,
        string siteName,
        string closeSelector,
        CancellationToken token,
        int budgetMs = 2800)
    {
        var active = ctx.ActivePage;
        if (active == null || active.Page.IsClosed) return false;
        var page = active.Page;
        var initialUrl = page.Url;
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(token);
        budget.CancelAfter(budgetMs);
        var ct = budget.Token;
        try
        {
            var closeButtons = page.Locator(closeSelector);
            var indices = await ViewportLandingInteraction.GetVisibleCandidateIndicesAsync(closeButtons, ct);
            if (indices.Length == 0) return false;
            var target = closeButtons.Nth(indices[0]);
            if (page.IsClosed || !ReferenceEquals(ctx.ActivePage, active) || page.Url != initialUrl)
                return false;
            var result = await ctx.Operator.Actions.ExecuteAsync("CloseOverlay", async (b, innerCt) =>
            {
                if (!ReferenceEquals(b, active)) return false;
                return await ctx.human.Engine.TapAsync(b.Page, b.Session, target, cancellationToken: innerCt);
            }, null, token, (_, innerCt) => target.IsHiddenAsync().WaitAsync(innerCt), timeoutMs: 2500);
            if (result.EffectVerified)
            {
                ctx.Operator.Log($"{siteName}: 已真实触屏关闭浮层/弹窗");
                var settle = TimeSpan.FromMilliseconds(Random.Shared.Next(350, 750));
                await Task.Delay(settle, token);
                ctx.human.Session.RecordObserve(settle);
                return true;
            }
            return false;
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        {
            return false;
        }
        catch (TimeoutException)
        {
            return false;
        }
        catch (PlaywrightException)
        {
            return false;
        }
    }

    /// <summary>
    /// 可选页内安全微交互（例如切换类目/参数/评价/金额选项），严格排除下载、唤端、登录与提交按钮。
    /// 不要求发生导航，点击后给自然停顿观察页内变化。
    /// </summary>
    internal static async Task<bool> TryTapSafeInPageControlAsync(
        WorkerRunContext ctx,
        string siteName,
        string selector,
        string actionLabel,
        CancellationToken token,
        int chancePercent = 45,
        int budgetMs = 3500)
    {
        if (Random.Shared.Next(100) >= chancePercent) return false;
        var active = ctx.ActivePage;
        if (active == null || active.Page.IsClosed) return false;
        var page = active.Page;
        var initialUrl = page.Url;
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(token);
        budget.CancelAfter(budgetMs);
        var ct = budget.Token;
        try
        {
            var locator = page.Locator(selector);
            var safeIndices = await ViewportLandingInteraction.GetSafeVisibleCandidateIndicesAsync(
                locator,
                excludeDownload: true,
                excludeLoginAndAppWake: true,
                token: ct);
            if (safeIndices.Length == 0) return false;
            var pickIndex = safeIndices[Random.Shared.Next(safeIndices.Length)];
            var target = locator.Nth(pickIndex);
            if (page.IsClosed || !ReferenceEquals(ctx.ActivePage, active) || page.Url != initialUrl)
                return false;

            var dispatched = await ctx.human.Engine.TapAsync(page, active.Session, target, cancellationToken: ct);
            if (!dispatched) return false;
            ctx.Operator.Log($"{siteName}: 执行页内微交互[{actionLabel}] (候选={safeIndices.Length}, 选中={pickIndex})");
            var observe = TimeSpan.FromMilliseconds(Random.Shared.Next(900, 1750));
            await Task.Delay(observe, token);
            ctx.human.Session.RecordObserve(observe);
            return true;
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        {
            return false;
        }
        catch (TimeoutException)
        {
            return false;
        }
        catch (PlaywrightException)
        {
            return false;
        }
    }

    internal static bool IsAuthOrChallengeUrl(string? url)
    {
        if (string.IsNullOrWhiteSpace(url) || !Uri.TryCreate(url, UriKind.Absolute, out var uri))
            return false;
        var host = uri.Host.ToLowerInvariant();
        var path = uri.AbsolutePath.ToLowerInvariant();
        return host == "login.m.taobao.com"
            || host == "havanalogin.taobao.com"
            || host == "login.taobao.com"
            || host == "passport.taobao.com"
            || host == "login.1688.com"
            || host == "login.m.1688.com"
            || host == "passport.1688.com"
            || host == "passport.alibaba.com"
            || host == "login.alibaba.com"
            || host == "plogin.m.jd.com"
            || host == "passport.jd.com"
            || host == "passport.baidu.com"
            || host == "wappass.baidu.com"
            || (host.EndsWith("1688.com", StringComparison.Ordinal)
                && (url.Contains("punish?x5secdata", StringComparison.OrdinalIgnoreCase)
                    || (url.Contains("_tmd_", StringComparison.OrdinalIgnoreCase) && url.Contains("punish", StringComparison.OrdinalIgnoreCase))))
            || path.Contains("/login")
            || path.Contains("/passport");
    }

    /// <summary>
    /// 协议/规则/法律声明等只读文本页：这类页面来自登录或协议链接的误跳转，不应再被策略点击任何控件。
    /// </summary>
    internal static bool IsLegalOrAgreementUrl(string? url)
    {
        if (string.IsNullOrWhiteSpace(url) || !Uri.TryCreate(url, UriKind.Absolute, out var uri))
            return false;
        var host = uri.Host.ToLowerInvariant();
        var path = uri.AbsolutePath.ToLowerInvariant();
        return host == "terms.alicdn.com"
            || host == "terms.taobao.com"
            || host == "terms.1688.com"
            || host == "rulechannel.1688.com"
            || host == "rulechannel.taobao.com"
            || host == "rules.taobao.com"
            || (host.EndsWith("1688.com", StringComparison.Ordinal)
                && (path.Contains("/legal") || path.Contains("/agreement") || path.Contains("/rule")))
            || (host.EndsWith("taobao.com", StringComparison.Ordinal)
                && (path.Contains("/legal") || path.Contains("/agreement")));
    }
}
