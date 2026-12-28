using HumanTouchP3.Input;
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

            await ctx.Operator.BrowseAsync(3, 5, token);

            var tagItems = ctx.Page!.Locator(".tag-panel .tag-item");
            var count = await tagItems.CountAsync();
            if (count > 0)
            {
                var clickCount = CommonHelper.RandomRange(1, count);
                var indices = Enumerable.Range(0, count)
                    .OrderBy(_ => Guid.NewGuid())
                    .Take(clickCount)
                    .ToList();

                foreach (var i in indices)
                {
                    token.ThrowIfCancellationRequested();
                    await WorkerTouch.TapAsync(ctx.Page, ctx.CdpSession!, tagItems.Nth(i));
                    await Task.Delay(CommonHelper.RandomRange(1000, 1500), token);
                }
            }

            if (!ctx.Config.NotTriggerDownload)
            {
                var button = ctx.Page.Locator(":text('下载')");
                if (await button.CountAsync() > 0)
                {
                    if (new[] { 1, 3, 5, 7, 9 }.Contains(CommonHelper.RandomRange(0, 10)))
                    {
                        await WorkerTouch.TapAsync(ctx.Page, ctx.CdpSession!, button.First);
                        await Task.Delay(CommonHelper.RandomRange(2000, 3500), token);
                    }
                }
            }

            return FlowControl.Continue;
        }
    }

}
