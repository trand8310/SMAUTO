using Microsoft.Playwright;
using QTP.Common;
using TaskWorker.Models;

namespace TaskWorker.LandingPolicy
{
    /// <summary>
    /// 默认落地页处理策略：根据 URL 与页面内容特征自动分流为
    /// 游戏 APP 下载页、金融/借贷 APP 下载页、通用 APP 下载页与普通内容/资讯页，
    /// 分别采用差异化阅读节奏、安全页内微交互与严格的下载开关控制。
    /// </summary>
    public sealed class DefaultLandingPageStrategy : ILandingPageStrategy
    {
        private const string GenericOverlayCloseSelector =
            ".close-btn, .modal-close, .popup-close, .dialog-close, [class*='closeBtn'], [class*='close-icon'], [aria-label='关闭']";

        private const string GameSafeTabSelector =
            ".tab-item, .nav-item, [class*='gift'] [class*='tab'], [class*='role'] [class*='item'], [class*='screenshot'] [class*='tab']";

        private const string FinanceSafeOptionSelector =
            ".amount-item, .period-item, .term-item, .money-item, [class*='amount'] [class*='item'], [class*='period'] [class*='item'], [class*='quota'] [class*='option']";

        public bool CanHandle(string url) => true;

        public async Task<FlowControl> HandleAsync(WorkerRunContext ctx, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            var page = ctx.Page;
            if (page == null || page.IsClosed) return FlowControl.Continue;
            if (LandingPageInteractionHelper.IsAuthOrChallengeUrl(page.Url))
            {
                ctx.Operator.Log("默认策略: 识别为登录/验证页，跳过操作");
                return FlowControl.Continue;
            }

            await Task.Delay(CommonHelper.RandomRange(700, 1300), token);
            if (page.IsClosed || !ReferenceEquals(ctx.Page, page)) return FlowControl.Continue;

            var inspection = await AppDownloadLandingClassifier.InspectPageAsync(page, token);
            ctx.Operator.Log($"默认策略: 页面分类={inspection.Category} ({inspection.Reason}), NotTriggerDownload={ctx.Config.NotTriggerDownload}");

            return inspection.Category switch
            {
                LandingPageCategory.CustomerServiceChat => await CustomerServiceLandingPageStrategy.HandleChatInteractionAsync(ctx, "嵌入式客服页", token),
                LandingPageCategory.GameAppDownload => await HandleAppDownloadPageAsync(ctx, inspection, "游戏APP落地页", LandingBrowseProfile.GameDownload, GameSafeTabSelector, "玩法/福利标签", 35, token),
                LandingPageCategory.FinanceAppDownload => await HandleAppDownloadPageAsync(ctx, inspection, "金融APP落地页", LandingBrowseProfile.FinanceDownload, FinanceSafeOptionSelector, "额度/期数测算选项", 50, token),
                LandingPageCategory.GeneralAppDownload => await HandleAppDownloadPageAsync(ctx, inspection, "APP下载落地页", LandingBrowseProfile.GeneralAppDownload, null, null, 0, token),
                LandingPageCategory.ListOrFeedPage => await HandleGenericListPageAsync(ctx, token),
                LandingPageCategory.BrandActivity => await HandleBrandActivityPageAsync(ctx, token),
                _ => await HandleGeneralContentPageAsync(ctx, token)
            };
        }

