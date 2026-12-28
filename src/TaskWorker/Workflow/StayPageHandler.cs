using HumanTouchP3.Input;
using Microsoft.Playwright;
using QTP.Common;
using TaskWorker.LandingPolicy;
using TaskWorker.Models;

namespace TaskWorker.Workflow
{
    internal sealed class StayPageHandler(AliDetailPage ali, QianhuPage qianhu, LouisVuittonPage louis)
    {
        internal async Task<FlowControl> ExecuteTaskSleepPhaseAsync(WorkerRunContext ctx, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            ctx.Config.LinkedCts.Token.ThrowIfCancellationRequested();
            if (!TaskWorker.PageActions.OptionalPageOperation.CanContinue(ctx, token))
            {
                ctx.LastFailureReason = "Page or browser unavailable before stay";
                return FlowControl.Failed;
            }

            if (ctx.Page!.Url.Contains("1688.com") && ctx.Page.Url.Contains("_tmd_") && ctx.Page!.Url.Contains("punish?x5secdata"))
            {
                ctx.LastFailureReason = "Page requires verification";
                return FlowControl.Failed;
            }

            if (ctx.DebugSession == null && ctx.JumpClick && ctx.PageTriggerClick)
            {
                await ctx.Operator.OptionalAsync("1688 detail", () => ali.HandleAsync(ctx, token), token);
                await ctx.Operator.OptionalAsync("Qianhu detail", () => qianhu.HandleAsync(ctx, token), token);
                await ctx.Operator.OptionalAsync("Louisvuitton detail", () => louis.HandleAsync(ctx, token), token);
                await ctx.Operator.OptionalAsync("Second-hop landing", () => HandleSecondHopDestinationAsync(ctx, token), token);
            }

            if (ctx.TriggerDownloadSign > 0)
                return FlowControl.EndTask;

            if (ctx.Page!.Url.StartsWith("https://login.m.taobao.com")
                || ctx.Page.Url.StartsWith("https://havanalogin.taobao.com")
                || ctx.Page.Url.StartsWith("https://plogin.m.jd.com"))
            {
                ctx.LastFailureReason = "Login required";
                return FlowControl.Failed;
            }
            if (ctx.Page!.Url.StartsWith("https://h5.m.taobao.com"))
            {
                if (await ctx.Page.GetByText("获取验证码").CountAsync() > 0)
                {
                    ctx.LastFailureReason = "Verification required";
                    return FlowControl.Failed;
                }
            }
            // 停留阶段前先探测页面是否存在有效纵向滚动空间：短页/单屏下载页直接静止阅读，避免多余空滑
            bool? hasVerticalScroll = await TaskWorker.PageActions.EntryScrollProbe.HasScrollSpaceAsync(ctx.Page!, token);
            var canSwipe = hasVerticalScroll != false;

            var stay = System.Diagnostics.Stopwatch.StartNew();

            // 刚跳入详情/落地页后先自然停顿 1.2~2.2s（受 SleepMs 上限约束），避开页面 JS 水合抖动期，
            // 并避免与下方 while 循环紧贴双连滑导致 touchMove 队列阻塞。
            if (canSwipe && ctx.JumpClick && ctx.PageTriggerClick && ctx.Config.SleepMs >= 1800)
            {
                var settleMs = (int)Math.Min(Random.Shared.Next(1200, 2201), Math.Max(0, ctx.Config.SleepMs - stay.ElapsedMilliseconds));
                if (settleMs > 0)
                    await Task.Delay(settleMs, token);
                if (ctx.TriggerDownloadSign > 0) return FlowControl.EndTask;
            }

            ctx.Operator.Log(canSwipe ? "延时停留" : "延时停留(短页无滚动空间，静态自然阅读)");
            var loop = 0;
            var (pauseMinMs, pauseMaxMs) = GetStayPauseRangeMs(ctx.Page!.Url);

            while (stay.ElapsedMilliseconds < Math.Max(0, ctx.Config.SleepMs))
            {
                token.ThrowIfCancellationRequested();
                ctx.Config.LinkedCts.Token.ThrowIfCancellationRequested();
                if (!TaskWorker.PageActions.OptionalPageOperation.CanContinue(ctx, token))
                    throw new PlaywrightException("Stay phase page or browser is no longer available");
                loop++;

                if (canSwipe)
                {
                    ctx.Operator.Log("滑动操作");
                    using var remaining = CancellationTokenSource.CreateLinkedTokenSource(token);
                    remaining.CancelAfter(TimeSpan.FromMilliseconds(Math.Max(1, ctx.Config.SleepMs - stay.ElapsedMilliseconds)));
                    HumanSwipeTrace? detailTrace = null;
                    var operationOk = await ctx.Operator.OptionalAsync("Stay swipe", async () =>
                        detailTrace = await ctx.human.BrowseDetailOnceAsync(ctx.Page!, ctx.CdpSession!, remaining.Token), token);
                    canSwipe = operationOk && detailTrace?.ScrollChanged == true;
                    if (!canSwipe) ctx.Operator.Log("停留滑动未完成，本轮剩余时间改为静态阅读");
                }
                if (stay.ElapsedMilliseconds >= ctx.Config.SleepMs) break;
                await Task.Delay((int)Math.Min(Random.Shared.Next(pauseMinMs, pauseMaxMs + 1), Math.Max(0, ctx.Config.SleepMs - stay.ElapsedMilliseconds)), token);
                if (ctx.TriggerDownloadSign > 0) return FlowControl.EndTask;
            }

            ctx.Operator.Log("动作完成");
            if (ctx.Config.TotalPV > 1 && ctx.JumpClick && !ctx.AdHit)
                return FlowControl.NextPv;
            return FlowControl.EndTask;
        }

