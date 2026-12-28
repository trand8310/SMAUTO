using Microsoft.Playwright;
using HumanTouchP3.Input;
using QTP.Common;

internal static class MovementBrowserChecks
{
    public static async Task RunAsync(string executable, Action<bool, string> check, bool headed = false, bool filterOnly = false)
    {
        await using var processes = new ChromiumSessionManager();
        var profile = Path.Combine(Path.GetTempPath(), "taskworker-movement-" + Guid.NewGuid().ToString("N"));
        var process = await processes.StartChromium("movement-fixture", Path.GetFullPath(executable), profile,
            TimeSpan.FromMinutes(3), arguments: (headed ? "" : "--headless=new ") + "--no-first-run --disable-background-networking about:blank");
        using var playwright = await Playwright.CreateAsync();
        var browser = await playwright.Chromium.ConnectOverCDPAsync(process.CdpEndpoint);
        try
        {
            var page = await browser.Contexts[0].NewPageAsync();
            await page.SetViewportSizeAsync(400, 800);
            var cdp = await page.Context.NewCDPSessionAsync(page);
            var human = new HumanTouchOperator();
            human.Engine.Rhythm.Enabled = false;
            async Task LoadFixture(string html)
            {
                await page.GotoAsync("data:text/html;charset=utf-8;base64," + Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes(html)),
                    new() { WaitUntil = WaitUntilState.DOMContentLoaded, Timeout = 5000 });
            }
            await LoadFixture("""
                <meta name="viewport" content="width=device-width,initial-scale=1">
                <style>html{overflow-y:auto}body{margin:0;height:2000px}.adcard-row-one-root{position:absolute;top:170px;left:50px;width:240px;height:100px}
                .adcard-row-one-content-title{display:block;margin:20px;height:40px}
                .bottom-consult-button{position:fixed;bottom:10px;left:50px;width:200px;height:50px}</style>
                <div class="adcard-row-one-root"><span class="adcard-row-one-content-title">Visible title</span></div>
                <button class="bottom-consult-button">Consult</button>
                """);
            var sjhFilter = typeof(TaskWorker.LandingPolicy.BaiduSJHLandingPageStrategy).GetMethod(
                "GetVisibleCandidateIndicesAsync", System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic)!;
            var sjhCandidates = await (Task<int[]>)sjhFilter.Invoke(null, new object[] {
                page.Locator(".adcard-row-one-root,.bottom-consult-button,.adcard-row-one-content-title"), CancellationToken.None })!;
            check(sjhCandidates.Length > 0, "百度健康候选筛选可处理父子候选和固定咨询按钮");
            var sjhEmpty = await (Task<int[]>)sjhFilter.Invoke(null, new object[] {
                page.Locator(".not-present"), CancellationToken.None })!;
            check(sjhEmpty.Length == 0, "百度健康没有匹配元素时返回空候选");
            await page.EvaluateAsync("() => scrollTo(0, 1000)");
            await page.EvaluateAsync("""
                () => {
                    const button = document.querySelector('.bottom-consult-button');
                    button.textContent = 'Visible after document scroll';
                }
                """);
            var scrolledCandidates = await (Task<int[]>)sjhFilter.Invoke(null, new object[] {
                page.Locator(".bottom-consult-button"), CancellationToken.None })!;
            check(scrolledCandidates.Length == 1, "文档滚动后根元素不错误裁剪视口中的固定按钮");
            if (filterOnly) return;
            await ProxyFailureChecks.RunBrowserAsync(browser, check);
            async Task Fixture(int targetTop)
            {
                await page.GotoAsync("about:blank");
                await LoadFixture($$"""
                    <meta name="viewport" content="width=device-width,initial-scale=1">
                    <style>body{margin:0;height:2600px}header,footer{position:fixed;left:0;right:0;z-index:10;background:#ddd}
                    header{top:0;height:100px}footer{bottom:0;height:80px}
                    #target{position:absolute;left:70px;top:{{targetTop}}px;width:200px;height:70px}</style>
                    <header>Search</header><button id="target" onclick="window.clicks=(window.clicks||0)+1;this.dataset.clicks=window.clicks">Target</button><footer>Download</footer>
                    <script>window.clicks=0</script>
                    """);
            }
            await Fixture(1700);
            var target = page.Locator("#target");
            var distant = await human.MoveToTargetAsync(page, cdp, target);
            check(distant.Ready && distant.Traces.Count > 0, "真实触屏将屏外目标移入固定顶栏和底栏之间");
            var box = await target.BoundingBoxAsync();
            check(box != null && box.Y + box.Height / 2 >= 176 && box.Y + box.Height / 2 <= 576,
                "移动结果位于视口舒适区域");
            check(await human.TapAsync(page, cdp, target) && await target.GetAttributeAsync("data-clicks") == "1",
                "移到目标后真实触屏点击成功");

            await Fixture(740);
            var partial = await human.MoveToTargetAsync(page, cdp, page.Locator("#target"));
            check(partial.Ready && partial.Traces.Count > 0 && partial.Traces.All(t => t.Direction == HumanSwipeDirection.Up),
                "底栏覆盖的部分可见目标继续纵向移动而非误判到位或横向滑动");
            check(await human.TapAsync(page, cdp, page.Locator("#target")), "底栏目标移出遮挡后可点击");

            await page.GotoAsync("about:blank");
            await LoadFixture("""
                <meta name="viewport" content="width=device-width,initial-scale=1">
                <style>body{margin:0}#panel{position:absolute;left:20px;top:140px;width:350px;height:450px;overflow:auto}
                #content{position:relative;height:1900px}#target{position:absolute;top:1300px;left:50px;width:180px;height:60px}</style>
                <div id="panel"><div id="content"><button id="target">Target</button></div></div>
                """);
            var nested = await human.MoveToTargetAsync(page, cdp, page.Locator("#target"));
            check(nested.Ready && await page.Locator("#panel").EvaluateAsync<double>("el=>el.scrollTop") > 0,
                "真实触屏移动嵌套滚动容器内的目标");
            await page.EvaluateAsync("() => { const overlay=document.createElement('div'); overlay.style='position:fixed;inset:0;z-index:999;background:white'; document.body.append(overlay); }");
            var covered = await human.Engine.MoveToTargetAsync(page, cdp, page.Locator("#target"), maxSwipes: 0);
            check(!covered.Ready, "被遮罩覆盖的目标不得报告已到位");

            await LoadFixture("""
                <meta name="viewport" content="width=device-width,initial-scale=1">
                <style>body{margin:0;height:2000px}.offer{position:absolute;left:70px;width:180px;height:60px}
                header,footer{position:fixed;left:0;right:0;z-index:10;background:#ddd}
                header{top:0;height:100px}footer{bottom:0;height:80px}
                #panel{position:absolute;left:0;top:400px;width:350px;height:100px;overflow:hidden}</style>
                <header>Search</header><footer>Download</footer>
                <div class="offer-item offer" style="top:20px">Header covered</div>
                <div class="offer-item offer" style="top:180px" onclick="window.clicks=(window.clicks||0)+1;this.dataset.clicks=window.clicks">Visible</div>
                <div class="offer-item offer" style="top:740px">Footer covered</div>
                <div class="offer-item offer" style="top:1200px">Offscreen</div>
                <div id="panel"><div class="offer-item offer" style="top:130px">Clipped</div></div>
                <script>window.clicks=0</script>
                """);
            var visibleFilter = typeof(TaskWorker.LandingPolicy.BaiduB2BLandingPageStrategy).GetMethod(
                "GetVisibleCandidateIndicesAsync", System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic)!;
            async Task<int[]> VisibleIndices() => await (Task<int[]>)visibleFilter.Invoke(null,
                new object[] { page.Locator(".offer"), CancellationToken.None })!;
            check((await VisibleIndices()).SequenceEqual(new[] { 1 }),
                "爱采购当前视口候选排除顶栏底栏遮挡、屏外及容器裁剪元素");
            var sharedFilter = typeof(TaskWorker.LandingPolicy.AliLandingPageStrategy).Assembly
                .GetType("TaskWorker.LandingPolicy.ViewportLandingInteraction")!.GetMethod(
                    "GetVisibleCandidateIndicesAsync", System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic)!;
            var aliIndices = await (Task<int[]>)sharedFilter.Invoke(null, new object[] {
                page.Locator("div[class^='offer-item']"), CancellationToken.None })!;
            check(aliIndices.SequenceEqual(new[] { 1 }), "1688 商品卡片使用同一视口筛选，排除遮挡及屏外商品");
            var scrollBeforeTap = await page.EvaluateAsync<double>("scrollY");
            check(await human.TapAsync(page, cdp, page.Locator(".offer").Nth(1)) &&
                await page.Locator(".offer").Nth(1).GetAttributeAsync("data-clicks") == "1" &&
                await page.EvaluateAsync<double>("scrollY") == scrollBeforeTap,
                "当前视口候选直接真实触屏点击，无目标定位滚动");
            await page.EvaluateAsync("() => { const mask=document.createElement('div'); mask.style='position:fixed;inset:0;z-index:999;background:white'; document.body.append(mask); }");
            check((await VisibleIndices()).Length == 0, "遮罩覆盖后当前视口无候选，不选择屏外元素");

            await LoadFixture("""
                <meta name="viewport" content="width=device-width,initial-scale=1">
                <style>body{margin:0;height:2000px}a.word{position:absolute;left:60px;width:200px;height:50px}
                header{position:fixed;top:0;left:0;right:0;height:100px;z-index:10;background:#ddd}</style>
                <header>Search</header>
                <div class="ab-recommend-words" style="display:none"><a class="word" href="#hidden">Hidden first section</a></div>
                <div class="ab-recommend-words">
                  <a class="word" href="#visible" style="top:200px" onclick="event.preventDefault();window.clicks=(window.clicks||0)+1;this.dataset.clicks=window.clicks">Visible word</a>
                  <a class="word" href="#offscreen" style="top:1200px">Offscreen word</a>
                  <a class="word" href="#covered" style="top:20px">Covered word</a>
                </div><script>window.clicks=0</script>
                """);
            var words = page.Locator("div[class*='ab-recommend-words'] a.word");
            var wordIndices = await (Task<int[]>)sharedFilter.Invoke(null,
                new object[] { words, CancellationToken.None })!;
            check(wordIndices.SequenceEqual(new[] { 1 }),
                "推荐词跨多个区域筛选，隐藏首区域不妨碍选择当前可见词");
            check(await human.TapAsync(page, cdp, words.Nth(wordIndices.Single())) &&
                await words.Nth(wordIndices.Single()).GetAttributeAsync("data-clicks") == "1" && await page.EvaluateAsync<double>("scrollY") == 0,
                "推荐词直接真实触屏点击，不移动寻找屏外词");

            // 验证安全候选过滤排除打开APP、登录、APK下载及页脚协议链接，仅保留正常商品卡片
            await LoadFixture("""
                <meta name="viewport" content="width=device-width,initial-scale=1">
                <style>body{margin:0;padding:12px}a.card{display:block;width:240px;height:48px;margin:12px 0;background:#eef}</style>
                <a class="card" href="https://item.m.jd.com/1001.html">打开京东APP领券</a>
                <a class="card" href="https://dl.example.test/app.apk" download>立即下载安卓版</a>
                <a class="card" href="https://login.m.taobao.com/login.htm">立即登录</a>
                <a class="card" href="https://terms.alicdn.com/legal-agreement/terms/platform_service/123.html">平台服务协议</a>
                <a class="card" href="https://item.m.jd.com/1002.html">纯棉透气运动T恤 夏季新款</a>
                """);
            var safeFilter = typeof(TaskWorker.LandingPolicy.AliLandingPageStrategy).Assembly
                .GetType("TaskWorker.LandingPolicy.ViewportLandingInteraction")!.GetMethod(
                    "GetSafeVisibleCandidateIndicesAsync", System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic)!;
            var safeIndices = await (Task<int[]>)safeFilter.Invoke(null, new object[] {
                page.Locator("a.card"), true, true, CancellationToken.None })!;
            check(safeIndices.SequenceEqual(new[] { 4 }),
                "安全视口筛选自动排除打开APP、APK下载、登录及页脚协议链接，仅保留正常商品");

            // 验证单屏游戏 APP 下载落地页：无滚动空间 + 准确识别为 GameAppDownload + 精准定位主下载 CTA
            await LoadFixture("""
                <meta name="viewport" content="width=device-width,initial-scale=1">
                <title>霸业传奇手游-官方安卓版</title>
                <style>body{margin:0;padding:16px;font:16px sans-serif}.cta{display:block;width:260px;height:52px;line-height:52px;text-align:center;background:#e43;color:#fff;margin:20px auto}.privacy{display:inline-block;font-size:12px}</style>
                <h2>霸业传奇 攻速高爆版 开服领礼包</h2>
                <a id="privacy" class="privacy" href="https://game.example.test/privacy">隐私政策与权限说明</a>
                <a id="dl-game" class="cta" href="https://game.example.test/pkg/chuanqi.apk" download>官方下载</a>
                """);
            var gameHasScroll = await TaskWorker.PageActions.EntryScrollProbe.HasScrollSpaceAsync(page, CancellationToken.None);
            var gameInspect = await TaskWorker.LandingPolicy.AppDownloadLandingClassifier.InspectPageAsync(page, CancellationToken.None);
            var gameCta = await TaskWorker.LandingPolicy.AppDownloadLandingClassifier.FindVisibleDownloadCtaAsync(page, gameInspect.Category, CancellationToken.None);
            var gameCtaId = gameCta == null ? "" : await gameCta.GetAttributeAsync("id") ?? "";
            if (gameCta != null) await gameCta.DisposeAsync();
            check(gameHasScroll == false && gameInspect.Category == TaskWorker.LandingPolicy.LandingPageCategory.GameAppDownload && gameCtaId == "dl-game",
                "单屏游戏下载落地页识别为无滚动+GameAppDownload，主按钮精准命中官方下载而非隐私政策");

            // 验证金融 APP 下载落地页：准确识别为 FinanceAppDownload，主下载按钮绝不误选验证码/隐私政策
            await LoadFixture("""
                <meta name="viewport" content="width=device-width,initial-scale=1">
                <title>极速钱包-信用借款</title>
                <style>body{margin:0;padding:16px;font:16px sans-serif}button,a{display:block;width:240px;height:44px;margin:10px auto}</style>
                <h2>最高可借20万 综合年化利率7.2%起 分期灵活还款</h2>
                <button id="sms-btn">获取验证码</button>
                <a id="fin-privacy" href="#p">用户协议与隐私政策</a>
                <a id="dl-fin" href="https://fin.example.test/download/wallet.apk">安全下载APP</a>
                """);
            var finInspect = await TaskWorker.LandingPolicy.AppDownloadLandingClassifier.InspectPageAsync(page, CancellationToken.None);
            var finCta = await TaskWorker.LandingPolicy.AppDownloadLandingClassifier.FindVisibleDownloadCtaAsync(page, finInspect.Category, CancellationToken.None);
            var finCtaId = finCta == null ? "" : await finCta.GetAttributeAsync("id") ?? "";
            if (finCta != null) await finCta.DisposeAsync();
            check(finInspect.Category == TaskWorker.LandingPolicy.LandingPageCategory.FinanceAppDownload && finCtaId == "dl-fin",
                "金融APP下载落地页识别为FinanceAppDownload，精准定位安全下载APP并避开验证码按钮");

            // 验证嵌入式在线客服页识别为 CustomerServiceChat
            await LoadFixture("""
                <meta name="viewport" content="width=device-width,initial-scale=1">
                <title>专属顾问在线咨询</title>
                <style>body{margin:0;padding:12px}.bar{position:fixed;bottom:10px;left:10px;right:10px;display:flex;gap:8px}textarea{flex:1;height:40px}button{width:70px;height:40px}</style>
                <div>您好，请问有什么可以帮您？</div>
                <div class="bar"><textarea placeholder="请输入咨询内容"></textarea><button>发送</button></div>
                """);
            var chatInspect = await TaskWorker.LandingPolicy.AppDownloadLandingClassifier.InspectPageAsync(page, CancellationToken.None);
            check(chatInspect.Category == TaskWorker.LandingPolicy.LandingPageCategory.CustomerServiceChat,
                "嵌入式在线客服页准确识别为CustomerServiceChat");

            // 验证通用列表页识别为 ListOrFeedPage 并排除页眉/页脚协议卡片
            await LoadFixture("""
                <meta name="viewport" content="width=device-width,initial-scale=1">
                <title>招商产品目录</title>
                <style>body{margin:0;padding:12px}li a{display:block;width:300px;height:52px;margin:8px 0;background:#eef}footer a{display:block;width:300px;height:40px}</style>
                <ul>
                  <li><a id="c1" href="https://example.test/p/1">全自动灌装机厂家直供</a></li>
                  <li><a id="c2" href="https://example.test/p/2">不锈钢反应釜定制批发</a></li>
                  <li><a id="c3" href="https://example.test/p/3">智能仓储货架方案报价</a></li>
                  <li><a id="c4" href="https://example.test/p/4">工业冷水机节能型新款</a></li>
                </ul>
                <footer><a id="legal" href="https://terms.alicdn.com/legal-agreement/terms/1.html">平台服务协议</a></footer>
                """);
            var listInspect = await TaskWorker.LandingPolicy.AppDownloadLandingClassifier.InspectPageAsync(page, CancellationToken.None);
            var listCards = await TaskWorker.LandingPolicy.AppDownloadLandingClassifier.FindVisibleListCardsAsync(page, excludeDownload: true, CancellationToken.None);
            var cardIds = new List<string>();
            foreach (var h in listCards) { cardIds.Add(await h.GetAttributeAsync("id") ?? ""); await h.DisposeAsync(); }
            check(listInspect.Category == TaskWorker.LandingPolicy.LandingPageCategory.ListOrFeedPage && cardIds.Count == 4 && !cardIds.Contains("legal"),
                "通用列表页准确识别为ListOrFeedPage并精准筛选视口商品卡片、排除页脚协议");

            var entryLogs = new System.Collections.Concurrent.ConcurrentQueue<string>();
            await using var entryContext = await browser.NewContextAsync(new() { AcceptDownloads = true });
            var entryPage = await entryContext.NewPageAsync();
            int entryRequests = 0;
            EventHandler<IDownload> cancelEntryDownload = async (_, download) =>
            {
                try { await download.CancelAsync(); } catch { }
            };
            entryPage.Download += cancelEntryDownload;
            await entryPage.RouteAsync("https://entry-fixture.test/**", async route =>
            {
                if (!route.Request.IsNavigationRequest)
                {
                    await route.FulfillAsync(new() { Status = 204 });
                    return;
                }
                if (Interlocked.Increment(ref entryRequests) == 1)
                    await route.FulfillAsync(new() { Status = 200, ContentType = "application/octet-stream",
                        Headers = new Dictionary<string, string> { ["content-disposition"] = "attachment; filename=entry-test.bin" }, Body = "entry download" });
                else
                    await route.FulfillAsync(new() { Status = 200, ContentType = "text/html", Body = "<html><body>Search ready</body></html>" });
            });
            try
            {
                var entry = await TaskWorker.PageActions.EntryPageNavigator.NavigateAsync(entryPage,
                    "https://entry-fixture.test/search", 5000, default, message =>
                    { entryLogs.Enqueue(message); Console.WriteLine("ENTRY DIAGNOSTIC: " + message); });
                check(entry.Opened && entryRequests == 2 && browser.IsConnected,
                    "真实附件响应引发入口下载后，同一浏览器重试恢复HTML页面");
                check(entryLogs.Any(x => x.StartsWith("Entry download:") && x.Contains("entry-test.bin")),
                    "真实入口下载诊断记录下载URL及建议文件名");
            }
            finally
            {
                await entryPage.UnrouteAsync("https://entry-fixture.test/**");
                entryPage.Download -= cancelEntryDownload;
            }
        }
        finally
        {
            await browser.CloseAsync();
            await processes.CloseAsync(process.UniqueId);
        }
    }
}
