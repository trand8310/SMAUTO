using Microsoft.Playwright;
using HumanTouchP3.Input;
using TaskWorker.Models;

namespace TaskWorker.LandingPolicy;

internal static class ViewportLandingInteraction
{
    public static Task<bool> BrowseAsync(WorkerRunContext ctx, string name, CancellationToken token)
        => BrowseAsync(ctx, name, token, LandingBrowseProfile.DefaultList);

    public static async Task<bool> BrowseAsync(
        WorkerRunContext ctx,
        string name,
        CancellationToken token,
        LandingBrowseProfile? profile)
    {
        var effective = profile ?? LandingBrowseProfile.DefaultList;
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(token);
        budget.CancelAfter(Math.Max(5000, effective.BudgetMs));
        var completed = false;
        await ctx.Operator.OptionalAsync(name + " browse", async () =>
            completed = await BrowseCoreAsync(ctx, name, effective, budget.Token), token);
        return completed;
    }

    private static async Task<bool> BrowseCoreAsync(
        WorkerRunContext ctx,
        string name,
        LandingBrowseProfile profile,
        CancellationToken token)
    {
        var page = ctx.Page;
        if (page == null || page.IsClosed) return false;
        var initialUrl = page.Url;
        var binding = ctx.ActivePage;
        if (binding == null || !ReferenceEquals(binding.Page, page)) return false;

        // 首次加载先判断是否存在有效纵向滚动空间：短页直接静止阅读，不发无效滑动
        bool? scrollSpace = await TaskWorker.PageActions.EntryScrollProbe.HasScrollSpaceAsync(page, token);
        if (scrollSpace == false)
        {
            ctx.Operator.Log($"{name}: 页面无纵向滚动空间，静止自然阅读");
            var staticPause = TimeSpan.FromMilliseconds(Random.Shared.Next(profile.StaticReadMinMs, profile.StaticReadMaxMs + 1));
            await Task.Delay(staticPause, token);
            ctx.human.Session.RecordObserve(staticPause);
            return !page.IsClosed && ReferenceEquals(ctx.ActivePage, binding) && page.Url == initialUrl;
        }

        // 首屏先自然停顿审视，再开始滑动
        if (profile.InitialGlanceMaxMs > 0)
        {
            var glance = TimeSpan.FromMilliseconds(Random.Shared.Next(profile.InitialGlanceMinMs, profile.InitialGlanceMaxMs + 1));
            await Task.Delay(glance, token);
            ctx.human.Session.RecordObserve(glance);
            if (page.IsClosed || !ReferenceEquals(ctx.ActivePage, binding) || page.Url != initialUrl) return false;
        }

        // Only measure page length; candidates are still selected exclusively from the final viewport.
        bool longPage = false;
        try
        {
            longPage = await page.EvaluateAsync<bool>("() => { const e=document.scrollingElement; return !!e && e.scrollHeight > e.clientHeight * 4; }")
                .WaitAsync(TimeSpan.FromSeconds(2), token);
        }
        catch (TimeoutException) { }
        var minSwipes = longPage ? profile.LongPageMinSwipes : profile.MinSwipes;
        var maxSwipes = longPage ? profile.LongPageMaxSwipes : profile.MaxSwipes;
        if (maxSwipes < minSwipes) maxSwipes = minSwipes;
        var desired = Random.Shared.Next(minSwipes, maxSwipes + 1);
        bool allowBack = desired >= 3 && Random.Shared.Next(100) < profile.BackReviewChancePercent;
        int backAt = allowBack ? Random.Shared.Next(2, desired) : -1;
        var clock = System.Diagnostics.Stopwatch.StartNew();
        for (int i = 0; i < desired; i++)
        {
            token.ThrowIfCancellationRequested();
            if (page.IsClosed || !ReferenceEquals(ctx.ActivePage, binding) || page.Url != initialUrl) return false;
            // Reserve time for a final gesture within the existing overall list budget.
            if (clock.Elapsed >= TimeSpan.FromMilliseconds(profile.ActiveSwipeLimitMs)) break;
            var direction = i == backAt ? HumanSwipeDirection.Down : HumanSwipeDirection.Up;
            SwipeIntent intent;
            if (direction == HumanSwipeDirection.Down)
            {
                intent = SwipeIntent.BackReview;
            }
            else if (profile.PrimaryIntent == SwipeIntent.Reading)
            {
                intent = Random.Shared.Next(100) < profile.ReadingMixPercent ? SwipeIntent.Reading : SwipeIntent.Preview;
            }
            else
            {
                intent = Random.Shared.Next(100) < profile.ReadingMixPercent ? SwipeIntent.Reading : SwipeIntent.Preview;
            }

            var trace = await ctx.human!.Engine.SwipeAsync(page, binding.Session, new HumanTouchRequest
            {
                Direction = direction,
                Intent = intent,
                CheckScrollableBeforeSwipe = true,
                VerifyScrollChanged = true
            }, token);
            ctx.Operator.Log($"{name}: 浏览滑动={direction}/{intent}，实际滚动={trace?.ScrollChanged == true}");
            if (trace == null || !trace.ScrollChanged) break;
            var reading = TimeSpan.FromMilliseconds(Random.Shared.Next(profile.PauseMinMs, profile.PauseMaxMs + 1));
            await Task.Delay(reading, token);
            ctx.human.Session.RecordObserve(reading);
        }
        return !page.IsClosed && ReferenceEquals(ctx.ActivePage, binding) && page.Url == initialUrl;
    }
    internal static Task<int[]> GetVisibleCandidateIndicesAsync(ILocator offers, CancellationToken token)
        => offers.EvaluateAllAsync<int[]>("""
            elements => elements.flatMap((el, index) => {
                const doc = el.ownerDocument, win = doc.defaultView;
                const style = win.getComputedStyle(el), r = el.getBoundingClientRect();
                if (!el.isConnected || r.width <= 0 || r.height <= 0 ||
                    style.visibility !== 'visible' || style.display === 'none' ||
                    el.closest('[inert]') || el.matches(':disabled')) return [];
                const vv = win.visualViewport;
                let left = vv ? vv.offsetLeft : 0, top = vv ? vv.offsetTop : 0;
                let right = left + (vv ? vv.width : win.innerWidth);
                let bottom = top + (vv ? vv.height : win.innerHeight);
                for (let parent = el.parentElement; parent; parent = parent.parentElement) {
                    const s = win.getComputedStyle(parent), p = parent.getBoundingClientRect();
                    if (Number(s.opacity) === 0) return [];
                    // The document scrolling element's rectangle moves with the page;
                    // the viewport bounds above already represent its visible clip.
                    if (parent === doc.documentElement || parent === doc.scrollingElement) continue;
                    if (/auto|scroll|hidden|clip/.test(s.overflowX)) {
                        left = Math.max(left, p.left + parent.clientLeft);
                        right = Math.min(right, p.left + parent.clientLeft + parent.clientWidth);
                    }
                    if (/auto|scroll|hidden|clip/.test(s.overflowY)) {
                        top = Math.max(top, p.top + parent.clientTop);
                        bottom = Math.min(bottom, p.top + parent.clientTop + parent.clientHeight);
                    }
                }
                if (Number(style.opacity) === 0) return [];
                // Cover the central region used by TapAsync, including fixed-bar hit testing.
                for (const rx of [0.3, 0.5, 0.7]) for (const ry of [0.4, 0.5, 0.6]) {
                    const x = r.left + r.width * rx, y = r.top + r.height * ry;
                    if (x <= left || x >= right || y <= top || y >= bottom) return [];
                    const hit = doc.elementFromPoint(x, y);
                    if (!hit || !(hit === el || el.contains(hit))) return [];
                }
                return [index];
            })
            """).WaitAsync(token);

