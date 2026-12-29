using Microsoft.Playwright;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using System.Text;
using System.Text.RegularExpressions;
using TaskWorker.Models;
using TaskWorker.PageActions;

namespace TaskWorker.Diagnostics;

/// <summary>
/// 当搜索结果页未检测到广告（或状态不确定）时，记录脱敏设备/网络配置及当前浏览器 JS 运行环境快照，
/// 持久化至 logs/no-ad-diagnostics/no-ad-yyyyMMdd.jsonl，用于分析无广告归因（关键词/IP/设备指纹/风控/DOM变化）。
/// 绝不记录代理密码或敏感凭据，写入异常不影响主业务流程。
/// </summary>
internal static class NoAdDiagnosticRecorder
{
    private static readonly object FileLock = new();
    private static readonly Regex ChromeVersionRegex = new(@"Chrome/(\d+\.\d+\.\d+\.\d+)", RegexOptions.IgnoreCase | RegexOptions.Compiled);

    internal static async Task RecordAsync(
        WorkerRunContext ctx,
        IPage page,
        string? queryWord,
        SearchAdDetection detection,
        CancellationToken token)
    {
        if (ctx.DebugSession != null || page == null || page.IsClosed)
            return;

        try
        {
            var args = ctx.Config.TaskArgs;
            var dev = args?["dev"];
            var ipInfo = args?["ipInfo"];
            var ua = ctx.Config.UserAgent ?? dev?["ua"]?.Value<string>() ?? string.Empty;
            var chromeVerMatch = ChromeVersionRegex.Match(ua);

            JObject? jsEnv = null;
            try
            {
                var probeTask = page.EvaluateAsync<string>("""
                    () => {
                        const gl = (() => {
                            try {
                                const c = document.createElement('canvas');
                                const g = c.getContext('webgl') || c.getContext('experimental-webgl');
                                if (!g) return null;
                                const ext = g.getExtension('WEBGL_debug_renderer_info');
                                return {
                                    vendor: ext ? g.getParameter(ext.UNMASKED_VENDOR_WEBGL) : g.getParameter(g.VENDOR),
                                    renderer: ext ? g.getParameter(ext.UNMASKED_RENDERER_WEBGL) : g.getParameter(g.RENDERER),
                                    extCount: (g.getSupportedExtensions() || []).length
                                };
                            } catch { return null; }
                        })();
                        const c = navigator.connection;
                        const bodyText = (document.body?.innerText || '').replace(/\s+/g, ' ').trim();
                        const riskRe = /(验证码|安全验证|访问异常|请求过于频繁|请稍后再试|抱歉，未找到|没有找到相关|网络异常|系统繁忙)/;
                        const riskMatch = bodyText.match(riskRe);
                        return JSON.stringify({
                            finalUrl: location.href,
                            title: document.title || '',
                            ua: navigator.userAgent,
                            platform: navigator.platform,
                            webdriver: navigator.webdriver,
                            hw: navigator.hardwareConcurrency,
                            mem: navigator.deviceMemory ?? null,
                            touch: navigator.maxTouchPoints,
                            langs: navigator.languages,
                            pluginsLen: navigator.plugins ? navigator.plugins.length : -1,
                            pdf: navigator.pdfViewerEnabled ?? null,
                            hasFocus: document.hasFocus(),
                            vis: document.visibilityState,
                            screen: { w: screen.width, h: screen.height, aw: screen.availWidth, ah: screen.availHeight, cd: screen.colorDepth },
                            win: { iw: innerWidth, ih: innerHeight, ow: outerWidth, oh: outerHeight, dpr: devicePixelRatio },
                            conn: c ? { eff: c.effectiveType, type: c.type, rtt: c.rtt, dl: c.downlink } : null,
                            webgl: gl,
                            dom: {
                                bodyTextLen: bodyText.length,
                                snippet: bodyText.slice(0, 220),
                                resultCount: document.querySelectorAll('#results .article, #results [data-log], .sc-container, .c-container, article').length,
                                hasAdWordInText: /(广告|推广|精选商家|官方)/.test(bodyText),
                                adDotUrlCount: document.querySelectorAll('[ad_dot_url]').length,
                                wolongCount: document.querySelectorAll('.ad-wolong-container').length,
                                dataUrlCount: document.querySelectorAll('a[data-url^="http"]').length,
                                ecOrAdClassCount: document.querySelectorAll('[class*="ad-"],[class*="ec_"],[class*="sponsored"],[class*="commercial"]').length,
                                iframeCount: document.querySelectorAll('iframe').length,
                                riskSignal: riskMatch ? riskMatch[1] : null
                            }
                        });
                    }
                    """);
                string rawJson;
                try
                {
                    rawJson = await probeTask.WaitAsync(TimeSpan.FromMilliseconds(2500), token);
                }
                catch
                {
                    if (!probeTask.IsCompleted)
                        _ = probeTask.ContinueWith(t => _ = t.Exception, CancellationToken.None,
                            TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
                    throw;
                }
                if (!string.IsNullOrWhiteSpace(rawJson))
                    jsEnv = JObject.Parse(rawJson);
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                jsEnv = new JObject { ["evalError"] = ex.GetType().Name + ": " + ex.Message };
            }

            var record = new JObject
            {
                ["timestamp"] = DiagnosticClock.Timestamp,
                ["executionId"] = ctx.Config.UniqueId,
                ["taskId"] = ctx.Config.TaskId,
                ["pv"] = ctx.PvIndex,
                ["word"] = queryWord ?? string.Empty,
                ["entryUrl"] = ctx.CurrentPageUrl ?? string.Empty,
                ["detectionStatus"] = detection.Status.ToString(),
                ["detectionReason"] = detection.Reason,
                ["previouslyObserved"] = ctx.EntryAdObserved,
                ["device"] = new JObject
                {
                    ["make"] = dev?["make"]?.Value<string>(),
                    ["model"] = dev?["model"]?.Value<string>(),
                    ["osv"] = dev?["osv"]?.Value<string>(),
                    ["vendor"] = dev?["vendor"]?.Value<string>(),
                    ["gpu"] = dev?["gpu"]?.Value<string>(),
                    ["cpu"] = dev?["cpu"]?.Value<int?>(),
                    ["ram"] = dev?["ram"]?.Value<int?>(),
                    ["sw"] = ctx.Config.ScreenWidth,
                    ["sh"] = ctx.Config.ScreenHeight,
                    ["cssW"] = ctx.Config.Sw,
                    ["cssH"] = ctx.Config.Sh,
                    ["dpr"] = ctx.Config.DeviceScale,
                    ["chromeVersion"] = chromeVerMatch.Success ? chromeVerMatch.Groups[1].Value : string.Empty,
                    ["ua"] = ua,
                    ["handedness"] = ctx.human?.Session?.UserProfile?.Handedness.ToString()
                },
                ["network"] = new JObject
                {
                    ["isProxyMode"] = args?["isProxyMode"]?.Value<bool?>(),
                    ["realIp"] = ipInfo?["ip"]?.Value<string>() ?? args?["realIp"]?.Value<string>(),
                    ["province"] = ipInfo?["province"]?.Value<string>() ?? ipInfo?["region"]?.Value<string>(),
                    ["city"] = ipInfo?["city"]?.Value<string>(),
                    ["isp"] = ipInfo?["isp"]?.Value<string>() ?? ipInfo?["org"]?.Value<string>()
                },
                ["browserEnv"] = jsEnv
            };

            var dir = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "logs", "no-ad-diagnostics");
            Directory.CreateDirectory(dir);
            var filePath = Path.Combine(dir, $"no-ad-{DiagnosticClock.DateStamp}.jsonl");
            var line = record.ToString(Formatting.None) + Environment.NewLine;
            lock (FileLock)
            {
                File.AppendAllText(filePath, line, Encoding.UTF8);
            }

            var dom = jsEnv?["dom"];
            ctx.Operator.Log(
                $"无广告环境诊断: word={queryWord}, status={detection.Status}, model={dev?["model"]?.Value<string>()}, chrome={chromeVerMatch.Groups[1].Value}, " +
                $"dpr={ctx.Config.DeviceScale}, hasFocus={jsEnv?["hasFocus"]}, bodyLen={dom?["bodyTextLen"]}, results={dom?["resultCount"]}, " +
                $"adText={dom?["hasAdWordInText"]}, dataUrl={dom?["dataUrlCount"]}, ecAd={dom?["ecOrAdClassCount"]}, risk={dom?["riskSignal"]}");
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            throw;
        }
        catch
        {
            // 诊断日志写入失败不得影响主业务
        }
    }
}
