using HumanTouchP3.Input;
using Microsoft.Playwright;
using Newtonsoft.Json.Linq;
using QTP.Common;
using TaskWorker.DeviceEmulation;
using TaskWorker.Models;

namespace TaskWorker.Browser
{
    internal sealed class PageLifecycle(Action<string> log)
    {
        internal static bool IsClosedPlaywrightException(PlaywrightException ex)
        {
            if (string.IsNullOrWhiteSpace(ex.Message))
                return false;

            return ex.Message.Contains("Target page, context or browser has been closed", StringComparison.OrdinalIgnoreCase)
                || ex.Message.Contains("has been closed", StringComparison.OrdinalIgnoreCase)
                || ex.Message.Contains("Target closed", StringComparison.OrdinalIgnoreCase)
                || ex.Message.Contains("browser has been closed", StringComparison.OrdinalIgnoreCase)
                || ex.Message.Contains("context has been closed", StringComparison.OrdinalIgnoreCase)
                || ex.Message.Contains("page has been closed", StringComparison.OrdinalIgnoreCase);
        }

        internal async Task ConfigureContextAsync(WorkerRunContext ctx, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();

            if (ctx.Context == null)
                throw new InvalidOperationException("Context is null.");

            var display = ctx.Config.DisplayProfile ??= DeviceDisplayProfile.From(ctx.Config);
            ctx.DeviceTargets = await DeviceTargetController.CreateAsync(ctx.BrowserSession!.ProcessSession.CdpEndpoint, display, ctx.Config.MaxTouchPoints,
                ex =>
                {
                    var kind = BrowserFailureClassifier.Classify(ex);
                    if (kind == BrowserStopKind.StartupFailed) kind = BrowserStopKind.DeviceProtocolFailed;
                    ctx.LastFailureReason = "Device control connection failed: " + ex.Message;
                    ctx.BrowserFailureKind = kind;
                    BrowserLifecycleLog.Write(ctx.Config.UniqueId, "page.device_connection_failed", "DeviceTargetController", "设备控制连接发生执行级故障",
                        new { stage = ctx.LifecycleStage, reason = kind.ToString(), error = ex.ToString() });
                    ctx.BrowserSession?.RequestStop(kind, ctx.LastFailureReason, "DeviceTargetController.ReadAsync");
                    CancelLinkedContext(ctx, ctx.LastFailureReason);
                }, token, message =>
                {
                    log(message);
                    BrowserLifecycleLog.Write(ctx.Config.UniqueId, "page.device_diagnostic", "DeviceTargetController", message,
                        new { stage = ctx.LifecycleStage });
                });

            // 地理位置已通过 --geolocation + --allow-permissions=geolocation 原生注入，不再使用 Playwright CDP 覆写。
            var firstPage = ctx.Context.Pages.Count == 0 ? await ctx.Context.NewPageAsync().WaitAsync(token) : ctx.Context.Pages[0];
            await ActivatePageAsync(ctx, firstPage, token);
        }

        internal Task AttachLifecycleEventsAsync(WorkerRunContext ctx, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();

            if (ctx.Browser == null || ctx.Context == null)
                return Task.CompletedTask;

            // Context events also cover the first response of a popup, before page initialization awaits CDP.
            ctx.Context.RequestFailed += (_, request) => HandleRequestFailure(ctx, request);
            ctx.Context.Response += (_, response) => HandleDocumentResponse(ctx, response);

            ctx.Browser.Disconnected += (_, _) =>
            {
                try
                {
                    CancelLinkedContext(ctx, "BrowserDisconnected");
                }
                catch
                {
                }
            };

            ctx.Context.Page += (_, newPage) =>
            {
                var job = HandleContextPageAsync(ctx, newPage);
                ctx.PageLifecycleTasks.TryAdd(job, 0);
                _ = job.ContinueWith(t => ctx.PageLifecycleTasks.TryRemove(t, out var removed), TaskScheduler.Default);
            };

            return Task.CompletedTask;
        }

        private async Task HandleContextPageAsync(WorkerRunContext ctx, IPage newPage)
        {
            try
            {
                if (!ctx.Config.LinkedCts.IsCancellationRequested)
                    await InitPageAsync(ctx, newPage, ctx.Config.LinkedCts.Token);
            }
            catch (OperationCanceledException)
            {
            }
            catch (Exception ex)
            {
                log($"Page initialization failed: {ex.Message}");
                BrowserLifecycleLog.Write(ctx.Config.UniqueId, "page.initialization_failed", "PageLifecycle.HandleContextPageAsync", "新页面初始化失败",
                    new { stage = ctx.LifecycleStage, url = newPage.Url, error = ex.ToString() });
            }
        }

        internal async Task ActivatePageAsync(WorkerRunContext ctx, IPage page, CancellationToken token)
        {
            await InitPageAsync(ctx, page, token);
            var session = await ctx.CdpManager!.GetOrCreateSessionAsync(page);
            if (ctx.Config.Os is 1 or 2)
                CdpTouchRuntime.MarkNativeTouchInitialized(page, session);
            else
                await CdpTouchRuntime.InitializeAsync(page, session, ctx.Config.MaxTouchPoints, token);
            ctx.SetActivePage(page, session);
        }

