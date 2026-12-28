using Microsoft.Playwright;
using Newtonsoft.Json.Linq;
using QTP.Common;
using QTP;
using TaskWorker.Browser;
using TaskWorker.Models;

namespace TaskWorker.Workflow
{
    internal sealed class EntryPageHandler(QTPServiceBase events, TaskStatsAggregator _aggregator, AdeHelper _adeHelper)
    {
        internal async Task<EntryPreparationResult> PrepareEntryAsync(WorkerRunContext ctx, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();

            var result = new EntryPreparationResult
            {
                Success = true,
                FirstPageUrl = ctx.Config.TaskUrl,
                QueryWord = string.Empty,
                IsHomepageTrigger = false,
                EndTask = false
            };

            if (ctx.DebugSession != null) return result;
            if (_aggregator.CanHomepageTrigger(ctx.Config.TaskId))
            {
                result.FirstPageUrl = result.FirstPageUrl.Replace("&q=[QUERY]", "");
                result.IsHomepageTrigger = true;
                return result;
            }

            if (!result.FirstPageUrl.Contains("[QUERY]"))
                return result;

            var retry = await RetryPolicy.ExecuteAsync(
                async ct =>
                {
                    ct.ThrowIfCancellationRequested();
                    return await _adeHelper.GetWordAsync();
                },
                maxAttempts: 6,
                successPredicate: q => !string.IsNullOrWhiteSpace(q),
                onRetry: (attempt, ex) =>
                {
                    if (ex != null)
                        ctx.Operator.Log($"获取词条重试:{attempt}, ex={ex.Message}");
                    else
                        ctx.Operator.Log($"获取词条重试:{attempt}");
                },
                delayMsFactory: _ => CommonHelper.RandomRange(100, 200),
                token: token);

            if (!retry.IsSuccess || string.IsNullOrWhiteSpace(retry.Value))
            {
                ctx.Operator.Log("无法获取词条,请检查服务器");
                await Task.Delay(TimeSpan.FromSeconds(30), token);
                result.Success = false;
                result.EndTask = true;
                return result;
            }

            result.QueryWord = retry.Value;
            result.FirstPageUrl = result.FirstPageUrl.Replace("[QUERY]", Uri.EscapeDataString(retry.Value));
            ctx.Operator.Log($"{events.Title}:搜索词条{retry.Value}");
            _aggregator.EnqueueAdWordExtracted(retry.Value);

            return result;
        }

        internal async Task<bool> NavigateToEntryAsync(WorkerRunContext ctx, string url, CancellationToken token)
        {
            ctx.RecordStage("打开入口页面并等待就绪");
            token.ThrowIfCancellationRequested();
            ctx.DisableBusinessDownloads();
            var entryClock = System.Diagnostics.Stopwatch.StartNew();
            var entryPv = ctx.PvIndex;

            try
            {
                var navigation = await TaskWorker.PageActions.EntryPageNavigator.NavigateAsync(ctx.Page!, url,
                    ctx.Config.PageLoadingTimeoutMs, token, message =>
                    {
                        ctx.Operator.Log($"Entry diagnostic: executionId={ctx.Config.UniqueId}, pv={entryPv}, {message}");
                        BrowserLifecycleLog.Write(ctx.Config.UniqueId, "page.entry_navigation_diagnostic", "EntryPageNavigator", message);
                    });
                if (!navigation.Opened)
                {
                    if (navigation.FailureKind.HasValue) ctx.BrowserFailureKind = navigation.FailureKind;
                    if (navigation.HttpStatus == 407 && ctx.Config.TaskArgs.SelectToken("isProxyMode")?.Value<bool>() == true)
                        ctx.Pages.StopForProxyFailure(ctx, ProxyFailureKind.Authentication, $"Entry proxy HTTP 407: {url}");
                    ctx.LastFailureReason = navigation.Reason;
                    ctx.Operator.Log($"入口页面未打开，跳过当前PV: {navigation.Reason}");
                    return false;
                }
                ctx.EntryAdObserved = navigation.Reason == "Visible search result ready";
            }
            catch (PlaywrightException ex) when (ProxyFailureClassifier.Classify(ex.Message,
                ctx.Config.TaskArgs.SelectToken("isProxyMode")?.Value<bool>() == true, true) is { } kind)
            {
                ctx.Pages.StopForProxyFailure(ctx, kind, $"Entry proxy {kind}: {ex.Message}");
                return false;
            }
            catch (TimeoutException ex)
            {
                ctx.LastFailureReason = $"Entry navigation timed out: {ex.Message}";
                ctx.BrowserFailureKind = BrowserStopKind.OperationTimedOut;
                return false;
            }
            finally
            {
                ctx.Operator.Log($"Entry phase: executionId={ctx.Config.UniqueId}, pv={entryPv}, phase=navigation_total, elapsedMs={entryClock.ElapsedMilliseconds}");
            }
            ctx.CurrentPageUrl = ctx.Page!.Url;
            ctx.PagesCount = ctx.Context!.Pages.Count;

            if (ctx.DebugSession == null) events.QTPExecuteDSP(ctx.Config.TaskId);
            ctx.EnableBusinessDownloads();
            return true;
        }

        internal async Task<bool> ExecuteHomepageTriggerAsync(WorkerRunContext ctx, string? q, CancellationToken token)
        {
            var word = string.IsNullOrWhiteSpace(q) ? await _adeHelper.GetWordAsync().WaitAsync(token) : q;
            if (string.IsNullOrWhiteSpace(word)) { ctx.LastFailureReason = "Search word unavailable"; return false; }
            var binding = ctx.ActivePage!;
            var input = binding.Page.Locator("textarea#kw");
            try
            {
                if (!await WorkerTouch.TapAsync(binding.Page, binding.Session, input)) return false;
                await WorkerTouch.ReplaceTextAsync(binding.Page, input, word, token);
                var result = await ctx.Operator.Actions.ExecuteAsync("Search", (b, ct) => ctx.human.Engine.TapAsync(
                    b.Page, b.Session, b.Page.Locator("div.submit").First, cancellationToken: ct),
                    ctx.Operator.ActivateAsync, token,
                    (page, ct) => page.Locator("#results, #main .result, .result-container").First.IsVisibleAsync().WaitAsync(ct));
                if (!result.Succeeded) { ctx.LastFailureReason = result.Reason ?? "Search produced no confirmed result"; return false; }
                ctx.Operator.Log($"{events.Title}:搜索完成");
                return true;
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception ex) { ctx.LastFailureReason = $"Search: {ex.Message}"; return false; }
        }
    }
}
