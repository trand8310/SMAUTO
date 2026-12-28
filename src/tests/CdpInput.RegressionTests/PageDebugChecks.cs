using Microsoft.Playwright;
using QTP.Common;
using QTP.Common.Infrastructure;
using TaskWorker;
using TaskWorker.Diagnostics;
using TaskWorker.LandingPolicy;
using TaskWorker.Models;

internal static class PageDebugChecks
{
    internal static async Task RunAsync(Action<bool, string> check)
    {
        var worker = new TaskWorkerService(null!, null!, null!, null!, null!, new AppSettings());
        check(worker.MatchStrategy("https://m.1688.com/list") == nameof(AliLandingPageStrategy) &&
              worker.MatchStrategy("https://b2b.baidu.com/") == nameof(BaiduB2BLandingPageStrategy) &&
              worker.MatchStrategy("https://aisite.wejianzhan.com.example.test/") == nameof(DefaultLandingPageStrategy) &&
              worker.MatchStrategy("https://example.test/b2b.baidu.com") == nameof(DefaultLandingPageStrategy),
              "离线策略匹配使用生产注册顺序和默认策略");
        check(worker.MatchStrategy("https://uland.taobao.com/sem/tbsearch") == nameof(TaobaoLandingPageStrategy) &&
              worker.MatchStrategy("https://detail.m.tmall.com/item.htm?id=123") == nameof(TaobaoLandingPageStrategy) &&
              worker.MatchStrategy("https://pro.m.jd.com/mall/active/abc/index.html") == nameof(JdLandingPageStrategy) &&
              worker.MatchStrategy("https://item.m.jd.com/100012345.html") == nameof(JdLandingPageStrategy) &&
              worker.MatchStrategy("https://re.1688.com/offer/123.html") == nameof(AliLandingPageStrategy) &&
              worker.MatchStrategy("https://ada.baidu.com/imlp/?imid=123") == nameof(CustomerServiceLandingPageStrategy) &&
              worker.MatchStrategy("https://tb.53kf.com/code/client/abc/1") == nameof(CustomerServiceLandingPageStrategy) &&
              worker.MatchStrategy("https://ryak66.kuaishang.cn/bs/im.htm") == nameof(CustomerServiceLandingPageStrategy),
              "淘宝/天猫/京东/1688/在线客服 分别路由到专属差异化落地页策略");
        check(AliLandingPageStrategy.ClassifyUrl("https://m.1688.com/page/search.html") == AliLandingPageStrategy.AliPageKind.SearchOrP4pList &&
              AliLandingPageStrategy.ClassifyUrl("https://m.1688.com/zw/hamlet.html?scene=8") == AliLandingPageStrategy.AliPageKind.SearchOrP4pList &&
              AliLandingPageStrategy.ClassifyUrl("https://m.1688.com/winport/b2b-123.html") == AliLandingPageStrategy.AliPageKind.Shop &&
              AliLandingPageStrategy.ClassifyUrl("https://re.1688.com/offer/1.html") == AliLandingPageStrategy.AliPageKind.ReFeed &&
              AliLandingPageStrategy.ClassifyUrl("https://detail.1688.com/offer/1.html") == AliLandingPageStrategy.AliPageKind.OfferDetail &&
              BaiduB2BLandingPageStrategy.ClassifyUrl("https://b2b.baidu.com/m/aitf/list") == BaiduB2BLandingPageStrategy.B2BPageKind.ListOrAitf &&
              BaiduB2BLandingPageStrategy.ClassifyUrl("https://b2b.baidu.com/land?productId=1") == BaiduB2BLandingPageStrategy.B2BPageKind.ProductDetail &&
              BaiduB2BLandingPageStrategy.ClassifyUrl("https://b2b.baidu.com/shop/123") == BaiduB2BLandingPageStrategy.B2BPageKind.Shop &&
              TaobaoLandingPageStrategy.ClassifyUrl("https://uland.taobao.com/sem/tbsearch") == TaobaoLandingPageStrategy.TaobaoPageKind.UlandFeed &&
              TaobaoLandingPageStrategy.ClassifyUrl("https://detail.m.tmall.com/item.htm") == TaobaoLandingPageStrategy.TaobaoPageKind.ProductDetail &&
              TaobaoLandingPageStrategy.ClassifyUrl("https://login.m.taobao.com/login.htm") == TaobaoLandingPageStrategy.TaobaoPageKind.AuthOrBlocked &&
              JdLandingPageStrategy.ClassifyUrl("https://pro.m.jd.com/mall/active/1/index.html") == JdLandingPageStrategy.JdPageKind.CampaignHall &&
              JdLandingPageStrategy.ClassifyUrl("https://item.m.jd.com/10001.html") == JdLandingPageStrategy.JdPageKind.ProductDetail &&
              JdLandingPageStrategy.ClassifyUrl("https://plogin.m.jd.com/login/login") == JdLandingPageStrategy.JdPageKind.AuthOrBlocked,
              "四大电商/B2B站点按 URL 子形态准确区分列表、会场、详情、店铺与登录页");
        check(AppDownloadLandingClassifier.Classify("https://game.example.test/cq", "烈焰传奇手游", "攻速版开服礼包 立即下载", true, true).Category == LandingPageCategory.GameAppDownload &&
              AppDownloadLandingClassifier.Classify("http://52wan.mygmzhe.cn/001zhe3/", "52玩手游-0.1折扣手游平台-BT手游盒子", "官方下载", true, false).Category == LandingPageCategory.GameAppDownload &&
              AppDownloadLandingClassifier.Classify("https://loan.example.test/app", "安心借钱", "最高可借20万 综合年化利率7.2% 安全下载APP", true, false).Category == LandingPageCategory.FinanceAppDownload &&
              AppDownloadLandingClassifier.Classify("https://cdn.aabcx.cn/dingdong/landing.html?jbp_pkg=com.shengli.940&package=com.V5", "", "", false, false).Category == LandingPageCategory.GeneralAppDownload &&
              AppDownloadLandingClassifier.Classify("https://dl.example.test/tool.apk", "实用工具", "安卓版高速下载", true, true).Category == LandingPageCategory.GeneralAppDownload &&
              AppDownloadLandingClassifier.Classify("https://chat.example.test/im", "在线客服", "您好，请问有什么可以帮您", false, false, hasChatWidget: true, listCardCount: 0).Category == LandingPageCategory.CustomerServiceChat &&
              AppDownloadLandingClassifier.Classify("https://list.example.test/goods", "商品列表", "精选推荐", false, false, hasChatWidget: false, listCardCount: 6).Category == LandingPageCategory.ListOrFeedPage &&
              AppDownloadLandingClassifier.Classify("https://developer.huawei.com/consumer/cn/activity/harmonyos-incentive/2026", "开发者激励计划", "活动规则", false, false).Category == LandingPageCategory.BrandActivity &&
              AppDownloadLandingClassifier.Classify("https://news.example.test/post/1", "行业资讯", "本文介绍产品结构与使用指南", false, false).Category == LandingPageCategory.GeneralContent,
              "游戏APP、金融APP、通用APP下载页、客服对话页、通用列表页、品牌活动页与普通内容页分类准确");
        foreach (var url in new[] { "file:///C:/test", "https://user:pass@example.test/" })
        {
            try { worker.MatchStrategy(url); throw new Exception("Invalid URL accepted"); }
            catch (ArgumentException) { check(true, "拒绝不支持的调试地址或凭据"); }
        }

        using var lifetime = new CancellationTokenSource();
        var ctx = new WorkerRunContext(new() { LinkedCts = lifetime });
        var page = ActionStub.Create<IPage>();
        ActionStub.Of(page).Url = "https://example.test/";
        ctx.SetActivePage(page, Stub.Create<ICDPSession>());
        var second = new TestStrategy(() => throw new Exception("Second strategy must not run"));
        var dispatcher = new LandingPageStrategyDispatcher([new TestStrategy(() => Task.FromResult(FlowControl.EndTask)), second]);
        var result = await dispatcher.DispatchWithResultAsync(ctx, default);
        check(result is { Flow: FlowControl.EndTask, Status: LandingStatus.Completed, LastClick: null },
            "策略执行、流程结束与动作成功独立，匹配后不再执行第二个策略");
        dispatcher = new LandingPageStrategyDispatcher([new TestStrategy(() => throw new TimeoutException()), second]);
        result = await dispatcher.DispatchWithResultAsync(ctx, default);
        check(result is { Flow: FlowControl.Continue, Status: LandingStatus.Skipped },
            "可选策略超时保留 Continue 且不触发默认策略");
        var newPage = ActionStub.Create<IPage>();
        ctx.SetActivePage(newPage, Stub.Create<ICDPSession>());
        check(ReferenceEquals(ctx.Operator.Page, newPage), "页面操作使用新绑定");
        var previous = ctx.Visit;
        ctx.CurrentVisitReady = ctx.PageTriggerClick = ctx.AdHit = true;
        ctx.CompleteCurrentVisit();
        ctx.CompleteCurrentVisit();
        ctx.ResetPerPvState();
        check(previous.CurrentVisitReady && !ctx.Visit.CurrentVisitReady && !ctx.Visit.PageTriggerClick &&
              ctx.AdHit && ctx.CompletedPvs == 1 && ctx.CompletedClickPvs == 1,
              "访问状态每轮独立，跨轮命中和一次性结算保留");
        lifetime.Cancel();
        try { await ctx.Operator.DelayAsync(20, 30); throw new Exception("Cancellation swallowed"); }
        catch (OperationCanceledException) { check(true, "无参令牌的页面操作使用任务生命周期"); }
        try { await dispatcher.DispatchAsync(ctx, default); throw new Exception("Cancellation swallowed"); }
        catch (OperationCanceledException) { check(true, "策略分派传播执行取消"); }
    }

