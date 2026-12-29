using Microsoft.Playwright;

namespace TaskWorker.PageActions;

public enum SearchAdDetectionStatus { Found, ConfirmedAbsent, Uncertain }
public sealed record SearchAdDetection(SearchAdDetectionStatus Status, int Count, string Reason);

/// <summary>Count existing business markers; do not treat an unrecognised visible ad label as absence.</summary>
public static class SearchAdMarkerDetector
{
    public const string Selector = "div[ad_dot_url^='http'],div.ad-wolong-container:has(a[data-url^='http'])";

    public static async Task<SearchAdDetection> DetectAsync(IPage page, bool previouslyObserved,
        Func<bool> bindingValid, CancellationToken token)
    {
        try
        {
            for (int attempt = 0; attempt < 3; attempt++)
            {
                token.ThrowIfCancellationRequested();
                if (page.IsClosed || !bindingValid()) return new(SearchAdDetectionStatus.Uncertain, 0, "page_binding_changed");
                string url = page.Url;
                int count = await page.Locator(Selector).CountAsync().WaitAsync(TimeSpan.FromSeconds(3), token);
                if (page.IsClosed || !bindingValid() || page.Url != url) return new(SearchAdDetectionStatus.Uncertain, 0, "page_changed");
                if (count > 0) return new(SearchAdDetectionStatus.Found, count, "matched_business_marker");

                bool visibleLabel = await page.EvaluateAsync<bool>(@"() => Array.from(document.querySelectorAll('body *')).some(el => {
                    if (el.children.length || !/^(广告|推广)$/.test((el.textContent || '').trim())) return false;
                    const r = el.getBoundingClientRect();
                    if (r.width <= 1 || r.height <= 1 || r.bottom <= 0 || r.top >= innerHeight || r.right <= 0 || r.left >= innerWidth) return false;
                    for (let p = el; p; p = p.parentElement) {
                        const s = getComputedStyle(p);
                        if (s.display === 'none' || s.visibility !== 'visible' || Number(s.opacity) === 0) return false;
                    }
                    return true;
                })").WaitAsync(TimeSpan.FromSeconds(3), token);
                if (page.IsClosed || !bindingValid() || page.Url != url) return new(SearchAdDetectionStatus.Uncertain, 0, "page_changed");
                if (!visibleLabel && !previouslyObserved) return new(SearchAdDetectionStatus.ConfirmedAbsent, 0, "no_marker_or_visible_label");
                // 部分关键词神马只返回极简占位页：若干可见“广告”空标签 + 活动入口 + 页脚，没有业务标记、没有 data-url 链接、
                // 没有滚动空间，且连续采样完全一致。这不是未识别的广告模板，而是稳定的无广告空页：按无广告快速完成，
                // 不再走约 40 秒的浏览+停留。曾观察到广告标记后又消失的页面、或任何带真实广告链接的页面都不走此分支。
                if (visibleLabel && !previouslyObserved
                    && await IsStableEmptyPlaceholderAsync(page, bindingValid, token))
                    return new(SearchAdDetectionStatus.ConfirmedAbsent, 0, "stable_keyword_empty_page_without_ads");
                if (attempt < 2) await Task.Delay(350, token);
                else return new(SearchAdDetectionStatus.Uncertain, 0, visibleLabel ? "visible_label_without_marker" : "previous_marker_no_longer_matched");
            }
        }
        catch (OperationCanceledException) { throw; }
        catch (TimeoutException) when (!page.IsClosed && bindingValid() && page.Context.Browser?.IsConnected != false)
        { return new(SearchAdDetectionStatus.Uncertain, 0, "check_timeout"); }
        catch (PlaywrightException ex) when (!page.IsClosed && bindingValid() && page.Context.Browser?.IsConnected != false &&
            !ex.Message.Contains("closed", StringComparison.OrdinalIgnoreCase) && !ex.Message.Contains("crash", StringComparison.OrdinalIgnoreCase))
        { return new(SearchAdDetectionStatus.Uncertain, 0, "page_check_failed"); }
        return new(SearchAdDetectionStatus.Uncertain, 0, "unknown");
    }

    /// <summary>
    /// 连续 3 次采样确认页面是“稳定无广告占位页”：文档已可交互(非 loading)、无业务广告标记、无 http data-url 链接、
    /// 存在可见“广告/推广”空标签、正文很短、无纵向滚动空间，且签名（正文哈希/正文长度/链接数/图片数/滚动高度）不变。
    /// 只读检测；页面绑定变化、采样期间出现标记或内容变化立即返回 false。
    /// </summary>
    public static async Task<bool> IsStableEmptyPlaceholderAsync(IPage page, Func<bool> bindingValid, CancellationToken token)
    {
        try
        {
            string? previous = null;
            for (int i = 0; i < 3; i++)
            {
                token.ThrowIfCancellationRequested();
                if (page.IsClosed || !bindingValid()) return false;
                string url = page.Url;
                var probeTask = page.EvaluateAsync<string>("""
                    () => {
                        // 长连接/慢资源可能让 readyState 长期停在 interactive，但页面内容已可见且连续稳定；
                        // 只排除尚在 loading 的文档壳，其余仍由后面的标记/链接/正文/滚动与三次签名一致性共同约束。
                        if (document.readyState === 'loading') return '';
                        if (document.querySelectorAll("div[ad_dot_url^='http'],div.ad-wolong-container:has(a[data-url^='http'])").length > 0) return '';
                        const dataAnchors = Array.from(document.querySelectorAll('a[data-url]'))
                            .filter(a => /^https?:/i.test((a.getAttribute('data-url') || '').trim()));
                        if (dataAnchors.length > 0) return '';
                        const text = (document.body?.innerText || '').replace(/\s+/g, ' ').trim();
                        if (!text || text.length > 120) return '';
                        const hasVisibleLabel = Array.from(document.querySelectorAll('body *')).some(el => {
                            if (el.children.length || !/^(广告|推广)$/.test((el.textContent || '').trim())) return false;
                            const r = el.getBoundingClientRect();
                            if (r.width <= 1 || r.height <= 1 || r.bottom <= 0 || r.top >= innerHeight || r.right <= 0 || r.left >= innerWidth) return false;
                            for (let p = el; p; p = p.parentElement) {
                                const s = getComputedStyle(p);
                                if (s.display === 'none' || s.visibility !== 'visible' || Number(s.opacity) === 0) return false;
                            }
                            return true;
                        });
                        if (!hasVisibleLabel) return '';
                        const se = document.scrollingElement || document.documentElement;
                        const scrollHeight = se ? se.scrollHeight : 0;
                        if (scrollHeight > innerHeight + 8) return '';
                        let hash = 0;
                        for (let i = 0; i < text.length; i++) hash = (hash * 31 + text.charCodeAt(i)) | 0;
                        return [location.href, text.length, hash, document.querySelectorAll('a').length,
                            document.querySelectorAll('img').length, scrollHeight].join('|');
                    }
                    """);
                string signature;
                try
                {
                    signature = await probeTask.WaitAsync(TimeSpan.FromMilliseconds(2000), token);
                }
                catch
                {
                    // WaitAsync 超时/取消不会结束底层 Playwright 任务；导航导致其稍后失败时必须观察异常，避免 UnobservedTaskException。
                    if (!probeTask.IsCompleted)
                        _ = probeTask.ContinueWith(t => _ = t.Exception, CancellationToken.None,
                            TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
                    throw;
                }
                if (page.IsClosed || !bindingValid() || page.Url != url) return false;
                if (string.IsNullOrEmpty(signature)) return false;
                if (previous != null && signature != previous) return false;
                previous = signature;
                if (i < 2) await Task.Delay(350, token);
            }
            return true;
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            throw;
        }
        catch
        {
            return false;
        }
    }
}
