using QTP.Common;
using TaskWorker.Models;

namespace TaskWorker.LandingPolicy
{
    /// <summary>
    /// UC 汇川(site.u-mob.cn)落地页策略：先识别实际承载业务类型（游戏下载/金融APP/通用下载），
    /// 按差异化节奏阅读并交互安全标签，再严格依据 NotTriggerDownload 决定是否触发主下载按钮。
    /// </summary>
    public sealed class UMobLandingPageStrategy : ILandingPageStrategy
    {
        public bool CanHandle(string url) => url.StartsWith("https://site.u-mob.cn/", StringComparison.OrdinalIgnoreCase);

        public async Task<FlowControl> HandleAsync(WorkerRunContext ctx, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            var page = ctx.Page;
            if (page == null || page.IsClosed || !CanHandle(page.Url)) return FlowControl.Continue;

            var inspection = await AppDownloadLandingClassifier.InspectPageAsync(page, token);
            var browseProfile = inspection.Category switch
            {
                LandingPageCategory.GameAppDownload => LandingBrowseProfile.GameDownload,
                LandingPageCategory.FinanceAppDownload => LandingBrowseProfile.FinanceDownload,
                _ => LandingBrowseProfile.GeneralAppDownload
            };
            ctx.Operator.Log($"UMob: 页面分类={inspection.Category} ({inspection.Reason}), NotTriggerDownload={ctx.Config.NotTriggerDownload}");

            await ViewportLandingInteraction.BrowseAsync(ctx, "UMob", token, browseProfile);
            if (ctx.TriggerDownloadSign > 0) return FlowControl.EndTask;
            if (page.IsClosed || !ReferenceEquals(ctx.Page, page)) return FlowControl.Continue;

            var tagItems = page.Locator(".tag-panel .tag-item");
            var visibleTags = await ViewportLandingInteraction.GetSafeVisibleCandidateIndicesAsync(
                tagItems, excludeDownload: true, excludeLoginAndAppWake: true, token: token);
            if (visibleTags.Length > 0)
            {
                var clickCount = CommonHelper.RandomRange(1, Math.Min(visibleTags.Length, 3) + 1);
                var picked = visibleTags.OrderBy(_ => Random.Shared.Next()).Take(clickCount).ToList();
                foreach (var i in picked)
                {
                    token.ThrowIfCancellationRequested();
                    if (page.IsClosed || !ReferenceEquals(ctx.Page, page)) return FlowControl.Continue;
                    await ctx.human.Engine.TapAsync(page, ctx.CdpSession!, tagItems.Nth(i), cancellationToken: token);
                    await Task.Delay(CommonHelper.RandomRange(900, 1500), token);
                    if (ctx.TriggerDownloadSign > 0) return FlowControl.EndTask;
                }
            }

            if (ctx.Config.NotTriggerDownload)
            {
                ctx.Operator.Log("UMob: 已开启禁止触发下载(NotTriggerDownload=true)，跳过下载按钮");
                return FlowControl.Continue;
            }

            int triggerChance = inspection.Category == LandingPageCategory.FinanceAppDownload ? 55 : 65;
            if (Random.Shared.Next(100) < triggerChance)
            {
                var cta = await AppDownloadLandingClassifier.FindVisibleDownloadCtaAsync(page, inspection.Category, token);
                if (cta != null)
                {
                    try
                    {
                        var click = await ctx.Operator.ClickAsync(cta, token);
                        ctx.Operator.Log($"UMob: 主下载按钮点击结果={click.Outcome}, 原因={click.Reason}");
                        if (click.Downloaded || ctx.TriggerDownloadSign > 0)
                            return FlowControl.EndTask;
                    }
                    finally
                    {
                        try { await cta.DisposeAsync(); } catch { }
                    }
                }
                else
                {
                    var button = page.Locator(":text('下载')");
                    var downloadIndices = await ViewportLandingInteraction.GetVisibleCandidateIndicesAsync(button, token);
                    if (downloadIndices.Length > 0)
                    {
                        var click = await ctx.Operator.ClickAsync(button.Nth(downloadIndices[0]), token);
                        ctx.Operator.Log($"UMob: 文本下载按钮点击结果={click.Outcome}, 原因={click.Reason}");
                        if (click.Downloaded || ctx.TriggerDownloadSign > 0)
                            return FlowControl.EndTask;
                    }
                }
            }

            return FlowControl.Continue;
        }
    }
}
