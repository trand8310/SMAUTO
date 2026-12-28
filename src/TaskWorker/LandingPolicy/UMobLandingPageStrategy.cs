using QTP.Common;
using TaskWorker.Models;

namespace TaskWorker.LandingPolicy
{
    public sealed class UMobLandingPageStrategy : ILandingPageStrategy
    {
        public bool CanHandle(string url) => url.StartsWith("https://site.u-mob.cn/", StringComparison.OrdinalIgnoreCase);

        public async Task<FlowControl> HandleAsync(WorkerRunContext ctx, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            var page = ctx.Page;
            if (page == null || page.IsClosed || !CanHandle(page.Url)) return FlowControl.Continue;

            await ViewportLandingInteraction.BrowseAsync(ctx, "UMob", token, LandingBrowseProfile.GeneralAppDownload);
            if (ctx.TriggerDownloadSign > 0) return FlowControl.EndTask;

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

            if (!ctx.Config.NotTriggerDownload)
            {
                var button = page.Locator(":text('下载')");
                var downloadIndices = await ViewportLandingInteraction.GetVisibleCandidateIndicesAsync(button, token);
                if (downloadIndices.Length > 0 && Random.Shared.Next(100) < 50)
                {
                    var click = await ctx.Operator.ClickAsync(button.Nth(downloadIndices[0]), token);
                    ctx.Operator.Log($"UMob: 下载按钮点击结果={click.Outcome}, 原因={click.Reason}");
                    if (click.Downloaded || ctx.TriggerDownloadSign > 0)
                        return FlowControl.EndTask;
                    await Task.Delay(CommonHelper.RandomRange(1500, 2800), token);
                }
            }

            return FlowControl.Continue;
        }
    }
}
