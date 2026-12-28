using HumanTouchP3.Input;
using QTP.Common;
using TaskWorker.Models;

namespace TaskWorker.LandingPolicy
{
    /// <summary>
    /// 默认的落地页处理策略
    /// </summary>
    public sealed class DefaultLandingPageStrategy : ILandingPageStrategy
    {
        public bool CanHandle(string url) => true;

        public async Task<FlowControl> HandleAsync(WorkerRunContext ctx, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            await Task.Delay(CommonHelper.RandomRange(1000, 1500), token);
            var offerItems = OfferTargetResolver.Resolve(ctx.Operator.Page);

            if (!ctx.Page!.Url.StartsWith("https://plogin.m.jd.com/"))
            {
                if (offerItems != null && await offerItems.CountAsync() > 0)
                {
                    int count = await offerItems.CountAsync();
                    var item = offerItems.Nth(CommonHelper.RandomRange(0, count));

                    var movement = await ctx.Operator.MoveToAsync(item, 10, token);

                    if (!movement.Ready)
                    {
                        ctx.Operator.Log($"目标未到位，跳过点击: {movement.Status}, {movement.Reason}");
                        return FlowControl.Continue;
                    }

                    await Task.Delay(CommonHelper.RandomRange(1000, 1500), token);

                    var text = await item.InnerTextAsync();
                    var box = await item.BoundingBoxAsync();

                    if (box != null)
                        ctx.Operator.Log($"触发点击:{text}:({box.X},{box.Y},{box.Width},{box.Height})");
                    else
                        ctx.Operator.Log($"触发点击:{text}");

                    await ctx.Operator.ClickAsync(item, token);
                }
            }

            return FlowControl.Continue;
        }
    }

}