    /// <summary>
    /// 在视口可见且未被遮挡检测的基础上，额外过滤唤端、登录与（可选）下载按钮/链接，
    /// 避免在电商/B2B/阅读页误触“打开APP / 下载APP / 立即登录”或违反 NotTriggerDownload。
    /// </summary>
    internal static Task<int[]> GetSafeVisibleCandidateIndicesAsync(
        ILocator offers,
        bool excludeDownload,
        bool excludeLoginAndAppWake,
        CancellationToken token)
        => offers.EvaluateAllAsync<int[]>("""
            (elements, opts) => {
                const blockedSchemes = [
                    'javascript:', 'mailto:', 'tel:', 'sms:', 'intent:', 'market:',
                    'weixin:', 'wxwork:', 'mqq:', 'qq:', 'alipays:', 'tbopen:',
                    'taobao:', 'tmall:', 'openapp.jdmobile:', 'jdmobile:',
                    'wireless1688:', 'baiduboxapp:', 'snssdk', 'kwai:', 'pinduoduo:'
                ];
                const downloadExts = ['.apk', '.ipa', '.exe', '.msi', '.dmg', '.zip', '.rar', '.7z'];
                const downloadTextRe = /(立即下载|安全下载|官方下载|高速下载|极速下载|免费下载|安卓下载|下载app|下载应用|下载游戏|立即安装|点击下载|去下载|普通下载|本地下载)/i;
                const downloadUrlRe = /(\.apk(\?|$|#)|\/download(\/|\?|$)|appdown|downapk|dl\.apk)/i;
                const appWakeOrLoginRe = /(打开app|打开淘宝|打开天猫|打开京东|打开1688|打开爱采购|去app|app内打开|前往app|立即打开|唤起app|客户端打开|立即登录|登录\/注册|手机号登录|验证码登录|获取验证码|马上登录|免费注册|拨打电话|一键拨打|立即购买|加入购物车|立即抢购|去结算)/i;
                const legalFooterTextRe = /(隐私政策|用户协议|平台服务协议|服务条款|法律声明|营业执照|icp备|公网安备|版权声明|举报|投诉|权限说明|资质证照|规则中心)/i;
                const legalFooterUrlRe = /(terms\.alicdn\.com|legal-agreement|beian\.miit\.gov\.cn|beian\.gov\.cn|\/privacy|\/legal|\/agreement|\/license)/i;

                function collectUrlStrings(el) {
                    const out = [];
                    const nodes = [el, el.closest('a,area,form')].filter(Boolean);
                    for (const node of nodes) {
                        for (const attr of ['href', 'data-href', 'data-url', 'data-link', 'data-jump', 'data-redirect', 'onclick', 'formaction']) {
                            const v = node.getAttribute && node.getAttribute(attr);
                            if (v) out.push(String(v).trim().toLowerCase());
                        }
                    }
                    return out;
                }

                function isBlocked(el) {
                    const urls = collectUrlStrings(el);
                    for (const u of urls) {
                        for (const s of blockedSchemes) {
                            if (u.startsWith(s) || u.includes(s)) return true;
                        }
                        if (legalFooterUrlRe.test(u)) return true;
                        if (opts.excludeLoginAndAppWake && (u.includes('openapp') || u.includes('launchapp') || u.includes('deeplink') || u.includes('deep_link') || u.includes('login.m.taobao') || u.includes('havanalogin') || u.includes('plogin.m.jd') || u.includes('passport.'))) {
                            return true;
                        }
                        if (opts.excludeDownload) {
                            if (downloadExts.some(ext => u.includes(ext)) || downloadUrlRe.test(u)) return true;
                        }
                    }
                    const text = ((el.innerText || el.textContent || '') + ' ' + (el.getAttribute('aria-label') || '') + ' ' + (el.getAttribute('title') || '')).replace(/\s+/g, ' ').trim();
                    const cls = (typeof el.className === 'string' ? el.className : '').toLowerCase();
                    if (text.length <= 40 && legalFooterTextRe.test(text)) return true;
                    if (opts.excludeLoginAndAppWake) {
                        if (text.length <= 40 && appWakeOrLoginRe.test(text)) return true;
                        if (cls.includes('open-app') || cls.includes('openapp') || cls.includes('wake-app') || cls.includes('call-app')) return true;
                    }
                    if (opts.excludeDownload) {
                        if (el.hasAttribute('download') || el.closest('a[download]')) return true;
                        if (text.length <= 40 && downloadTextRe.test(text)) return true;
                        if (cls.includes('download-btn') || cls.includes('apk-download') || cls.includes('app-download')) return true;
                    }
                    return false;
                }

                return elements.flatMap((el, index) => {
                    const doc = el.ownerDocument, win = doc.defaultView;
                    const style = win.getComputedStyle(el), r = el.getBoundingClientRect();
                    if (!el.isConnected || r.width <= 0 || r.height <= 0 ||
                        style.visibility !== 'visible' || style.display === 'none' ||
                        el.closest('[inert]') || el.matches(':disabled')) return [];
                    if (isBlocked(el)) return [];
                    const vv = win.visualViewport;
                    let left = vv ? vv.offsetLeft : 0, top = vv ? vv.offsetTop : 0;
                    let right = left + (vv ? vv.width : win.innerWidth);
                    let bottom = top + (vv ? vv.height : win.innerHeight);
                    for (let parent = el.parentElement; parent; parent = parent.parentElement) {
                        const s = win.getComputedStyle(parent), p = parent.getBoundingClientRect();
                        if (Number(s.opacity) === 0) return [];
                        if (parent === doc.documentElement || parent === doc.scrollingElement) continue;
                        if (/auto|scroll|hidden|clip/.test(s.overflowX)) {
                            left = Math.max(left, p.left + parent.clientLeft);
                            right = Math.min(right, p.left + parent.clientLeft + parent.clientWidth);
                        }
                        if (/auto|scroll|hidden|clip/.test(s.overflowY)) {
                            top = Math.max(top, p.top + parent.clientTop);
                            bottom = Math.min(bottom, p.top + parent.clientTop + parent.clientHeight);
                        }
                    }
                    if (Number(style.opacity) === 0) return [];
                    for (const rx of [0.3, 0.5, 0.7]) for (const ry of [0.4, 0.5, 0.6]) {
                        const x = r.left + r.width * rx, y = r.top + r.height * ry;
                        if (x <= left || x >= right || y <= top || y >= bottom) return [];
                        const hit = doc.elementFromPoint(x, y);
                        if (!hit || !(hit === el || el.contains(hit))) return [];
                    }
                    return [index];
                });
            }
            """, new { excludeDownload, excludeLoginAndAppWake }).WaitAsync(token);
}