        private async Task<FlowControl> HandleAppDownloadPageAsync(
            WorkerRunContext ctx,
            LandingPageInspection inspection,
            string label,
            LandingBrowseProfile browseProfile,
            string? safeTabSelector,
            string? safeTabLabel,
            int safeTabChancePercent,
            CancellationToken token)
        {
            var page = ctx.Page!;
            var initialUrl = page.Url;

            // 先按对应品类节奏自然阅读（短单屏下载页静止观看，不空滑）
            if (!await ViewportLandingInteraction.BrowseAsync(ctx, label, token, browseProfile))
                return ctx.TriggerDownloadSign > 0 ? FlowControl.EndTask : FlowControl.Continue;

            if (ctx.TriggerDownloadSign > 0) return FlowControl.EndTask;
            if (page.IsClosed || !ReferenceEquals(ctx.Page, page) || page.Url != initialUrl)
                return FlowControl.Continue;

            // 可选安全页内微交互（例如金融页切借款期数、游戏页切角色/截图标签），绝不点登录/下载/表单提交
            if (!string.IsNullOrWhiteSpace(safeTabSelector) && !string.IsNullOrWhiteSpace(safeTabLabel))
            {
                await LandingPageInteractionHelper.TryTapSafeInPageControlAsync(
                    ctx, label, safeTabSelector, safeTabLabel, token, chancePercent: safeTabChancePercent);
                if (ctx.TriggerDownloadSign > 0) return FlowControl.EndTask;
            }

            // 严格遵守禁止触发下载配置
            if (ctx.Config.NotTriggerDownload)
            {
                ctx.Operator.Log($"{label}: 已开启禁止触发下载(NotTriggerDownload=true)，跳过下载按钮仅保持自然阅读");
                return FlowControl.Continue;
            }

            // 金融页更为审慎：并非每次访问都直接点下载，约 70% 触发主下载 CTA；游戏/通用下载页约 85%
            int clickChance = inspection.Category == LandingPageCategory.FinanceAppDownload ? 70 : 85;
            if (Random.Shared.Next(100) >= clickChance)
            {
                ctx.Operator.Log($"{label}: 本次模拟阅读后不点击下载，继续自然停留");
                return FlowControl.Continue;
            }

            var pauseBeforeTap = TimeSpan.FromMilliseconds(Random.Shared.Next(750, 1550));
            await Task.Delay(pauseBeforeTap, token);
            ctx.human.Session.RecordObserve(pauseBeforeTap);

            if (page.IsClosed || !ReferenceEquals(ctx.Page, page) || page.Url != initialUrl)
                return ctx.TriggerDownloadSign > 0 ? FlowControl.EndTask : FlowControl.Continue;

            var cta = await AppDownloadLandingClassifier.FindVisibleDownloadCtaAsync(page, inspection.Category, token);
            if (cta == null)
            {
                ctx.Operator.Log($"{label}: 当前视口未找到未被遮挡的主下载按钮，继续停留阅读");
                return FlowControl.Continue;
            }

            try
            {
                ctx.Operator.Log($"{label}: 定位到当前视口主下载按钮，执行真实触屏点击");
                var click = await ctx.Operator.ClickAsync(cta, token);
                ctx.Operator.Log($"{label}: 主下载按钮点击结果={click.Outcome}, 原因={click.Reason}");
                if (click.Downloaded || ctx.TriggerDownloadSign > 0)
                    return FlowControl.EndTask;

                // 部分游戏/金融落地页首次点击主按钮只弹出“确认下载安卓版”二次弹层，最多确认一次，绝不死循环
                if (!click.Navigated && !page.IsClosed && ReferenceEquals(ctx.Page, page) && page.Url == initialUrl)
                {
                    await Task.Delay(CommonHelper.RandomRange(650, 1150), token);
                    var confirmCta = await AppDownloadLandingClassifier.FindVisibleDownloadCtaAsync(page, inspection.Category, token);
                    if (confirmCta != null)
                    {
                        try
                        {
                            var sameElement = await page.EvaluateAsync<bool>("([a, b]) => a === b", new object[] { cta, confirmCta });
                            if (!sameElement)
                            {
                                ctx.Operator.Log($"{label}: 检测到二次确认下载弹窗按钮，执行单次确认点击");
                                var confirmClick = await ctx.Operator.ClickAsync(confirmCta, token);
                                ctx.Operator.Log($"{label}: 二次下载确认结果={confirmClick.Outcome}, 原因={confirmClick.Reason}");
                                if (confirmClick.Downloaded || ctx.TriggerDownloadSign > 0)
                                    return FlowControl.EndTask;
                            }
                        }
                        catch (OperationCanceledException) { throw; }
                        catch { }
                        finally
                        {
                            try { await confirmCta.DisposeAsync(); } catch { }
                        }
                    }
                }
            }
            finally
            {
                try { await cta.DisposeAsync(); } catch { }
            }

            return ctx.TriggerDownloadSign > 0 ? FlowControl.EndTask : FlowControl.Continue;
        }