    private sealed class TestStrategy(Func<Task<FlowControl>> run) : ILandingPageStrategy
    {
        public bool CanHandle(string url) => true;
        public Task<FlowControl> HandleAsync(WorkerRunContext ctx, CancellationToken token) => run();
    }

    internal static async Task RunBrowserAsync(string executable)
    {
        if (!File.Exists(executable)) throw new FileNotFoundException(executable);
        var settings = new AppSettings { IpTtl = 180, KernelVersion = Directory.GetParent(executable)!.Name };
        await using var provider = new PlaywrightProvider();
        await using var processes = new ChromiumSessionManager();
        var adapter = new FullPageFlowDiagnostics.ExecutableOverrideProcesses(processes, Path.GetFullPath(executable));
        await using var runtime = new BrowserRuntimeManager(provider, adapter, new(1, 1));
        // 首个模拟站点准备就绪后取消，随后在同一运行时重新开始调试。
        using (var stop = new CancellationTokenSource(TimeSpan.FromSeconds(60)))
        {
            var worker = new TaskWorkerService(provider, null!, processes, null!, null!, settings, runtime);
            bool prepared = false;
            worker.OnLogEventHandler += (_, e) =>
            {
                if (!e.Message.Contains("本地模拟页面已启用")) return;
                prepared = true;
                stop.Cancel();
            };
            var request = new PageDebugRequest(PageDebugMode.Strategy, "", SampleSite.BaiduB2B, settings.KernelVersion, 0, false);
            var result = await worker.DebugPageAsync($"debug-stop-{Guid.NewGuid():N}", request, stop.Token);
            if (!prepared || result.Status != QTP.Common.Models.WorkerExecutionStatus.Canceled || result.BrowserReclaim?.ExitConfirmed != true)
                throw new Exception($"Debug cancel failed: {result.Status}, {result.FailureReason}");
            Console.WriteLine("PASS debug cancel, browser reclaimed");
        }
        foreach (var mode in new[] { PageDebugMode.Strategy, PageDebugMode.FullFlow })
        {
            // 不提供统计和业务服务，越界访问将使测试失败。
            var worker = new TaskWorkerService(provider, null!, processes, null!, null!, settings, runtime);
            int events = 0;
            worker.OnStateChangedEventHandler += (_, _) => Interlocked.Increment(ref events);
            worker.OnTaskAdWordEventHandler += (_, _) => Interlocked.Increment(ref events);
            worker.OnLogEventHandler += (_, e) => Console.WriteLine(e.Message);
            var site = mode == PageDebugMode.Strategy ? SampleSite.Ali1688 : SampleSite.BaiduB2B;
            var request = new PageDebugRequest(mode, "ignored", site, settings.KernelVersion, 0, false);
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(190));
            var result = await worker.DebugPageAsync($"debug-test-{Guid.NewGuid():N}", request, deadline.Token);
            if (events != 0 || !result.IsSuccess || result.BrowserReclaim?.ExitConfirmed != true)
                throw new Exception($"{mode} events={events} status={result.Status} failure={result.FailureReason}");
            Console.WriteLine($"PASS {mode} local pages, no business events, browser reclaimed");
        }
    }
}
