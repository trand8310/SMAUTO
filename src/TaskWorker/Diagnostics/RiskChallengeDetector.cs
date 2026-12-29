using Microsoft.Playwright;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using System.Text.RegularExpressions;

namespace TaskWorker.Diagnostics;

/// <summary>
/// 只读的风控/验证页自检结果：记录页面可见的验证控件、风险提示文本、站点风控 SDK 与浏览器环境暴露项。
/// 只做检测与诊断记录，不修改、隐藏或伪造任何浏览器属性。
/// </summary>
public sealed class RiskChallengeSnapshot
{
    public string Url { get; init; } = "";
    public string Title { get; init; } = "";
    public bool IsChallenge { get; init; }
    public string Kind { get; init; } = "None";
    public List<string> Evidence { get; init; } = new();
    public List<string> RiskSdks { get; init; } = new();
    public List<string> RiskScripts { get; init; } = new();
    public JObject BrowserEnv { get; init; } = new();

    public string ToJson() => new JObject
    {
        ["url"] = Url,
        ["title"] = Title,
        ["isChallenge"] = IsChallenge,
        ["kind"] = Kind,
        ["evidence"] = new JArray(Evidence),
        ["riskSdks"] = new JArray(RiskSdks),
        ["riskScripts"] = new JArray(RiskScripts),
        ["browserEnv"] = BrowserEnv,
    }.ToString(Formatting.None);
}