        private static (int MinMs, int MaxMs) GetStayPauseRangeMs(string? url)
        {
            if (string.IsNullOrWhiteSpace(url) || !Uri.TryCreate(url, UriKind.Absolute, out var uri))
                return (1600, 2600);
            var host = uri.Host.ToLowerInvariant();
            if (host.EndsWith("1688.com", StringComparison.Ordinal) || host == "b2b.baidu.com")
                return (1900, 3200);
            if (host.EndsWith("taobao.com", StringComparison.Ordinal) || host.EndsWith("tmall.com", StringComparison.Ordinal))
                return (1400, 2500);
            if (host.EndsWith("jd.com", StringComparison.Ordinal))
                return (1600, 2900);
            return (1700, 2800);
        }
        private static async Task HandleSecondHopDestinationAsync(WorkerRunContext ctx, CancellationToken token)
        {
            var page = ctx.Page;
            if (page == null || page.IsClosed || ctx.TriggerDownloadSign > 0) return;
            var url = page.Url;
            if (LandingPageInteractionHelper.IsAuthOrChallengeUrl(url))
            {
                ctx.Operator.Log("二跳边界保护: 落入登录/验证页，跳过一切点击");
                return;
            }
            if (LandingPageInteractionHelper.IsLegalOrAgreementUrl(url))
            {
                ctx.Operator.Log("二跳边界保护: 落入协议/条款页，只读停留，不追加点击");
                return;
            }

            // 0) 已按域名定制的二跳落地页：叮咚聚合下载页、华为开发者官方活动页。
            if (AabcxLandingPageStrategy.IsLandingUrl(url))
            {
                await new AabcxLandingPageStrategy().HandleAsync(ctx, token);
                return;
            }
            if (HuaweiDeveloperLandingPageStrategy.IsDeveloperHost(url))
            {
                await new HuaweiDeveloperLandingPageStrategy().HandleAsync(ctx, token);
                return;
            }

            // 1) 二跳落到独立客服对话页（商桥/爱番番/53KF/快商通/美洽等）或嵌入式客服页
            if (CustomerServiceLandingPageStrategy.IsKnownCustomerServiceUrl(url))
            {
                await CustomerServiceLandingPageStrategy.HandleChatInteractionAsync(ctx, "二跳客服页", token);
                return;
            }

            // 2) 二跳落到百度爱采购商品详情页 (/m/aitf/land)
            if (Uri.TryCreate(url, UriKind.Absolute, out var uri)
                && string.Equals(uri.Host, "b2b.baidu.com", StringComparison.OrdinalIgnoreCase)
                && BaiduB2BLandingPageStrategy.ClassifyUrl(url) == BaiduB2BLandingPageStrategy.B2BPageKind.ProductDetail)
            {
                await LandingPageInteractionHelper.TryDismissOverlayAsync(
                    ctx, "爱采购二跳详情", ".download-close, .modal-close, .close-icon, [class*='close']", token, budgetMs: 2200);
                await LandingPageInteractionHelper.TryTapSafeInPageControlAsync(
                    ctx, "爱采购二跳详情", ".detail-tab-item, .nav-tab-item, [class*='tab-item']", "参数/详情查看", token, chancePercent: 35);
                return;
            }

            // 3) 二跳落到第三方营销页（如 jbp_pkg/package APP下载落地页或嵌入客服页）：做一次轻检测并按需交互
            if (Uri.TryCreate(url, UriKind.Absolute, out var otherUri)
                && !otherUri.Host.EndsWith("1688.com", StringComparison.OrdinalIgnoreCase)
                && !otherUri.Host.EndsWith("taobao.com", StringComparison.OrdinalIgnoreCase)
                && !otherUri.Host.EndsWith("tmall.com", StringComparison.OrdinalIgnoreCase)
                && !otherUri.Host.EndsWith("jd.com", StringComparison.OrdinalIgnoreCase))
            {
                var inspect = await AppDownloadLandingClassifier.InspectPageAsync(page, token);
                if (inspect.Category == LandingPageCategory.CustomerServiceChat)
                {
                    await CustomerServiceLandingPageStrategy.HandleChatInteractionAsync(ctx, "二跳嵌入客服页", token);
                }
                else if (inspect.Category is LandingPageCategory.GameAppDownload or LandingPageCategory.FinanceAppDownload or LandingPageCategory.GeneralAppDownload)
                {
                    ctx.Operator.Log($"二跳落地页识别为 {inspect.Category} ({inspect.Reason}), NotTriggerDownload={ctx.Config.NotTriggerDownload}");
                    if (!ctx.Config.NotTriggerDownload && Random.Shared.Next(100) < 60)
                    {
                        var readBeforeTap = TimeSpan.FromMilliseconds(Random.Shared.Next(1400, 2600));
                        await Task.Delay(readBeforeTap, token);
                        ctx.human.Session.RecordObserve(readBeforeTap);
                        var cta = await AppDownloadLandingClassifier.FindVisibleDownloadCtaAsync(page, inspect.Category, token);
                        if (cta != null)
                        {
                            try
                            {
                                var click = await ctx.Operator.ClickAsync(cta, token);
                                ctx.Operator.Log($"二跳下载落地页: 主按钮点击结果={click.Outcome}, 原因={click.Reason}");
                            }
                            finally
                            {
                                try { await cta.DisposeAsync(); } catch { }
                            }
                        }
                    }
                }
            }
        }

        private async Task TryHandleAllAsync(WorkerRunContext ctx, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            var b = ctx.ActivePage;
            if (b == null || b.Page.IsClosed) return;
            await ctx.human.SwipeByIntentAsync(b.Page, b.Session, SwipeIntent.Reading, token);
        }
    }
}
