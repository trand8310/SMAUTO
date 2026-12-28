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
            if (ctx.JumpClick && ctx.PageTriggerClick)
            {
                await ctx.Operator.OptionalAsync("Detail actions", () => TryHandleAllAsync(ctx, token), token);
            }
            var stay = System.Diagnostics.Stopwatch.StartNew();

            ctx.Operator.Log("延时停留");
            var loop = 0;
            var canSwipe = true;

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
                await Task.Delay((int)Math.Min(Random.Shared.Next(1600, 2401), Math.Max(0, ctx.Config.SleepMs - stay.ElapsedMilliseconds)), token);
                if (ctx.TriggerDownloadSign > 0) return FlowControl.EndTask;
            }

            ctx.Operator.Log("动作完成");
            if (ctx.Config.TotalPV > 1 && ctx.JumpClick && !ctx.AdHit)
                return FlowControl.NextPv;
            return FlowControl.EndTask;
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