        private async Task<FlowControl> HandleGenericListPageAsync(WorkerRunContext ctx, CancellationToken token)
        {
            var page = ctx.Page!;
            var initialUrl = page.Url;

            await LandingPageInteractionHelper.TryDismissOverlayAsync(ctx, "通用列表页", GenericOverlayCloseSelector, token);
            if (!await ViewportLandingInteraction.BrowseAsync(ctx, "通用列表页", token, LandingBrowseProfile.GenericList))
                return ctx.TriggerDownloadSign > 0 ? FlowControl.EndTask : FlowControl.Continue;

            if (page.IsClosed || !ReferenceEquals(ctx.Page, page) || page.Url != initialUrl)
                return ctx.TriggerDownloadSign > 0 ? FlowControl.EndTask : FlowControl.Continue;

            await LandingPageInteractionHelper.TryTapSafeInPageControlAsync(
                ctx, "通用列表页", ".tab-item, .filter-item, .category-item, .sort-item, [class*='tab'] [class*='item']",
                "分类/筛选切换", token, chancePercent: 28);
            if (ctx.TriggerDownloadSign > 0) return FlowControl.EndTask;
            if (page.IsClosed || !ReferenceEquals(ctx.Page, page) || page.Url != initialUrl)
                return FlowControl.Continue;

            var cards = await AppDownloadLandingClassifier.FindVisibleListCardsAsync(
                page, excludeDownload: ctx.Config.NotTriggerDownload || true, token: token);
            try
            {
                if (cards.Count > 0)
                {
                    var pick = cards[Random.Shared.Next(cards.Count)];
                    ctx.Operator.Log($"通用列表页: 当前视口安全列表卡片={cards.Count}，随机选择直接触屏点击");
                    var click = await ctx.Operator.ClickAsync(pick, token);
                    ctx.Operator.Log($"通用列表页: 列表卡片点击结果={click.Outcome}, 原因={click.Reason}");
                    if (click.Downloaded || ctx.TriggerDownloadSign > 0)
                        return FlowControl.EndTask;
                    return FlowControl.Continue;
                }
            }
            finally
            {
                foreach (var h in cards)
                {
                    try { await h.DisposeAsync(); } catch { }
                }
            }

            return await HandleGeneralContentPageAsync(ctx, token);
        }

        private async Task<FlowControl> HandleBrandActivityPageAsync(WorkerRunContext ctx, CancellationToken token)
        {
            var page = ctx.Page!;
            var initialUrl = page.Url;

            await LandingPageInteractionHelper.TryDismissOverlayAsync(ctx, "品牌活动页", GenericOverlayCloseSelector, token);
            if (!await ViewportLandingInteraction.BrowseAsync(ctx, "品牌活动页", token, LandingBrowseProfile.BrandActivity))
                return ctx.TriggerDownloadSign > 0 ? FlowControl.EndTask : FlowControl.Continue;

            if (page.IsClosed || !ReferenceEquals(ctx.Page, page) || page.Url != initialUrl)
                return ctx.TriggerDownloadSign > 0 ? FlowControl.EndTask : FlowControl.Continue;

            await LandingPageInteractionHelper.TryTapSafeInPageControlAsync(
                ctx, "品牌活动页", ".tab-item, .nav-tab, [role='tab'], [class*='tab'] [class*='item']",
                "活动说明/楼层切换", token, chancePercent: 40);
            if (ctx.TriggerDownloadSign > 0) return FlowControl.EndTask;

            // 品牌/官方活动页以深度阅读为主，仅 35% 概率在视口内点击安全内容链接
            if (Random.Shared.Next(100) >= 35)
            {
                ctx.Operator.Log("品牌活动页: 本次保持在活动页内深度阅读");
                return FlowControl.Continue;
            }

            using var budget = CancellationTokenSource.CreateLinkedTokenSource(token);
            budget.CancelAfter(4500);
            var handles = await CenterClickableFinder.FindCandidatesAsync(
                page, cancellationToken: budget.Token, excludeDownloadLinks: true);
            try
            {
                if (handles.Count > 0)
                {
                    var pick = handles[Random.Shared.Next(handles.Count)];
                    var click = await ctx.Operator.ClickAsync(pick, token);
                    ctx.Operator.Log($"品牌活动页: 视口安全链接点击结果={click.Outcome}, 原因={click.Reason}");
                    if (click.Downloaded || ctx.TriggerDownloadSign > 0)
                        return FlowControl.EndTask;
                }
            }
            catch (OperationCanceledException) when (!token.IsCancellationRequested) { }
            finally
            {
                foreach (var h in handles)
                {
                    try { await h.DisposeAsync(); } catch { }
                }
            }

            return FlowControl.Continue;
        }

