using HumanTouchP3.Input;
using Microsoft.Playwright;
using Newtonsoft.Json.Linq;
using QTP.Common.Models;
using QTP.Common;
using QTP;
using TaskWorker.Browser;
using TaskWorker.Models;
using TaskWorker.PageActions;

namespace TaskWorker.Workflow
{
    internal sealed class SearchPageHandler(QTPServiceBase events, TaskStatsAggregator _aggregator)
    {
        /// <summary>
        /// 检测页面广告词标记
        /// </summary>
        /// <param name="ctx"></param>
        /// <param name="q"></param>
        /// <param name="token"></param>
        /// <returns></returns>
        internal async Task<bool> DetectAndUploadAdWordsAsync(WorkerRunContext ctx, string? q, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();

            if (ctx.Page == null || ctx.Page.IsClosed)
            {
                ctx.Operator.Log("广告检测终止: Page为空或已关闭");
                return false;
            }

            if (ctx.Browser == null || !ctx.Browser.IsConnected)
            {
                ctx.Operator.Log("广告检测终止: Browser为空或已断开");
                return false;
            }

            try
            {
                var binding = ctx.ActivePage;
                if (binding == null) return false;
                var detection = await TaskWorker.PageActions.SearchAdMarkerDetector.DetectAsync(binding.Page, ctx.EntryAdObserved,
                    () => ReferenceEquals(ctx.ActivePage, binding), token);
                ctx.Operator.Log($"Ad marker check: executionId={ctx.Config.UniqueId}, pv={ctx.PvIndex}, status={detection.Status}, count={detection.Count}, reason={detection.Reason}, previouslyObserved={ctx.EntryAdObserved}");
                if (detection.Status == TaskWorker.PageActions.SearchAdDetectionStatus.Uncertain)
                {
                    await TaskWorker.Diagnostics.NoAdDiagnosticRecorder.RecordAsync(ctx, binding.Page, q, detection, token);
                    ctx.Operator.Log("广告检测未确认，不按无广告处理");
                    return false;
                }
                var adDotUrls = binding.Page.Locator(TaskWorker.PageActions.SearchAdMarkerDetector.Selector);
                ctx.PageAdsCount = detection.Count;
                if (ctx.PageAdsCount > 0) ctx.AdPages++;
                else ctx.NoAdPages++;

                if (ctx.PageAdsCount <= 0)
                {
                    await TaskWorker.Diagnostics.NoAdDiagnosticRecorder.RecordAsync(ctx, binding.Page, q, detection, token);
                    ctx.Operator.Log("广告检测完成: 没有广告标记");
                    return true;
                }

                if (string.IsNullOrWhiteSpace(q))
                    return true;

                _aggregator.EnqueueAdWordHit(q);

                int ad1688 = 0;
                int adOther = 0;

                var domains1688 = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                var domainsOther = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                var brandsSet = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

                foreach (var i in Enumerable.Range(0, ctx.PageAdsCount))
                {
                    token.ThrowIfCancellationRequested();

                    if (!ReferenceEquals(ctx.ActivePage, binding) || ctx.Page == null || ctx.Page.IsClosed)
                    {
                        ctx.Operator.Log("广告检测中断: Page已关闭");
                        return false;
                    }

                    if (ctx.Browser == null || !ctx.Browser.IsConnected)
                    {
                        ctx.Operator.Log("广告检测中断: Browser已断开");
                        return false;
                    }

                    var item = adDotUrls.Nth(i);
                    var links = item.Locator("a[data-url]");
                    int linkCount = await links.CountAsync();
                    if (linkCount == 0)
                        continue;
                    string? dataUrl = null;
                    for (int j = 0; j < linkCount; j++)
                    {
                        var value = await links.Nth(j).GetAttributeAsync("data-url");
                        if (string.IsNullOrWhiteSpace(value))
                            continue;
                        dataUrl = value.Trim();
                        break;
                    }
                    if (string.IsNullOrWhiteSpace(dataUrl))
                        continue;
                    if (!Uri.TryCreate(dataUrl, UriKind.Absolute, out var uri))
                        continue;

                    var rootDomain = string.Join(".", uri.Host.Split(".").Reverse().Take(2).Reverse());

                    var tagText = "广告";
                    if (await item.GetByText("汇川广告", new() { Exact = true }).CountAsync() > 0)
                    {
                        tagText = "汇川广告";
                    }
                    else if (await item.GetByText("品牌广告", new() { Exact = true }).CountAsync() > 0)
                    {
                        tagText = "品牌广告";
                    }

                    brandsSet.Add(tagText);

                    if (rootDomain.Equals("1688.com", StringComparison.OrdinalIgnoreCase))
                    {
                        domains1688.Add(rootDomain);
                        ad1688++;
                    }
                    else
                    {
                        domainsOther.Add(rootDomain);
                        adOther++;
                    }
                }

                if (domainsOther.Count > 0 && domains1688.Count == 0)
                    events.QTPUploadAdWord("no1688", q);

                if (domainsOther.Count > 0)
                    events.QTPUploadAdWord("other", q);

                if (domains1688.Count > 0)
                    events.QTPUploadAdWord("1688", q);

                var allDomains = domains1688.Concat(domainsOther).ToList();
                if (allDomains.Count > 0)
                {
                    var allBrands = brandsSet.ToList();
                    _aggregator.EnqueueAdKeywordDomain(new AdKeywordDomain
                    {
                        Keyword = q,
                        Domains = allDomains,
                        Brands = allBrands
                    });
                }

                if (ctx.Config.NoTrigger1688 && adOther == 0)
                {
                    ctx.Operator.Log("只有1688广告标记,重试");
                    return false;
                }
                return true;
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (PlaywrightException ex) when (PageLifecycle.IsClosedPlaywrightException(ex))
            {
                ctx.Operator.Log($"广告检测失败: 页面/上下文/浏览器已关闭, {ex.Message}");
                return false;
            }
        }

        /// <summary>
        /// 处理点击比例
        /// </summary>
        /// <param name="ctx"></param>
        /// <param name="token"></param>
        /// <returns></returns>
        internal async Task DecideJumpClickAsync(WorkerRunContext ctx, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            int clickRate = ctx.Config.TaskArgs.SelectToken("task.click_rate")!.Value<int>();
            ctx.JumpClick = false;
            ctx.PageTriggerClick = false;

            if (clickRate <= 0)
            {
                return;
            }

            var ctr = await _aggregator.GetClickRatioAsync(ctx.Config.TaskId, clickRate);
            ctx.Operator.Log($"点击比率:{(ctr * 100):N2}%");
            ctx.JumpClick = await _aggregator.CanClickthroughAsync(ctx.Config.TaskId, clickRate);
        }

        /// <summary>
        /// 触发广告
        /// </summary>
        /// <param name="ctx"></param>
        /// <param name="token"></param>
        /// <returns></returns>
        internal async Task<FlowControl> TryExecuteJumpClickAsync(WorkerRunContext ctx, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            var sponsoreds = ctx.Page!.Locator("div[ad_dot_url^='http'],div.ad-wolong-container:has(a[data-url^='http'])");
            var sponsoredCount = await sponsoreds.CountAsync();
            if (sponsoredCount <= 0)
            {
                return FlowControl.Continue;
            }

            await Task.Delay(CommonHelper.RandomRange(3500, 8500), token);

            var candidates = await BuildSponsoredCandidatesAsync(ctx, sponsoreds, sponsoredCount, token);

            foreach (var sponsored in candidates)
            {
                token.ThrowIfCancellationRequested();

                // 优先将广告标题链接本身移入视口舒适区，避免高卡片居中时标题被顶栏遮挡而退化点中空白缩略图
                var preferredTitle = sponsored.Locator("a.c-title[data-url^='http'], a.c-title").First;
                var moveTarget = await preferredTitle.CountAsync() > 0 ? preferredTitle : sponsored;
                var movement = await ctx.Operator.MoveToAsync(moveTarget, 10, token);
                if (!movement.Ready && !ReferenceEquals(moveTarget, sponsored))
                {
                    movement = await ctx.Operator.MoveToAsync(sponsored, 6, token);
                }
                if (!movement.Ready)
                {
                    ctx.Operator.Log($"广告位移动未就绪: {movement.Status}, {movement.Reason}");
                    if (movement.Status == TargetMovementStatus.PageChanged)
                        return FlowControl.Continue;
                    continue;
                }

                if (!await PageOperator.IsElementPartiallyVisibleAsync(sponsored))
                {
                    ctx.Operator.Log($"{events.Title}:广告位滑动后仍不可见，跳过");
                    continue;
                }

                await Task.Delay(CommonHelper.RandomRange(500, 1500), token);

                var target = await PickSponsoredTargetAsync(sponsored, ctx.Config.NotTriggerDownload, token);
                if (target == null)
                    continue;

                var dataUrl = await target.GetAttributeAsync("data-url");
                if (string.IsNullOrWhiteSpace(dataUrl))
                    continue;

                var text = (await target.InnerTextAsync()).Trim();
                var box = await target.BoundingBoxAsync();

                if (box != null)
                    ctx.Operator.Log($"触发广告位:{text}:({box.X},{box.Y},{box.Width},{box.Height})");
                else
                    ctx.Operator.Log($"触发广告位:{text}");

                void RecordNavigation()
                {
                    if (ctx.AdHit) return;
                    if (ctx.DebugSession == null) events.QTPExecuteClickthrough(ctx.Config.TaskId);
                    ctx.Operator.Log($"{events.Title}:ExecuteWorker:Clickthrough (广告命中)");
                    ctx.PageTriggerClick = true;
                    ctx.AdHit = true;
                }
                // 代理环境下多跳追踪重定向（e.sm.cn -> 广告落地页）偶发耗时 10~15s，给足 16s 导航预算降低误判 NoEffect
                var click = await ctx.Operator.ClickAsync(target, token, _ => RecordNavigation(), timeoutMs: 16000);
                if (!click.Attempted)
                    continue;

                if (click.Downloaded)
                {
                    RecordNavigation();
                    return FlowControl.EndTask;
                }

                if (click.Navigated)
                {
                    return await HandleLandingPageAsync(ctx, token);
                }

                // An input was sent, but its outcome is uncertain. Do not click
                // another advertisement while the destination may still load.
                ctx.Operator.Log($"广告点击已派发但未确认跳转，停止本轮广告尝试: {click.Reason}");
                return ctx.AdHit ? FlowControl.EndTask : FlowControl.Continue;
            }
            return FlowControl.Continue;
        }

        /// <summary>
        /// 获取候选的广告
        /// </summary>
        /// <param name="ctx"></param>
        /// <param name="sponsoreds"></param>
        /// <param name="count"></param>
        /// <param name="token"></param>
        /// <returns></returns>
        private async Task<List<ILocator>> BuildSponsoredCandidatesAsync(WorkerRunContext ctx, ILocator sponsoreds, int count, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();

            if (!ctx.Config.PriorityNon1688)
            {
                return Enumerable.Range(0, count)
                    .OrderBy(_ => Guid.NewGuid())
                    .Select(i => sponsoreds.Nth(i))
                    .ToList();
            }

            var scored = new List<(int Score, ILocator Locator)>();

            foreach (var i in Enumerable.Range(0, count))
            {
                token.ThrowIfCancellationRequested();

                var sponsored = sponsoreds.Nth(i);
                var alis = sponsored.Locator("a.c-title,a.ad-desc,a.img-item,a[data-url^='http']");
                var alisCount = await alis.CountAsync();

                if (alisCount == 0)
                {
                    scored.Add((1000 + i, sponsored));
                    continue;
                }

                var dataUrl = await alis.First.GetAttributeAsync("data-url");
                if (string.IsNullOrWhiteSpace(dataUrl))
                {
                    scored.Add((1000 + i, sponsored));
                    continue;
                }

                int score = 0;

                if (dataUrl.Contains("jd.com")) score = 50;
                else if (dataUrl.Contains("qq.com")) score = 60;
                else if (dataUrl.Contains("sjh.baidu.com")) score = 70;
                else if (dataUrl.Contains("baidu.com")) score = 80;
                else if (dataUrl.Contains("1688.com")) score = 300;
                else if (dataUrl.Contains("taobao.com")) score = 400;
                else if (dataUrl.Contains("pinduoduo.com")) score = 500;

                scored.Add((score * 1000 + i, sponsored));
            }

            return scored.OrderBy(x => x.Score).Select(x => x.Locator).ToList();
        }

        private async Task<ILocator?> PickSponsoredTargetAsync(ILocator sponsored, bool notTriggerDownload, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();

            var alis = sponsored.Locator("a.c-title,a[data-url^='http']");
            int total = await alis.CountAsync();
            if (total == 0)
                return null;

            // 单次只读 DOM 评估：检查真实视口内、未被顶底栏/浮层遮挡(elementFromPoint)、非死链/电话/唤端，
            // 并按“真实标题(a.c-title) > 带正文链接 > 普通 http 链接”打分，彻底规避点中无跳转的 120x120 装饰图位
            var evaluated = await alis.EvaluateAllAsync<SponsoredCandidateDto[]>("""
                elements => {
                    const vw = window.innerWidth || document.documentElement.clientWidth || 0;
                    const vh = window.innerHeight || document.documentElement.clientHeight || 0;
                    const blockedSchemeRe = /^(tel:|mailto:|sms:|weixin:|wxwork:|mqq:|qq:|alipays:|intent:|market:|tbopen:|openapp\.|wireless1688:|baiduboxapp:)/i;
                    const deadHrefRe = /^(#|javascript:)/i;
                    const out = [];
                    for (let i = 0; i < elements.length; i++) {
                        const el = elements[i];
                        if (!el.isConnected) continue;
                        const s = getComputedStyle(el);
                        if (s.display === 'none' || s.visibility !== 'visible' || s.pointerEvents === 'none' || Number(s.opacity) <= 0.05) continue;
                        const r = el.getBoundingClientRect();
                        if (r.width < 24 || r.height < 16) continue;
                        if (r.left < 0 || r.right > vw || r.top < 4 || r.bottom > vh - 4) continue;

                        const dataUrl = (el.getAttribute('data-url') || '').trim();
                        if (!dataUrl || blockedSchemeRe.test(dataUrl)) continue;
                        const href = (el.getAttribute('href') || '').trim();
                        if (href && blockedSchemeRe.test(href)) continue;

                        // 多点命中测试确认元素真正暴露可点击（不被悬浮顶栏/底栏遮挡）
                        let hitOk = false;
                        for (const [rx, ry] of [[0.35, 0.5], [0.5, 0.5], [0.2, 0.5], [0.65, 0.5]]) {
                            const x = r.left + r.width * rx;
                            const y = r.top + r.height * ry;
                            const hit = document.elementFromPoint(x, y);
                            if (hit && (hit === el || el.contains(hit))) { hitOk = true; break; }
                        }
                        if (!hitOk) continue;

                        const txt = (el.innerText || el.textContent || '').replace(/\s+/g, ' ').trim();
                        const isTitle = el.classList.contains('c-title');
                        const hasRealHref = /^https?:\/\//i.test(href) && !deadHrefRe.test(href);
                        out.push({
                            index: i,
                            url: dataUrl,
                            isTitle,
                            hasRealHref,
                            textLen: txt.length
                        });
                    }
                    return out;
                }
                """).WaitAsync(TimeSpan.FromSeconds(3), token);

            if (evaluated == null || evaluated.Length == 0)
                return null;

            var exts = new[] { ".apk", ".zip", ".exe", ".7z", ".rar" };
            var filtered = evaluated
                .Where(x => !exts.Any(ext => x.Url.Contains(ext, StringComparison.OrdinalIgnoreCase)))
                .ToList();

            if (filtered.Count == 0)
            {
                if (notTriggerDownload)
                    return null;
                filtered = evaluated.ToList();
            }

            // 优先级：a.c-title（真实广告主标题） > 有真实 http href 且含文案 > 有文案 > 其余兜底
            var bestTier = filtered.Where(x => x.IsTitle).ToList();
            if (bestTier.Count == 0)
                bestTier = filtered.Where(x => x.TextLen >= 4 && x.HasRealHref).ToList();
            if (bestTier.Count == 0)
                bestTier = filtered.Where(x => x.TextLen >= 4).ToList();
            if (bestTier.Count == 0)
                bestTier = filtered.Where(x => x.HasRealHref).ToList();
            if (bestTier.Count == 0)
                bestTier = filtered;

            var uMob = bestTier.Where(x => x.Url.Contains(".u-mob.", StringComparison.OrdinalIgnoreCase)).ToList();
            var pool = uMob.Count > 0 ? uMob : bestTier;
            var chosen = pool[Random.Shared.Next(pool.Count)];
            return alis.Nth(chosen.Index);
        }

        private sealed class SponsoredCandidateDto
        {
            public int Index { get; set; }
            public string Url { get; set; } = string.Empty;
            public bool IsTitle { get; set; }
            public bool HasRealHref { get; set; }
            public int TextLen { get; set; }
        }
        internal async Task<FlowControl> HandleLandingPageAsync(WorkerRunContext ctx, CancellationToken token)
        {
            ctx.RecordStage("落地页策略浏览、定位与二跳");
            token.ThrowIfCancellationRequested();
            if (ctx.LandingDispatcher == null)
                return FlowControl.Continue;
            return await ctx.LandingDispatcher.DispatchAsync(ctx, token);
        }
    }
}
