using HumanTouchP3.Input;
using QTP.Common;
using TaskWorker.Models;

namespace TaskWorker.LandingPolicy
{
    public sealed class AiStudyLandingPageStrategy : ILandingPageStrategy
    {
        public bool CanHandle(string url) => url.StartsWith("https://aistudy.baidu.com/", StringComparison.OrdinalIgnoreCase);

        public async Task<FlowControl> HandleAsync(WorkerRunContext ctx, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            await Task.Delay(CommonHelper.RandomRange(1000, 1500), token);

            var recommend = ctx.Page!.Locator(".recommend-adlist .waterfall-column");
            var count = await recommend.CountAsync();

            if (count == 0)
            {
                var ok1 = await WorkerTouch.FindItemAndClickAsync(ctx.Page, ctx.CdpSession!, ".search-page-container input");
                var ok2 = ok1 && await WorkerTouch.FindItemAndClickAsync(ctx.Page, ctx.CdpSession!, ".search-page-container .search");

                if (ok2)
                {
                    var retry = await RetryPolicy.ExecuteBoolAsync(
                        async ct =>
                        {
                            ct.ThrowIfCancellationRequested();

                            recommend = ctx.Page.Locator(".recommend-adlist .waterfall-column");
                            count = await recommend.CountAsync();
                            if (count > 0)
                                return true;

                            if (await WorkerTouch.FindItemAndClickAsync(ctx.Page, ctx.CdpSession!, ".no-result-btn"))
                                await Task.Delay(1500, ct);

                            return false;
                        },
                        maxAttempts: 5,
                        token: token);

                    if (retry.IsSuccess)
                    {
                        recommend = ctx.Page.Locator(".recommend-adlist .waterfall-column");
                        count = await recommend.CountAsync();
                    }
                }
            }

            if (count > 0)
            {
                var item = recommend.Nth(CommonHelper.RandomRange(0, count));

                var movement = await ctx.Operator.MoveToAsync(item, 10, token);
                if (!movement.Ready) return FlowControl.Continue;

                await Task.Delay(CommonHelper.RandomRange(1000, 1500), token);
                await ctx.Operator.ClickAsync(item, token);
            }

            return FlowControl.Continue;
        }
    }
}
