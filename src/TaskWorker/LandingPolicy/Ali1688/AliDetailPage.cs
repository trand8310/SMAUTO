using Microsoft.Playwright;
using QTP.Common.Infrastructure;
using QTP.Common;
using QTP;
using TaskWorker.Models;
using TaskWorker.PageActions;

namespace TaskWorker.LandingPolicy
{
    internal sealed class AliDetailPage(AppSettings _appSettings, TaskStatsAggregator _aggregator, AdeHelper _adeHelper)
    {
        /// <summary>
        /// 清除1688APP下载
        /// </summary>
        /// <param name="page"></param>
        /// <param name="cdpSession"></param>
        /// <returns></returns>
        private async Task ClearPageCloseBtn(IPage page, ICDPSession cdpSession)
        {
            try
            {
                //                var closeBtn = ctx.Page!.Locator(".successTipNew_close_new,.newSuccessTipNew_close_new");
                var closeBtn = page.Locator(".androidOpenModal .closeBtn, .iosOpenModal .closeIcon");
                if (await closeBtn.CountAsync() > 0)
                {
                    var target = closeBtn.First;
                    if (await target.IsVisibleAsync())
                    {
                        await WorkerTouch.TapAsync(page, cdpSession, target);
                    }
                }
            }
            catch (Exception)
            {

            }
        }

        /// <summary>
        /// 清除1688询价对话框
        /// </summary>
        /// <param name="page"></param>
        /// <param name="cdpSession"></param>
        /// <returns></returns>
        private async Task ClearSuccessTipNewCloseNew(IPage page, ICDPSession cdpSession)
        {
            try
            {
                var closeBtn = page.Locator(".successTipNew_close_new,.newSuccessTipNew_close_new,.androidOpenModal .closeBtn, .iosOpenModal .closeIcon");
                if (await closeBtn.CountAsync() > 0)
                {
                    var target = closeBtn.First;
                    if (await target.IsVisibleAsync())
                    {
                        await WorkerTouch.TapAsync(page, cdpSession, target);
                    }
                }
            }
            catch (Exception)
            {

            }
        }