        internal async Task InitPageAsync(WorkerRunContext ctx, IPage page, CancellationToken token)
        {
            var entry = ctx.PageInitializations.GetOrAdd(page, p => new Lazy<Task>(
                () => InitPageCoreAsync(ctx, p, ctx.Config.LinkedCts.Token), LazyThreadSafetyMode.ExecutionAndPublication));
            try { await entry.Value.WaitAsync(token); }
            catch
            {
                if (entry.IsValueCreated && entry.Value.IsCompleted && !entry.Value.IsCompletedSuccessfully)
                    ((ICollection<KeyValuePair<IPage, Lazy<Task>>>)ctx.PageInitializations).Remove(new(page, entry));
                throw;
            }
        }

        private async Task InitPageCoreAsync(WorkerRunContext ctx, IPage page, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();

            var cdpSession = await ctx.CdpManager!.GetOrCreateSessionAsync(page);
            if (ctx.DeviceTargets != null) await ctx.DeviceTargets.WaitForPageAsync(cdpSession, token);
            var display = ctx.Config.DisplayProfile ??= DeviceDisplayProfile.From(ctx.Config);
            var actualWindow = await DevicePageDisplay.ApplyAsync(cdpSession, display, token);
            BrowserLifecycleLog.Write(ctx.Config.UniqueId, "page.device_ready", "PageLifecycle.InitPageCoreAsync", "原生显示验证及窗口设置完成",
                new
                {
                    stage = ctx.LifecycleStage,
                    url = page.Url,
                    display.ScreenWidth,
                    display.ScreenHeight,
                    display.AvailableWidth,
                    display.AvailableHeight,
                    display.ViewportWidth,
                    display.ViewportHeight,
                    dpr = display.DprArgument,
                    actualWindow
                });
            log($"Display: screen={display.ScreenWidth}x{display.ScreenHeight}, available={display.AvailableWidth}x{display.AvailableHeight}, viewportTarget={display.ViewportWidth}x{display.ViewportHeight}, DPR={display.DprArgument}, window(DIP)={actualWindow}");

            if (display.Mobile)
                CdpTouchRuntime.MarkNativeTouchInitialized(page, cdpSession);
            else
                await CdpTouchRuntime.InitializeAsync(page, cdpSession, ctx.Config.MaxTouchPoints, token);
            WorkerTouch.Bind(page, cdpSession, token, ctx.human);
            page.Close += (_, _) =>
            {
                BrowserLifecycleLog.Write(ctx.Config.UniqueId, "page.closed", "IPage.Close", "页面关闭事件；可能是主动页面切换，不单独判定浏览器崩溃",
                    new { stage = ctx.LifecycleStage, url = page.Url, executionCanceled = ctx.Config.LinkedCts.IsCancellationRequested, sessionClosing = ctx.BrowserSession?.IsClosing });
                ctx.PageInitializations.TryRemove(page, out _);
                ctx.PageHttpStatuses.TryRemove(page, out _);
            };

            //await CDPHelper.SetBrowserPermission(cdpSession);

            page.Dialog += async (_, dialog) =>
            {
                try { await dialog.DismissAsync(); } catch { }
            };

            page.Crash += (_, _) =>
            {
                try
                {
                    ctx.PageCrashed = true;
                    ctx.LastFailureReason = "Page crashed";
                    BrowserLifecycleLog.Write(ctx.Config.UniqueId, "page.crashed", "IPage.Crash", "收到页面渲染进程崩溃事件",
                        new { stage = ctx.LifecycleStage, url = page.Url, process = BrowserLifecycleLog.Snapshot(ctx.BrowserSession?.ProcessSession) });
                    ctx.BrowserSession?.RequestStop(BrowserStopKind.BrowserCrashed, "Page crashed");
                    CancelLinkedContext(ctx, "PageCrashed");
                }
                catch { }
            };

            page.Download += async (_, download) =>
            {
                if (ctx.BusinessDownloadsEnabled)
                {
                    Interlocked.Increment(ref ctx.TriggerDownloadSign);
                    log($"业务下载触发(已取消落盘): filename={download.SuggestedFilename}, url={download.Url}");
                }
                else
                    log($"非业务下载: url={download.Url}, filename={download.SuggestedFilename}，不计入点击下载");
                try { await download.CancelAsync(); } catch { }
            };

        }