/// <summary>
/// 识别风控/验证挑战页并采集当前浏览器环境的只读自检快照。
/// 检测依据：验证页 URL 形态、可见验证控件/滑块容器、可见风险/验证提示文本。
/// </summary>
public static class RiskChallengeDetector
{
    private static readonly Regex StrongRiskText = new(
        "(请完成安全验证|请完成验证|请拖动滑块|向右滑动完成|拖动滑块完成|滑块验证|完成安全验证|安全验证失败|人机验证|访问异常|访问受限|请求过于频繁|操作过于频繁|检测到异常|检测到风险|网络环境存在风险|请先完成验证|请稍后再试|系统繁忙|Access Denied|unusual traffic|Verify you are human|Are you a robot)",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    /// <summary>基于 URL 的确定性风控页判断，可单独测试。</summary>
    public static string? ClassifyUrl(string? url)
    {
        if (string.IsNullOrWhiteSpace(url) || !Uri.TryCreate(url, UriKind.Absolute, out var uri)) return null;
        var host = uri.Host.ToLowerInvariant();
        var path = uri.AbsolutePath.ToLowerInvariant();
        var full = uri.AbsoluteUri.ToLowerInvariant();
        if (full.Contains("punish?x5secdata") || full.Contains("_tmd_") && full.Contains("punish"))
            return "AlibabaX5Punish";
        if (host == "wappass.baidu.com") return "BaiduPassportOrChallenge";
        if (host.EndsWith("captcha.", StringComparison.Ordinal) || host.StartsWith("captcha.", StringComparison.Ordinal))
            return "CaptchaHost";
        if (path.Contains("/captcha") || path.Contains("/nocaptcha") || path.Contains("security-check") || path.Contains("verify-human"))
            return "CaptchaPath";
        return null;
    }

    /// <summary>
    /// InspectPageAsync 的纯分析部分：输入可见文本、可见控件标记、页面 URL 与已探测到的风控 SDK，输出检测结论。
    /// </summary>
    public static (bool IsChallenge, string Kind, List<string> Evidence) Analyze(
        string? url, string? visibleText, IEnumerable<string>? visibleWidgets, IEnumerable<string>? sdks)
    {
        var evidence = new List<string>();
        var kind = ClassifyUrl(url);
        if (kind != null) evidence.Add($"url={kind}");

        if (visibleWidgets != null)
        {
            var widgets = visibleWidgets.Where(w => !string.IsNullOrWhiteSpace(w)).Distinct().Take(6).ToList();
            foreach (var w in widgets) evidence.Add("widget=" + Clip(w, 80));
            // 只采集真正的验证控件（滑块/点选/图形验证/第三方验证 iframe），普通表单里的
            // input.s-captcha / div.form-captcha（手机短信“获取验证码”）不属于验证挑战。
            // 纯分析入口再加一层保护：只接受明确的滑块/第三方验证/图形验证控件；
            // 带“获取验证码/短信验证码/请输入验证码”的普通短信表单控件不计为挑战。
            var challengeWidgets = widgets.Where(w =>
                Regex.IsMatch(w, "滑块|geetest|yidun|baxia|nc_1|nc-container|nc_wrapper|nc_iconfont|nc-lang|slider-verify|slide-verify|slideVerify|verify-wrap|verifybox|verify-box|captcha-body|captcha-img|captcha-image|graphic-captcha|iframe\\[src\\*=\"(captcha|verify)|img\\[src\\*=\"captcha|iframe =>|img =>", RegexOptions.IgnoreCase))
                .ToList();
            if (challengeWidgets.Count > 0)
                kind ??= "VisibleCaptchaWidget";
        }

        if (!string.IsNullOrWhiteSpace(visibleText))
        {
            var m = StrongRiskText.Match(visibleText);
            if (m.Success)
            {
                evidence.Add("text=" + m.Value);
                kind ??= m.Value.Contains("验证") || Regex.IsMatch(m.Value, "captcha|robot|human", RegexOptions.IgnoreCase)
                    ? "RiskVerificationText" : "RiskInterstitialText";
            }
        }

        if (sdks != null)
        {
            var names = sdks.Where(s => !string.IsNullOrWhiteSpace(s)).Distinct().Take(8).ToList();
            if (names.Count > 0) evidence.Add("sdk=" + string.Join(",", names));
        }

        return (kind != null, kind ?? "None", evidence);
    }

    /// <summary>
    /// 只读检查当前页面；任何脚本异常只返回 null，不影响业务流程。调用方取消仍向上传播。
    /// </summary>
    public static async Task<RiskChallengeSnapshot?> InspectAsync(IPage? page, CancellationToken token)
    {
        if (page == null || page.IsClosed) return null;
        try
        {
            var probeTask = page.EvaluateAsync<string>("""
                () => {
                    const txt = (document.body?.innerText || '').replace(/\s+/g, ' ').trim();
                    const visible = (el) => {
                        try {
                            const r = el.getBoundingClientRect();
                            if (r.width < 2 || r.height < 2) return false;
                            const s = getComputedStyle(el);
                            return s.display !== 'none' && s.visibility !== 'hidden' && Number(s.opacity) > 0.05;
                        } catch { return false; }
                    };
                    const widgetSelectors = [
                        '#nc_1_n1z', '.btn_slide', '.slidetounlock', '#nc_1_wrapper', '.nc-container', '.nc_wrapper',
                        '.geetest_holder', '.geetest_panel', '.yidun_popup', '.yidun', '.baxia-dialog', '#baxia-dialog-content',
                        '.nc_iconfont', '.nc-lang-cnt',
                        'iframe[src*="captcha"]', 'iframe[src*="verify"]',
                        'img[src*="captcha" i]', '[class*="slider-verify" i]', '[class*="slide-verify" i]',
                        '[class*="slideVerify" i]', '.verify-wrap', '.verifybox', '.verify-box',
                        '.captcha-body', '.captcha-img', '.captcha-image', '[class*="graphic-captcha" i]'
                    ];
                    const widgets = [];
                    let widgetProbeCount = 0;
                    for (const sel of widgetSelectors) {
                        let nodes;
                        try { nodes = document.querySelectorAll(sel); } catch { continue; }
                        if (widgetProbeCount >= 160) break;
                        for (const el of nodes) {
                            widgetProbeCount++;
                            if (widgets.length >= 12) break;
                            if (!visible(el)) continue;
                            const tag = el.tagName.toLowerCase();
                            const id = el.id ? '#' + el.id : '';
                            const cls = typeof el.className === 'string' && el.className.trim() ? '.' + el.className.trim().split(/\s+/).slice(0, 2).join('.') : '';
                            const label = (el.getAttribute('placeholder') || el.getAttribute('aria-label') || el.innerText || '').replace(/\s+/g, ' ').trim().slice(0, 40);
                            widgets.push((sel + ' => ' + tag + id + cls + (label ? ' "' + label + '"' : '')).slice(0, 120));
                        }
                    }
                    const sdkProbe = ['AWSC', 'awsc', 'BaxiaCommon', '__baxia_entry_config__', '__sec_entry_loaded',
                        '_sufei_data', '__sufei_data', 'sufei', 'umid', 'WebUMID', '__um__', '__wpk', '_cf_chl_opt',
                        'NcSlider', 'nc', '__fourier', 'FYModule', '__baxia_aplus_'];
                    const sdks = [];
                    for (const name of sdkProbe) {
                        try { if (typeof window[name] !== 'undefined') sdks.push(name + ':' + (typeof window[name])); } catch { }
                    }
                    const scriptRe = /(sufei|baxia|awsc|webumid|secdev|wappass|captcha|nocaptcha|geetest|yidun|verify|\/nc\/|nc\.js|fireye|risk|slide)/i;
                    const riskScripts = [];
                    for (const s of Array.from(document.scripts || [])) {
                        const src = s.src || '';
                        if (src && scriptRe.test(src)) riskScripts.push(src.slice(0, 240));
                    }
                    try {
                        const entries = performance.getEntriesByType('resource') || [];
                        for (const e of entries) {
                            const name = e.name || '';
                            if (scriptRe.test(name) && !riskScripts.includes(name.slice(0, 240))) riskScripts.push(name.slice(0, 240));
                            if (riskScripts.length >= 20) break;
                        }
                    } catch { }
                    const cdc = [];
                    try {
                        for (const k of Object.getOwnPropertyNames(document)) {
                            if (/^(\$|_)?cdc_|^__driver|^__webdriver|^__selenium|^_Selenium|^__fxdriver|^_phantom/i.test(k)) cdc.push(k);
                        }
                    } catch { }
                    const wcdc = [];
                    try {
                        for (const k of Object.getOwnPropertyNames(window)) {
                            if (/^__playwright|^__pw_|^__webdriver|^callPhantom$|^_phantom$|^__nightmare|^__puppeteer|^__driver/i.test(k)) wcdc.push(k);
                        }
                    } catch { }
                    let gl = null;
                    try {
                        const c = document.createElement('canvas');
                        const g = c.getContext('webgl') || c.getContext('experimental-webgl');
                        if (g) {
                            const ext = g.getExtension('WEBGL_debug_renderer_info');
                            gl = {
                                vendor: ext ? g.getParameter(ext.UNMASKED_VENDOR_WEBGL) : g.getParameter(g.VENDOR),
                                renderer: ext ? g.getParameter(ext.UNMASKED_RENDERER_WEBGL) : g.getParameter(g.RENDERER)
                            };
                        }
                    } catch { }
                    const conn = navigator.connection || navigator.mozConnection || navigator.webkitConnection;
                    return JSON.stringify({
                        url: location.href,
                        title: document.title || '',
                        readyState: document.readyState,
                        visibleText: txt.slice(0, 6000),
                        widgets,
                        sdks,
                        riskScripts,
                        env: {
                            ua: navigator.userAgent,
                            platform: navigator.platform,
                            webdriver: navigator.webdriver,
                            languages: navigator.languages,
                            language: navigator.language,
                            hardwareConcurrency: navigator.hardwareConcurrency,
                            deviceMemory: navigator.deviceMemory ?? null,
                            maxTouchPoints: navigator.maxTouchPoints,
                            pluginsLen: navigator.plugins ? navigator.plugins.length : -1,
                            pdfViewerEnabled: navigator.pdfViewerEnabled ?? null,
                            cookieEnabled: navigator.cookieEnabled,
                            onLine: navigator.onLine,
                            touch: 'ontouchstart' in window,
                            hasChromeObject: !!window.chrome,
                            cdcKeys: cdc,
                            windowAutomationKeys: wcdc,
                            callPhantom: 'callPhantom' in window,
                            phantom: '_phantom' in window,
                            screen: { w: screen.width, h: screen.height, aw: screen.availWidth, ah: screen.availHeight, cd: screen.colorDepth },
                            win: { iw: innerWidth, ih: innerHeight, ow: outerWidth, oh: outerHeight, dpr: devicePixelRatio },
                            gap: { w: outerWidth - innerWidth, h: outerHeight - innerHeight },
                            tzOffsetMin: new Date().getTimezoneOffset(),
                            tz: Intl.DateTimeFormat().resolvedOptions().timeZone,
                            webgl: gl,
                            connection: conn ? { effectiveType: conn.effectiveType, type: conn.type, rtt: conn.rtt, downlink: conn.downlink } : null,
                            hasFocus: document.hasFocus(),
                            visibility: document.visibilityState
                        }
                    });
                }
                """);
            string raw;
            try
            {
                raw = await probeTask.WaitAsync(TimeSpan.FromMilliseconds(3500), token);
            }
            catch
            {
                // 监听被 WaitAsync 放弃的底层任务，避免页面导航/关闭后 Playwright 异常成为 UnobservedTaskException。
                if (!probeTask.IsCompleted)
                    _ = probeTask.ContinueWith(t => _ = t.Exception, CancellationToken.None,
                        TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
                throw;
            }
            if (string.IsNullOrWhiteSpace(raw)) return null;
            var root = JObject.Parse(raw);
            var url = root.Value<string>("url") ?? page.Url;
            var title = root.Value<string>("title") ?? "";
            var text = root.Value<string>("visibleText") ?? "";
            var widgets = root["widgets"]?.Select(x => x.ToString()).ToList() ?? new List<string>();
            var sdks = root["sdks"]?.Select(x => x.ToString()).ToList() ?? new List<string>();
            var riskScripts = root["riskScripts"]?.Select(x => x.ToString()).ToList() ?? new List<string>();
            var analysis = Analyze(url, text, widgets, sdks);
            return new RiskChallengeSnapshot
            {
                Url = url,
                Title = title,
                IsChallenge = analysis.IsChallenge,
                Kind = analysis.Kind,
                Evidence = analysis.Evidence,
                RiskSdks = sdks,
                RiskScripts = riskScripts,
                BrowserEnv = root["env"] as JObject ?? new JObject(),
            };
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            throw;
        }
        catch
        {
            return null;
        }
    }

    private static string Clip(string value, int max) => value.Length <= max ? value : value[..max];
}