        /// <summary>
        /// 1688详情页,非询价处理
        /// </summary>
        /// <param name="ctx"></param>
        /// <param name="token"></param>
        /// <returns></returns>
        private async Task TryHandleNoRfq1688Async(WorkerRunContext ctx, CancellationToken token)
        {
            try
            {
                await Task.Delay(CommonHelper.RandomRange(2500, 3500), token);
                await ClearPageCloseBtn(ctx.Page!, ctx.CdpSession!);
                await Task.Delay(CommonHelper.RandomRange(200, 300), token);
                await ClearSuccessTipNewCloseNew(ctx.Page!, ctx.CdpSession!);
                await Task.Delay(CommonHelper.RandomRange(2500, 3500), token);

                await ctx.Operator.BrowseAsync(3, 8, token);
                await Browse1688ShopAsync(ctx, preferAllProductsFirst: true, token);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch
            {
            }
            return;
        }

        /// <summary>
        /// 1688详情页,询价处理
        /// </summary>
        /// <param name="ctx"></param>
        /// <param name="token"></param>
        /// <returns></returns>
        internal async Task HandleAsync(WorkerRunContext ctx, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            if (!Uri.TryCreate(ctx.Page?.Url, UriKind.Absolute, out var uri)
                || !(uri.Host.Equals("1688.com", StringComparison.OrdinalIgnoreCase)
                    || uri.Host.EndsWith(".1688.com", StringComparison.OrdinalIgnoreCase)))
                return;

            try
            {
                // 每次进入 1688 详情页先累加分母 dsp_rfq1688，保证询价比率计算准确
                _aggregator.AddLocalMetric(ctx.Config.TaskId, "dsp_rfq1688");
                var metrics = _aggregator.GetLocalMetrics(ctx.Config.TaskId, "dsp_rfq1688", "dsp_rfq1688_click");
                if (metrics["dsp_rfq1688"] > 0)
                    ctx.Operator.Log($"1688询价比率:{(metrics["dsp_rfq1688_click"] / (double)metrics["dsp_rfq1688"] * 100):N2}%");

                bool canClick = _appSettings.Rfq1688 && (_appSettings.Rfq1688Rate == 100
                    || metrics["dsp_rfq1688_click"] == 0
                    || (metrics["dsp_rfq1688"] > 0 && (metrics["dsp_rfq1688_click"] / (double)metrics["dsp_rfq1688"]) * 100 < _appSettings.Rfq1688Rate));

                if (!canClick)
                {
                    await TryHandleNoRfq1688Async(ctx, token);
                    return;
                }

                await Task.Delay(CommonHelper.RandomRange(3500, 5500), token);
                var el = ctx.Page!.Locator("#od_xst_phone_input_val_new,#new_od_xst_phone_input_val_new");
                if (await el.CountAsync() == 0)
                {
                    var queryBtn = ctx.Page.Locator(".queryBtnTitleTop");
                    if (await queryBtn.CountAsync() == 0)
                        queryBtn = ctx.Page.GetByText("立即询价");

                    if (await queryBtn.CountAsync() > 0)
                    {
                        await WorkerTouch.TapAsync(ctx.Page, ctx.CdpSession!, queryBtn.First, timeout: 2000);
                        await Task.Delay(CommonHelper.RandomRange(1000, 1500), token);
                        el = ctx.Page.Locator("#od_xst_phone_input_val_new,#new_od_xst_phone_input_val_new");
                    }
                }

                if (await el.CountAsync() == 0)
                {
                    await TryHandleNoRfq1688Async(ctx, token);
                    return;
                }

                _aggregator.AddLocalMetric(ctx.Config.TaskId, "dsp_rfq1688_click");

                var phone = await _adeHelper.GetPhoneNumberAsync();
                if (string.IsNullOrWhiteSpace(phone))
                {
                    await TryHandleNoRfq1688Async(ctx, token);
                    return;
                }

                await ctx.Operator.InputAsync(el.First, phone, token);
                await Task.Delay(CommonHelper.RandomRange(2000, 3000), token);

                var answerContents = ctx.Page.Locator("div.new_answer_content span,div.answer_content span");
                if (await answerContents.CountAsync() > 0)
                {
                    int count = await answerContents.CountAsync();
                    var answer = answerContents.Nth(CommonHelper.RandomRange(0, count));
                    await WorkerTouch.TapAsync(ctx.Page, ctx.CdpSession!, answer.First, timeout: 2000);
                    await Task.Delay(CommonHelper.RandomRange(2000, 3000), token);
                }
                else
                {
                    var chatText = ChatTextHelper.GetChatText();
                    el = ctx.Page.Locator("textarea#new_od_xst_msg_input_val_new_message,textarea#od_xst_msg_input_val_new_message");
                    if (await el.CountAsync() > 0)
                    {
                        await ctx.Operator.InputAsync(el.First, chatText, token);
                        await Task.Delay(CommonHelper.RandomRange(2000, 3000), token);
                    }
                }

                el = ctx.Page.Locator(".new_successTipNew_wangwang_new,.successTipNew_call_new");
                if (await el.CountAsync() > 0)
                {
                    try
                    {
                        await WorkerTouch.TapAsync(ctx.Page, ctx.CdpSession!, el.First, timeout: 2000);
                        await Task.Delay(CommonHelper.RandomRange(2000, 3000), token);

                        var sms = ctx.Page.GetByText("获取验证码");
                        if (await sms.CountAsync() > 0)
                        {
                            var close1 = ctx.Page.Locator(".successTipNew_close_new,.newSuccessTipNew_close_new");
                            if (await close1.CountAsync() > 0)
                                await WorkerTouch.TapAsync(ctx.Page, ctx.CdpSession!, close1.First, timeout: 2000);
                        }
                    }
                    catch (OperationCanceledException)
                    {
                        throw;
                    }
                    catch { }

                    var close2 = ctx.Page.Locator(".successTipNew_close_new,.newSuccessTipNew_close_new,.newCloseIcon_content");
                    if (await close2.CountAsync() > 0)
                        await WorkerTouch.TapAsync(ctx.Page, ctx.CdpSession!, close2.First, timeout: 2000);
                }
                await ClearPageCloseBtn(ctx.Page, ctx.CdpSession!);
                await ClearSuccessTipNewCloseNew(ctx.Page, ctx.CdpSession!);
                await Task.Delay(CommonHelper.RandomRange(2000, 3000), token);

                await ctx.Operator.BrowseAsync(3, 8, token);
                await Browse1688ShopAsync(ctx, preferAllProductsFirst: false, token);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch { }
        }
        private async Task Browse1688ShopAsync(WorkerRunContext ctx, bool preferAllProductsFirst, CancellationToken token)
        {
            if (_appSettings.NoTrigger1688Shop && !CommonHelper.Chance(0.25))
                return;

            var selectors = preferAllProductsFirst
                ? new[] { "*:text-is('全部商品')", "*:text-is('进店看看')", "*:text-is('进店看厂')", ".recommend-container" }
                : new[] { "*:text-is('进店看看')", "*:text-is('进店看厂')", "*:text-is('全部商品')", ".recommend-container" };

            ILocator? shopEntry = null;
            foreach (var sel in selectors)
            {
                var candidate = ctx.Page!.Locator(sel);
                if (await candidate.CountAsync() > 0)
                {
                    shopEntry = candidate.First;
                    break;
                }
            }

            if (shopEntry != null)
            {
                if (!(await ctx.Operator.MoveToAsync(shopEntry, 10, token)).Ready) return;
                if (!await PageOperator.IsElementPartiallyVisibleAsync(shopEntry))
                    await WorkerTouch.ScrollFallbackAsync(ctx.Page!, shopEntry, token);

                await Task.Delay(CommonHelper.RandomRange(1000, 1500), token);
                var clickRes = await ctx.Operator.ClickAsync(shopEntry, token);
                if (!clickRes.Navigated)
                    return;

                await ClearPageCloseBtn(ctx.Page!, ctx.CdpSession!);
                await Task.Delay(CommonHelper.RandomRange(200, 300), token);
                await ClearSuccessTipNewCloseNew(ctx.Page!, ctx.CdpSession!);
                await Task.Delay(CommonHelper.RandomRange(2000, 3000), token);
                await ctx.Operator.BrowseAsync(3, 8, token);
            }

            if (ctx.TriggerDownloadSign > 0)
                return;

            // 优先从店铺商品/offer 卡片中挑选，避免落到页脚协议链接
            var detailLinks = ctx.Page!.Locator("a[href*='/offer/'],div[class^='offer-item'] a,a[href*='detail.1688.com']");
            var safeDetailIndices = await ViewportLandingInteraction.GetSafeVisibleCandidateIndicesAsync(
                detailLinks, excludeDownload: true, excludeLoginAndAppWake: true, token: token);
            if (safeDetailIndices.Length == 0)
            {
                detailLinks = ctx.Page!.Locator("a[href]");
                safeDetailIndices = await ViewportLandingInteraction.GetSafeVisibleCandidateIndicesAsync(
                    detailLinks, excludeDownload: true, excludeLoginAndAppWake: true, token: token);
            }
            if (safeDetailIndices.Length > 0)
            {
                var detailLink = detailLinks.Nth(safeDetailIndices[Random.Shared.Next(safeDetailIndices.Length)]);
                await Task.Delay(CommonHelper.RandomRange(1000, 1500), token);

                var clickRes = await ctx.Operator.ClickAsync(detailLink, token);
                if (clickRes.Downloaded || ctx.TriggerDownloadSign > 0)
                    return;
                if (clickRes.Navigated)
                {
                    await ClearPageCloseBtn(ctx.Page!, ctx.CdpSession!);
                    await Task.Delay(CommonHelper.RandomRange(200, 300), token);
                    await ClearSuccessTipNewCloseNew(ctx.Page!, ctx.CdpSession!);
                    await Task.Delay(CommonHelper.RandomRange(2000, 3000), token);
                    await ctx.Operator.BrowseAsync(3, 8, token);
                }
            }
        }
    }
}