        internal async Task EnsureSinglePageAsync(WorkerRunContext ctx, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();

            int guard = 0;
            while (ctx.Context!.Pages.Count > 1 && guard++ < 32)
            {
                token.ThrowIfCancellationRequested();
                var pages = ctx.Context.Pages;
                if (pages.Count <= 1) break;
                var extra = pages[^1];
                if (extra.IsClosed) continue;
                try
                {
                    await extra.CloseAsync().WaitAsync(TimeSpan.FromSeconds(5), token);
                }
                catch (PlaywrightException ex) when (IsClosedPlaywrightException(ex))
                {
                }
            }

            var page = ctx.Context.Pages.Count == 0 ? await ctx.Context.NewPageAsync().WaitAsync(token) : ctx.Context.Pages[0];
            await ActivatePageAsync(ctx, page, token);
            await page.GotoAsync("about:blank", new() { WaitUntil = WaitUntilState.DOMContentLoaded, Timeout = 5000 }).WaitAsync(token);
        }

        private void CancelLinkedContext(WorkerRunContext ctx, string reason)
        {
            try
            {
                if (!ctx.Config.LinkedCts.IsCancellationRequested)
                {
                    if (string.IsNullOrWhiteSpace(ctx.LastFailureReason))
                        ctx.LastFailureReason = reason;

                    ctx.Config.LinkedCts.Cancel();
                }
            }
            catch
            {
            }
        }

        internal void HandleRequestFailure(WorkerRunContext ctx, IRequest request)
        {
            try
            {
                var failure = request.Failure;
                // 页面自动拉起原生 App 协议（如 wireless1688://、tbopen://、openapp.jdmobile://）在桌面模拟器中必然 ERR_ABORTED，不污染主失败原因
                if (IsCustomAppSchemeUrl(request.Url) && string.Equals(failure, "net::ERR_ABORTED", StringComparison.OrdinalIgnoreCase))
                    return;
                // Explicit proxy failures do not depend on a Frame that may not exist yet for a popup.
                var proxyEnabled = ctx.Config.TaskArgs.SelectToken("isProxyMode")?.Value<bool>() == true;
                var explicitProxy = ProxyFailureClassifier.Classify(failure, proxyEnabled, false);
                if (explicitProxy.HasValue)
                { StopForProxyFailure(ctx, explicitProxy.Value, $"Proxy {explicitProxy}: {failure}, req={request.Url}"); return; }
                var mainNavigation = request.IsNavigationRequest && TryGetMainRequestPage(request, out _);
                if (mainNavigation) ctx.LastFailureReason = $"RequestFailed: {failure}, req={request.Url}";
                var kind = ProxyFailureClassifier.Classify(failure,
                    ctx.Config.TaskArgs.SelectToken("isProxyMode")?.Value<bool>() == true, mainNavigation);
                if (kind.HasValue) StopForProxyFailure(ctx, kind.Value, $"Proxy {kind}: {failure}, req={request.Url}");
            }
            catch (PlaywrightException ex) { log($"Request failure inspection: {ex.Message}"); }
        }

        private static bool IsCustomAppSchemeUrl(string? url)
        {
            if (string.IsNullOrWhiteSpace(url) || !Uri.TryCreate(url, UriKind.Absolute, out var uri))
                return false;
            return uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps
                && !string.Equals(uri.Scheme, "about", StringComparison.OrdinalIgnoreCase)
                && !string.Equals(uri.Scheme, "data", StringComparison.OrdinalIgnoreCase)
                && !string.Equals(uri.Scheme, "blob", StringComparison.OrdinalIgnoreCase);
        }

        internal void HandleDocumentResponse(WorkerRunContext ctx, IResponse response)
        {
            if (!response.Request.IsNavigationRequest) return;
            if (response.Status == 407 && ctx.Config.TaskArgs.SelectToken("isProxyMode")?.Value<bool>() == true)
            { StopForProxyFailure(ctx, ProxyFailureKind.Authentication, $"Proxy HTTP 407: {response.Url}"); return; }
            // Context.Response can arrive before a popup has a Page/Frame object. Never throw into the driver dispatcher.
            if (!TryGetMainRequestPage(response.Request, out var page)) return;
            ctx.PageHttpStatuses[page] = response.Status;
            if (response.Status >= 400)
            {
                BrowserLifecycleLog.Write(ctx.Config.UniqueId, "page.http_error", "PageLifecycle.HandleDocumentResponse", "主文档返回 HTTP 错误，后续动作可能被跳过",
                    new { stage = ctx.LifecycleStage, status = response.Status, url = response.Url });
                ctx.LastFailureReason = $"Main document HTTP {response.Status}: {response.Url}";
                log(ctx.LastFailureReason);
            }
        }

        private static bool TryGetMainRequestPage(IRequest request, out IPage page)
        {
            page = null!;
            try
            {
                var frame = request.Frame;
                page = frame.Page;
                return ReferenceEquals(frame, page.MainFrame);
            }
            catch (PlaywrightException) { return false; }
        }

        internal void StopForProxyFailure(WorkerRunContext ctx, ProxyFailureKind kind, string reason)
        {
            if (!ctx.TryMarkProxyFailure(kind, reason)) return;
            log(reason);
            ctx.BrowserSession?.RequestStop(BrowserStopKind.ProxyFailed, reason);
            CancelLinkedContext(ctx, "ProxyFailed");
        }
    }
}
