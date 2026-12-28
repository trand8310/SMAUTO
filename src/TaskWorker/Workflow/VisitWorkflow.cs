using HumanTouchP3.Input;
using HumanTouchP3;
using Microsoft.Playwright;
using Newtonsoft.Json.Linq;
using QTP.Common;
using TaskWorker.Browser;
using TaskWorker.Diagnostics;
using TaskWorker.Models;
using TaskWorker.PlaywrightHumanInput;

namespace TaskWorker.Workflow
{
    internal sealed class VisitWorkflow(QTPServiceBase events, EntryPageHandler entryHandler,
        SearchPageHandler search, StayPageHandler stay)
    {
        internal async Task<bool> RunMainFlowAsync(WorkerRunContext ctx, CancellationToken token)
        {
            if (ctx.Config.TotalPV <= 0)
            { ctx.LastFailureReason = "No page visits requested"; return false; }

            await InitializeInputAsync(ctx, token);
            for (ctx.PvIndex = 1; ctx.PvIndex <= ctx.Config.TotalPV; ctx.PvIndex++)
            {
                token.ThrowIfCancellationRequested();
                if (ctx.AdHit) break;
                ctx.Operator.Log($"{events.Title}:pv：{ctx.Config.TotalPV}/{ctx.PvIndex}");
                ctx.ResetPerPvState();
                var flow = await RunVisitAsync(ctx, token);
                if (flow == FlowControl.Failed) return false;
                if (flow == FlowControl.EndTask)
                {
                    if (ctx.DebugSession is { Mode: not PageDebugMode.FullFlow }) return true;
                    return CompleteSuccess(ctx);
                }
            }

            if (ctx.CompletedPvs == 0)
            { ctx.LastFailureReason ??= "No PV completed successfully"; return false; }
            return CompleteSuccess(ctx);
        }

        private async Task<FlowControl> RunVisitAsync(WorkerRunContext ctx, CancellationToken token)
        {
            ctx.RecordStage("清理上一轮页面并准备入口");
            await ctx.Pages.EnsureSinglePageAsync(ctx, token);

            if (ctx.Page == null || ctx.Page.IsClosed)
            {
                ctx.Operator.Log($"{events.Title}:RunMainFlow: EnsureSinglePage后 Page为空或已关闭");
                return FlowControl.Failed;
            }

            if (ctx.Browser == null || !ctx.Browser.IsConnected)
            {
                ctx.Operator.Log($"{events.Title}:RunMainFlow: EnsureSinglePage后 Browser为空或已断开");
                return FlowControl.Failed;
            }

            ctx.RecordStage("准备入口地址或搜索词");
            var entry = await entryHandler.PrepareEntryAsync(ctx, token);
            if (!entry.Success)
            {
                if (entry.EndTask)
                { ctx.LastFailureReason = "Entry preparation failed"; return FlowControl.Failed; }

                return FlowControl.NextPv;
            }

            if (string.IsNullOrWhiteSpace(entry.FirstPageUrl))
            {
                ctx.Operator.Log($"{events.Title}:RunMainFlow: FirstPageUrl为空");
                return FlowControl.NextPv;
            }

            if (ctx.Page == null || ctx.Page.IsClosed)
            {
                ctx.Operator.Log($"{events.Title}:RunMainFlow: Navigate前 Page为空或已关闭");
                return FlowControl.NextPv;
            }

            if (ctx.Browser == null || !ctx.Browser.IsConnected)
            {
                ctx.Operator.Log($"{events.Title}:RunMainFlow: Navigate前 Browser为空或已断开");
                return FlowControl.NextPv;
            }

            bool gotoOk;
            try
            {
                gotoOk = await entryHandler.NavigateToEntryAsync(ctx, entry.FirstPageUrl!, token);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (PlaywrightException ex) when (PageLifecycle.IsClosedPlaywrightException(ex))
            {
                ctx.Operator.Log($"{events.Title}:RunMainFlow: NavigateToEntryAsync 页面已关闭: {ex.Message}");
                return FlowControl.NextPv;
            }

            if (!gotoOk)
                return FlowControl.NextPv;
            ctx.CurrentVisitReady = true;

            if (ctx.DebugSession is { Mode: not PageDebugMode.FullFlow } debug)
            {
                if (debug.Mode == PageDebugMode.Strategy)
                {
                    await Task.Delay(ctx.Config.PageLoadedDelayMs, token);
                    var result = await ctx.LandingDispatcher!.DispatchWithResultAsync(ctx, token);
                    return result.Status == LandingStatus.Completed && result.Flow != FlowControl.Failed
                        ? FlowControl.EndTask : FlowControl.Failed;
                }
                ctx.Operator.Log("页面已打开，仅供查看。");
                return FlowControl.EndTask;
            }

            if (ctx.Config.IsTest)
            {
                await RunTestBranchAsync(ctx, token);
                ctx.CompleteCurrentVisit();
                return FlowControl.EndTask;
            }

            if (ctx.Page == null || ctx.Page.IsClosed)
            {
                ctx.Operator.Log($"{events.Title}:RunMainFlow: 导航后 Page为空或已关闭");
                return FlowControl.NextPv;
            }

            if (ctx.Page.Url.Contains("punish?x5secdata"))
            {
                if (ctx.DebugSession == null) events.X5Secdata(ctx.Config.TaskId, 1, ctx.Page.Url);
                ctx.LastFailureReason = "Entry page requires verification"; return FlowControl.Failed;
            }

            return await ProcessEntryAsync(ctx, entry, token);
        }

        private async Task<FlowControl> ProcessEntryAsync(WorkerRunContext ctx, EntryPreparationResult entry, CancellationToken token)
        {
            if (entry.IsHomepageTrigger)
            {
                ctx.Operator.Log($"{events.Title}:ExecuteWorker: ExecuteHomepageTriggerAsync");
                var homepageOk = false;
                await ctx.Operator.OptionalAsync("Homepage search", async () =>
                    homepageOk = await entryHandler.ExecuteHomepageTriggerAsync(ctx, entry.QueryWord, token), token);
                if (!homepageOk)
                    ctx.Operator.Log("搜索动作未完成，继续当前页面访问与停留");
            }
            else
            {
                ctx.RecordStage("等待入口页面加载延时");
                ctx.Operator.Log($"{events.Title}:入口页面加载后等待: {((ctx.Config.PageLoadedDelayMs) / 1000.0):N2}秒");
                var delayClock = System.Diagnostics.Stopwatch.StartNew();
                var plannedDelayMs = Math.Max(0, ctx.Config.PageLoadedDelayMs);
                var earlyStableEmpty = false;
                try
                {
                    // 已知空占位页（稳定、无真实广告内容）无需等满 8~15 秒：准备完成后连续采样确认即可提前结束延时，
                    // 随后正常走广告检测与无广告快速完成。未命中空占位特征时严格等满配置时长，不缩短普通页面的加载等待。
                    while (delayClock.ElapsedMilliseconds < plannedDelayMs)
                    {
                        token.ThrowIfCancellationRequested();
                        var remaining = plannedDelayMs - (int)delayClock.ElapsedMilliseconds;
                        if (remaining <= 0) break;
                        await Task.Delay(Math.Min(500, remaining), token);
                        if (delayClock.ElapsedMilliseconds < 900 || ctx.EntryAdObserved) continue;
                        var delayBinding = ctx.ActivePage;
                        if (delayBinding == null || delayBinding.Page.IsClosed) continue;
                        if (await TaskWorker.PageActions.SearchAdMarkerDetector.IsStableEmptyPlaceholderAsync(
                                delayBinding.Page, () => ReferenceEquals(ctx.ActivePage, delayBinding), token))
                        {
                            earlyStableEmpty = true;
                            break;
                        }
                    }
                }
                finally
                {
                    ctx.Operator.Log($"Entry phase: executionId={ctx.Config.UniqueId}, pv={ctx.PvIndex}, phase=post_load_delay, plannedMs={ctx.Config.PageLoadedDelayMs}, elapsedMs={delayClock.ElapsedMilliseconds}, earlyStableEmpty={earlyStableEmpty}");
                    if (earlyStableEmpty)
                        ctx.Operator.Log($"入口页已稳定且无广告内容(空占位页)，提前结束加载后等待: {delayClock.ElapsedMilliseconds}ms / {plannedDelayMs}ms");
                }
            }

            token.ThrowIfCancellationRequested();
            if (ctx.Page == null || ctx.Page.IsClosed)
            {
                ctx.Operator.Log($"{events.Title}:RunMainFlow: 广告检测前 Page为空或已关闭");
                return FlowControl.NextPv;
            }

            if (ctx.Browser == null || !ctx.Browser.IsConnected)
            {
                ctx.Operator.Log($"{events.Title}:RunMainFlow: 广告检测前 Browser已断开");
                return FlowControl.NextPv;
            }

            // 入口(神马搜索等)返回风控/滑块/验证码页时，页面文本可能不含广告标记，不能按“确认无广告”快速完成。
            var entryRisk = await RiskChallengeDetector.InspectAsync(ctx.Page, token);
            if (entryRisk is { IsChallenge: true })
            {
                RiskDiagnosticRecorder.Record(ctx, entryRisk, "entry");
                var env = entryRisk.BrowserEnv;
                ctx.Operator.Log($"入口页风控检测: kind={entryRisk.Kind}, 证据={string.Join("|", entryRisk.Evidence)}, 风险SDK={string.Join(",", entryRisk.RiskSdks)}, 风险脚本={string.Join(",", entryRisk.RiskScripts.Take(5))}, webdriver={env["webdriver"]}, cdcKeys={env["cdcKeys"]}");
                ctx.LastFailureReason = "入口页触发风控/验证: " + entryRisk.Kind;
                return FlowControl.NextPv;
            }

            ctx.RecordStage("检测页面目标标记");
            var adDetectClock = System.Diagnostics.Stopwatch.StartNew();
            var adsOk = await search.DetectAndUploadAdWordsAsync(ctx, entry.QueryWord, token);
            ctx.Operator.Log($"Entry phase: executionId={ctx.Config.UniqueId}, pv={ctx.PvIndex}, phase=ad_detection, elapsedMs={adDetectClock.ElapsedMilliseconds}, completed={adsOk}, markers={ctx.PageAdsCount}");
            if (adsOk && ctx.PageAdsCount == 0)
            {
                token.ThrowIfCancellationRequested();
                ctx.Config.LinkedCts.Token.ThrowIfCancellationRequested();
                ctx.CompleteCurrentVisit();
                ctx.RecordStage("没有广告标记，快速完成当前访问");
                ctx.Operator.Log("没有广告标记，快速完成当前访问，跳过滑动、点击和停留");
                return FlowControl.NextPv;
            }
            if (!adsOk)
                ctx.Operator.Log("广告检测未完成，继续当前页面访问与停留");

            ctx.RecordStage("入口页面浏览与阅读");
            var browseClock = System.Diagnostics.Stopwatch.StartNew();
            var entryBinding = ctx.ActivePage;
            bool? scrollSpace = entryBinding == null ? null : await TaskWorker.PageActions.EntryScrollProbe.HasScrollSpaceAsync(entryBinding.Page, token);
            if (entryBinding != ctx.ActivePage)
            {
                ctx.Operator.Log($"Entry browse: executionId={ctx.Config.UniqueId}, pv={ctx.PvIndex}, bindingChanged=true");
                return FlowControl.NextPv;
            }
            if (scrollSpace == false)
                ctx.Operator.Log($"Entry browse: executionId={ctx.Config.UniqueId}, pv={ctx.PvIndex}, noScrollableSpace=true, action=static_reading");
            else
                await ctx.Operator.BrowseAsync(5, 8, token);
            await Task.Delay(CommonHelper.RandomRange(3500, 8500), token);
            ctx.Operator.Log($"Entry phase: executionId={ctx.Config.UniqueId}, pv={ctx.PvIndex}, phase=browse_and_read, scrollSpace={scrollSpace?.ToString() ?? "unknown"}, elapsedMs={browseClock.ElapsedMilliseconds}");

            if (ctx.Page == null || ctx.Page.IsClosed)
            {
                ctx.Operator.Log($"{events.Title}:RunMainFlow: DecideJumpClick前 Page为空或已关闭");
                return FlowControl.NextPv;
            }

            if (ctx.Browser == null || !ctx.Browser.IsConnected)
            {
                ctx.Operator.Log($"{events.Title}:RunMainFlow: DecideJumpClick前 Browser已断开");
                return FlowControl.NextPv;
            }

            return await FinishVisitAsync(ctx, token);
        }

        private async Task<FlowControl> FinishVisitAsync(WorkerRunContext ctx, CancellationToken token)
        {
            ctx.RecordStage("计算首次点击条件");
            if (ctx.DebugSession is { Mode: PageDebugMode.FullFlow })
                ctx.JumpClick = true; // 仅拦截全部网络请求的本地夹具，跳过线上统计查询。
            else
                await search.DecideJumpClickAsync(ctx, token);
            if (ctx.JumpClick)
            {
                ctx.ClickRequested = true;
                ctx.RecordStage("首次点击定位与跳转");
                var clickFlow = FlowControl.Continue;
                await ctx.Operator.OptionalAsync("First jump preparation swipe", async () =>
                    await ctx.Operator.SwipeAsync(SwipeIntent.Reading, token), token);
                await ctx.Operator.OptionalAsync("First jump", async () =>
                {
                    clickFlow = await search.TryExecuteJumpClickAsync(ctx, token);
                    if (!ctx.AdHit && ctx.PageAdsCount > 0)
                        ctx.AdClickFailedPages++;
                }, token);
                if (clickFlow == FlowControl.EndTask)
                {
                    ctx.CompleteCurrentVisit();
                    return FlowControl.EndTask;
                }
            }

            if (ctx.Page != null && ctx.PageHttpStatuses.TryGetValue(ctx.Page, out var documentStatus) && documentStatus >= 400)
            {
                ctx.Operator.Log($"目标页 HTTP {documentStatus}，跳过当前PV停留及计数");
                return FlowControl.NextPv;
            }
            ctx.RecordStage("详情页面停留与阅读");
            var sleepFlow = await stay.ExecuteTaskSleepPhaseAsync(ctx, token);
            if (sleepFlow == FlowControl.Failed) return FlowControl.Failed;
            token.ThrowIfCancellationRequested();
            ctx.Config.LinkedCts.Token.ThrowIfCancellationRequested();
            ctx.CompleteCurrentVisit();
            return sleepFlow == FlowControl.NextPv ? FlowControl.NextPv : FlowControl.EndTask;
        }

        private async Task InitializeInputAsync(WorkerRunContext ctx, CancellationToken token)
        {
            string brand = ctx.Config.TaskArgs.SelectToken("dev.make")?.Value<string>() ?? "";
            string model = ctx.Config.TaskArgs.SelectToken("dev.model")?.Value<string>() ?? "";

            // 1. 固定 Seed（设备 + 网络稳定组合）
            if (ctx.Config.TaskArgs["dev"] is not JObject)
                throw new ArgumentException("任务参数缺少 dev 设备对象");
            int accountSeed = StableSeed.CreateWithNetwork(ctx.Config.TaskArgs);
            var postureToken = ctx.Config.TaskArgs["touchPosture"];
            var postureText = postureToken?.Type == JTokenType.String ? postureToken.Value<string>() : null;
            var posture = TaskWorker.TouchPostureSelector.Resolve(
                postureText,
                StableSeed.CreateRandom(accountSeed, "touch-posture"));
            var handedness = posture == HandPosture.LeftHandOneHanded ? HumanHandedness.Left : HumanHandedness.Right;
            var user = PostureProfiles.Apply(posture, HumanUserProfile.CreateRandom(accountSeed, handedness));
            ctx.Operator.Log($"{events.Title}:Touch posture={posture}");
            // 2) 不指定 sessionSeed：每次启动都会生成新的会话随机序列。
            //    因此长期画像一致，但不会重启后重复同一套轨迹。
            var session = new HumanTouchSession(
                user,
                brand,
                model,
                desktopCdp: true);

            ctx.human = new HumanTouchOperator(new HumanTouchOperatorOptions
            {
                Session = session,
                DelayFactor = 1.0,
                AllowBackReview = true,
                EnablePageContextAwareness = true,
                PageContextRefreshEveryGestures = 1,
                Log = message => ctx.Operator.Log($"{events.Title}:Touch {message}")
            });

            ctx.human.Engine.IsActivePage = p => ReferenceEquals(ctx.Page, p);
            ctx.human.Engine.SessionLog = message => BrowserLifecycleLog.Write(ctx.Config.UniqueId,
                "touch.cdp_diagnostic", "HumanTouchP3", message, new { stage = ctx.LifecycleStage, pv = ctx.PvIndex });
            ctx.human.Engine.IsActiveBinding = (p, cdp) =>
            {
                var active = ctx.ActivePage;
                return active != null && ReferenceEquals(active.Page, p) && ReferenceEquals(active.Session, cdp);
            };
            ctx.human.Engine.InputExecuted += input => ctx.RecordAction(new(
                DateTimeOffset.UtcNow, input.Kind, input.Page.Url, input.Page.Url, true,
                input.EffectVerified, input.DurationMs,
                null, input.EffectVerified ? ClickOutcome.VerifiedEffect : ClickOutcome.NoEffect, input.Trace));
            foreach (var page in ctx.Context!.Pages)
            {
                var cdp = await ctx.CdpManager!.GetOrCreateSessionAsync(page);
                WorkerTouch.Bind(page, cdp, token, ctx.human);
            }
        }

        internal bool CompleteSuccess(WorkerRunContext ctx)
        {
            if (ctx.ProxyFailed) return false;
            if (ctx.CompletedPvs == 0)
            { ctx.LastFailureReason ??= "No confirmed page outcome"; return false; }
            if (ctx.DebugSession != null) return true;
            events.QTPExecuteSuccess(ctx.Config.TaskId);
            events.QTPExecuteComplete(ctx.Config.TaskId);
            ctx.Operator.Log($"{events.Title}:ExecuteWorker:Complete");
            return true;
        }

        private static async Task RunTestBranchAsync(WorkerRunContext ctx, CancellationToken token)
        {
            ctx.RecordStage("测试模式：首屏观察与自然阅读");
            ctx.Operator.Log("测试模式启动：首屏观察后执行自然阅读滑动");

            // 1. 首屏自然浏览观察（2.2 ~ 3.8 秒）
            await Task.Delay(CommonHelper.RandomRange(2200, 3800), token);

            var binding = ctx.ActivePage;
            if (binding == null || binding.Page.IsClosed)
                return;

            bool? scrollSpace = await TaskWorker.PageActions.EntryScrollProbe.HasScrollSpaceAsync(binding.Page, token);
            if (binding != ctx.ActivePage || binding.Page.IsClosed)
                return;

            if (scrollSpace == false)
            {
                ctx.Operator.Log("测试模式：页面无滚动空间，执行静态阅读停留");
                await Task.Delay(CommonHelper.RandomRange(6000, 10000), token);
                return;
            }

            // 2. 模拟真机用户的多轮阅读浏览（含阅读慢滑、微调、偶发回看与停顿）
            int rounds = CommonHelper.RandomRange(4, 8);
            int swiped = 0;
            for (int i = 0; i < rounds; i++)
            {
                token.ThrowIfCancellationRequested();
                ctx.Config.LinkedCts.Token.ThrowIfCancellationRequested();
                if (!TaskWorker.PageActions.OptionalPageOperation.CanContinue(ctx, token))
                    break;

                HumanSwipeTrace? trace = null;
                bool ok = await ctx.Operator.OptionalAsync($"Test read swipe #{i + 1}", async () =>
                {
                    var current = ctx.ActivePage;
                    if (current == null || current.Page.IsClosed)
                        return;
                    // 首轮在页顶时直接向下阅读，后续按详情阅读模型自由混合 Reading/Preview/MicroAdjust/偶发 BackReview
                    trace = i == 0
                        ? await ctx.human.SwipeByIntentAsync(current.Page, current.Session, SwipeIntent.Reading, token)
                        : await ctx.human.BrowseDetailOnceAsync(current.Page, current.Session, token);
                }, token);

                if (ok && trace != null)
                {
                    swiped++;
                    ctx.Operator.Log($"测试模式阅读滑动 {swiped}/{rounds}: intent={trace.Intent}, dir={trace.Direction}, dist={Math.Abs(trace.EndY - trace.StartY):0}px, scrollChanged={trace.ScrollChanged}");
                }

                // 触底或无更多滚动空间时改为自然停顿并结束循环
                if (!ok || trace == null || !trace.ScrollChanged)
                {
                    ctx.Operator.Log("测试模式：页面已滚动到位，转为静态阅读收尾");
                    break;
                }

                // 每轮滑动后的自然阅读停顿（1.8 ~ 3.8 秒）
                await Task.Delay(CommonHelper.RandomRange(1800, 3800), token);
            }

            // 3. 阅读结束后自然收尾停留（3 ~ 6 秒）
            await Task.Delay(CommonHelper.RandomRange(3000, 6000), token);
            ctx.Operator.Log($"测试模式自然阅读完成（共滑动 {swiped} 次）");
        }
    }
}
