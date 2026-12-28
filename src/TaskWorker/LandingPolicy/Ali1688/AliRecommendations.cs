using Microsoft.Playwright;
using QTP.Common.Infrastructure;
using QTP.Common;
using QTP;
using TaskWorker.Models;

namespace TaskWorker.LandingPolicy
{
    internal sealed class AliRecommendations(AppSettings _appSettings, TaskStatsAggregator _aggregator)
    {
        public async Task TryHandle1688RecommendWordsAsync(WorkerRunContext ctx, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            var page = ctx.Page;
            if (!_appSettings.p4psearch || _appSettings.p4psearchRate <= 0 || page == null || page.IsClosed
                || !Uri.TryCreate(page.Url, UriKind.Absolute, out var uri)
                || (uri.Scheme != Uri.UriSchemeHttps && uri.Scheme != Uri.UriSchemeHttp)
                || !string.Equals(uri.Host, "m.1688.com", StringComparison.OrdinalIgnoreCase)) return;
            var initialUrl = page.Url;

            _aggregator.AddLocalMetric(ctx.Config.TaskId, "dsp_p4psearch");
            var metrics = _aggregator.GetLocalMetrics(ctx.Config.TaskId, "dsp_p4psearch", "dsp_p4psearch_click");
            var attempts = metrics["dsp_p4psearch"];
            var clicks = metrics["dsp_p4psearch_click"];
            var actualRate = attempts > 0 ? clicks * 100.0 / attempts : 0;
            var desiredRate = Math.Clamp(_appSettings.p4psearchRate, 0, 100);
            ctx.Operator.Log($"1688推荐词: 实际点击比率={actualRate:N2}%，目标={desiredRate}%");
            // Retain the existing cumulative-rate policy rather than changing task distribution.
            if (desiredRate < 100 && clicks > 0 && actualRate >= desiredRate) return;

            using var budget = CancellationTokenSource.CreateLinkedTokenSource(token);
            var ct = budget.Token;
            try
            {
                if (!await ViewportLandingInteraction.BrowseAsync(ctx, "1688推荐词", token)) return;
                budget.CancelAfter(5000);
                if (page.IsClosed || !ReferenceEquals(ctx.Page, page) || page.Url != initialUrl) return;

                // Include all recommendation sections; DOM visibility alone does not mean on-screen.
                var links = page.Locator("div[class*='ab-recommend-words'] a.word");
                var candidates = await ViewportLandingInteraction.GetVisibleCandidateIndicesAsync(links, ct);
                if (candidates.Length == 0)
                {
                    ctx.Operator.Log("1688推荐词: 当前视口没有未被遮挡的推荐词，跳过点击");
                    return;
                }
                var index = candidates[Random.Shared.Next(candidates.Length)];
                ct.ThrowIfCancellationRequested();
                if (page.IsClosed || !ReferenceEquals(ctx.Page, page) || page.Url != initialUrl) return;
                ctx.Operator.Log($"1688推荐词: 当前可点候选={candidates.Length}，随机选择[{index}]，直接触屏点击");
                budget.CancelAfter(Timeout.Infinite);
                var click = await ctx.Operator.ClickAsync(links.Nth(index), token);
                if (click.Attempted)
                    _aggregator.AddLocalMetric(ctx.Config.TaskId, "dsp_p4psearch_click");
                ctx.Operator.Log($"1688推荐词: 点击结果={click.Outcome}, 原因={click.Reason}");
            }
            catch (OperationCanceledException) when (!token.IsCancellationRequested)
            {
                ctx.Operator.Log("1688推荐词: 目标筛选预算耗尽，跳过后续推荐词操作");
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (PlaywrightException ex)
            {
                ctx.Operator.Log($"1688推荐词: 页面操作失败，跳过后续推荐词操作: {ex.Message}");
            }
        }
    }
}
