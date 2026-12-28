using Microsoft.Playwright;
using QTP.Common;
using TaskWorker.Models;

namespace TaskWorker.LandingPolicy
{
    internal sealed class LouisVuittonPage
    {
        internal async Task HandleAsync(WorkerRunContext ctx, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();

            if (!ctx.Page!.Url.StartsWith("https://www.louisvuitton.cn"))
                return;

            try
            {
                await Task.Delay(CommonHelper.RandomRange(2500, 3500), token);
                var cookieBtn = await PageHelper.WaitVisibleLocatorAsync(new[]
                {
                    ctx.Page.GetByText("同意全部第三方Cookie", new() { Exact = true }),
                    ctx.Page.GetByRole(AriaRole.Button, new() { Name = "同意全部第三方Cookie" }),
                    ctx.Page.Locator("button").Filter(new() { HasTextString = "同意全部第三方Cookie" }),
                }, token, timeoutMs: 10000);
                if (cookieBtn != null)
                {
                    await Task.Delay(CommonHelper.RandomRange(300, 600), token);
                    await WorkerTouch.TapAsync(ctx.Page, ctx.CdpSession!, cookieBtn);
                }

                await Task.Delay(CommonHelper.RandomRange(1000, 1500), token);
                await ctx.Operator.BrowseAsync(3, 8, token);

                ClickResult? clickResult = null;
                var options = new ClickAreaOptions
                {
                    MinXPercent = 0.1,
                    MaxXPercent = 0.9,
                    MinYPercent = 0.30,
                    MaxYPercent = 0.70,
                    StrictPreferredArea = false,
                    MaxCount = 50
                };
                var nodes = await PlaywrightClickableHelper.GetClickableNodesAsync(ctx.Page, options, token);
                if (nodes.Count > 0)
                {
                    foreach (var node in nodes.Take(2).OrderByDescending(_ => Guid.NewGuid()))
                    {
                        if (string.IsNullOrWhiteSpace(node.Selector))
                            continue;
                        try
                        {
                            var frame = node.SourceFrame ?? ctx.Page.MainFrame;
                            var locator = frame.Locator(node.Selector).First;
                            if (await locator.CountAsync() == 0)
                                continue;
                            clickResult = await ctx.Operator.ClickAsync(locator, token);
                            if (clickResult.Navigated)
                            {
                                break;
                            }
                        }
                        catch (OperationCanceledException) { throw; }
                        catch
                        {
                        }
                    }
                }

                if (clickResult != null && clickResult.Navigated)
                {
                    await Task.Delay(CommonHelper.RandomRange(2000, 3000), token);
                    await ctx.Operator.BrowseAsync(3, 8, token);

                    await Task.Delay(CommonHelper.RandomRange(2000, 3000), token);
                    nodes = await PlaywrightClickableHelper.GetClickableNodesAsync(ctx.Page, options, token);
                    if (nodes.Count > 0)
                    {
                        foreach (var node in nodes.Take(3).OrderByDescending(_ => Guid.NewGuid()))
                        {
                            if (string.IsNullOrWhiteSpace(node.Selector))
                                continue;
                            try
                            {
                                var frame = node.SourceFrame ?? ctx.Page.MainFrame;
                                var locator = frame.Locator(node.Selector).First;
                                if (await locator.CountAsync() == 0)
                                    continue;
                                clickResult = await ctx.Operator.ClickAsync(locator, token);
                                if (clickResult.Navigated)
                                {
                                    break;
                                }
                            }
                            catch (OperationCanceledException) { throw; }
                            catch
                            {
                            }
                        }
                    }
                }

            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch { }
        }
    }
}