        private async Task<FlowControl> HandleGeneralContentPageAsync(WorkerRunContext ctx, CancellationToken token)
        {
            var page = ctx.Page!;
            var initialUrl = page.Url;

            await LandingPageInteractionHelper.TryDismissOverlayAsync(ctx, "普通落地页", GenericOverlayCloseSelector, token);
            if (!await ViewportLandingInteraction.BrowseAsync(ctx, "普通落地页", token, LandingBrowseProfile.ArticleReading))
                return ctx.TriggerDownloadSign > 0 ? FlowControl.EndTask : FlowControl.Continue;

            if (page.IsClosed || !ReferenceEquals(ctx.Page, page) || page.Url != initialUrl)
                return ctx.TriggerDownloadSign > 0 ? FlowControl.EndTask : FlowControl.Continue;

            using var budget = CancellationTokenSource.CreateLinkedTokenSource(token);
            var ct = budget.Token;
            try
            {
                budget.CancelAfter(5000);
                var offerItems = OfferTargetResolver.Resolve(ctx.Operator.Page);
                if (offerItems != null)
                {
                    var safeIndices = await ViewportLandingInteraction.GetSafeVisibleCandidateIndicesAsync(
                        offerItems,
                        excludeDownload: ctx.Config.NotTriggerDownload,
                        excludeLoginAndAppWake: true,
                        token: ct);
                    if (safeIndices.Length > 0)
                    {
                        var pickIdx = safeIndices[Random.Shared.Next(safeIndices.Length)];
                        budget.CancelAfter(Timeout.Infinite);
                        ctx.Operator.Log($"默认策略: 命中站点候选={safeIndices.Length}，随机选择[{pickIdx}]直接触屏点击");
                        var click = await ctx.Operator.ClickAsync(offerItems.Nth(pickIdx), token);
                        ctx.Operator.Log($"默认策略: 点击结果={click.Outcome}, 原因={click.Reason}");
                        return (click.Downloaded || ctx.TriggerDownloadSign > 0) ? FlowControl.EndTask : FlowControl.Continue;
                    }
                }

                // 普通资讯/商家页按约 60% 概率在当前视口点选一个安全内容链接二跳，其余保持留在当前页深读
                if (Random.Shared.Next(100) >= 60)
                {
                    ctx.Operator.Log("普通落地页: 本次保持在当前页阅读，不额外二跳");
                    return FlowControl.Continue;
                }

                var handles = await CenterClickableFinder.FindCandidatesAsync(
                    page, cancellationToken: ct, excludeDownloadLinks: true);
                try
                {
                    if (handles.Count > 0)
                    {
                        var pick = handles[Random.Shared.Next(handles.Count)];
                        ct.ThrowIfCancellationRequested();
                        if (page.IsClosed || !ReferenceEquals(ctx.Page, page) || page.Url != initialUrl)
                            return FlowControl.Continue;
                        budget.CancelAfter(Timeout.Infinite);
                        ctx.Operator.Log($"普通落地页: 当前视口安全可点候选={handles.Count}，随机选择二跳阅读");
                        var click = await ctx.Operator.ClickAsync(pick, token);
                        ctx.Operator.Log($"普通落地页: 二跳点击结果={click.Outcome}, 原因={click.Reason}");
                        if (click.Downloaded || ctx.TriggerDownloadSign > 0) return FlowControl.EndTask;
                    }
                }
                finally
                {
                    foreach (var h in handles)
                    {
                        try { await h.DisposeAsync(); } catch { }
                    }
                }
            }
            catch (OperationCanceledException) when (!token.IsCancellationRequested)
            {
                ctx.Operator.Log("普通落地页: 目标筛选预算耗尽，继续停留流程");
            }

            return FlowControl.Continue;
        }
    }
}
