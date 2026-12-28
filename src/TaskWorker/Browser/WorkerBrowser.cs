using Microsoft.Playwright;
using Newtonsoft.Json.Linq;
using QTP.Common.Infrastructure;
using QTP.Common;
using TaskWorker.Models;

namespace TaskWorker.Browser
{
    internal sealed class WorkerBrowser(IPlaywrightProvider provider, ChromiumSessionManager processes,
        AppSettings settings, BrowserRuntimeManager? sharedRuntime, Action<string> log)
    {
        private BrowserRuntimeManager? _browserRuntime = sharedRuntime;
        private bool _ownsBrowserRuntime;
        internal BrowserStopKind? Failure { get; private set; }
        internal BrowserReclaimResult? Reclaim { get; private set; }
        internal IPlaywrightProvider? ExecutionProvider { get; set; }

        internal void ResetResult()
        {
            Reclaim = null;
            Failure = null;
        }
        internal async Task<IBrowser?> StartAsync(WorkerRunContext ctx, CancellationToken token)
        {
            var args = ChromiumArgsBuilder.Build(ctx.Config, out var proxyServer);
            var chromePath = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "File", "chrome-win", ctx.Config.KernelVersion, "chrome.exe");
            if (_browserRuntime == null)
            {
                _browserRuntime = new(provider, processes, new(Math.Max(1, settings.MaximumConcurrency),
                    Math.Max(1, settings.BrowserLaunchConcurrency)));
                _ownsBrowserRuntime = true;
            }
            BrowserRuntimeLease lease;
            try
            {
                lease = await _browserRuntime.AcquireAsync(new(ctx.Config.UniqueId, chromePath, ctx.Config.UserDataDir,
                    TimeSpan.FromSeconds(settings.IpTtl), $"about:blank {string.Join(" ", args)}", proxyServer,
                    TimeSpan.FromSeconds(15)), ExecutionProvider ?? provider, token);
            }
            catch (Exception ex) { Failure = BrowserFailureClassifier.Classify(ex); throw; }
            ctx.BrowserSession = lease;
            ctx.Playwright = lease.Playwright;
            ctx.DebugPort = lease.ProcessSession.DebugPort;
            var registration = lease.Token.Register(() =>
            {
                ctx.BrowserFailureKind ??= lease.StopKind;
                ctx.LastFailureReason ??= lease.StopReason ?? "Browser session stopped";
                try { ctx.Config.LinkedCts.Cancel(); } catch (ObjectDisposedException) { }
            });
            log($"Browser connected: executionId={ctx.Config.UniqueId}, pid={lease.ProcessSession.Process.Id}, " +
                $"kernel={ctx.Config.KernelVersion}, lifetime={settings.IpTtl}s, headless={ctx.Config.TaskArgs.SelectToken("isHiddenMode")}, proxy={ctx.Config.TaskArgs.SelectToken("isProxyMode")}");
            lease.RegisterCleanup(async () =>
            {
                registration.Dispose();
                await CleanupPageSessionAsync(ctx);
            });
            return lease.Browser;
        }

        private async Task CleanupPageSessionAsync(WorkerRunContext ctx)
        {
            var errors = new List<Exception>();
            if (ctx.DeviceTargets != null)
            {
                try { await ctx.DeviceTargets.DisposeAsync(); }
                catch (Exception ex) { errors.Add(ex); }
            }
            try { await Task.WhenAll(ctx.PageLifecycleTasks.Keys).WaitAsync(TimeSpan.FromSeconds(5)); }
            catch (Exception ex) { log($"Page initialization cleanup: {ex.Message}"); }
            if (ctx.PageElementGuardTask != null)
            {
                try { await ctx.PageElementGuardTask.WaitAsync(TimeSpan.FromSeconds(5)); }
                catch (Exception ex) { log($"Page guard cleanup: {ex.Message}"); }
            }
            if (ctx.CdpManager != null)
            {
                try { await ctx.CdpManager.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(15)); }
                catch (Exception ex) { errors.Add(ex); }
            }
            if (errors.Count > 0) throw new AggregateException("Page and device CDP cleanup failed.", errors);
        }

        internal async Task ReleaseAsync(WorkerRunContext? ctx)
        {
            if (ctx?.BrowserSession != null)
            {
                try { await ctx.BrowserSession.DisposeAsync(); }
                catch (Exception ex) { log($"Browser session cleanup failed: {ex.Message}"); }
                foreach (var error in ctx.BrowserSession.CleanupErrors)
                    log($"Browser session cleanup warning: {error.Message}");
                Reclaim = ctx.BrowserSession.ReclaimResult;
            }
            else if (ctx != null) await CleanupPageSessionAsync(ctx);
            if (_ownsBrowserRuntime && _browserRuntime != null)
            {
                try { await _browserRuntime.DisposeAsync(); }
                catch (Exception ex) { log($"Browser runtime cleanup failed: {ex.Message}"); }
                finally
                {
                    _browserRuntime = null;
                    _ownsBrowserRuntime = false;
                }
            }
        }
    }
}
