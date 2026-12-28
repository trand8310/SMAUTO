namespace TaskWorker
{
    using Microsoft.Playwright;
    using System.Text;


    public static class CenterClickableFinder
    {
        /// <summary>
        /// 只读扫描视口中心区域可点击元素并返回 ElementHandle 列表，不向 DOM 写入任何自定义属性，
        /// 且兼容 CDP 附加模式（page.ViewportSize == null 时自动回退到 window.innerWidth/innerHeight）。
        /// 调用方负责释放返回的 IElementHandle。
        /// </summary>
        public static async Task<List<IElementHandle>> FindCandidatesAsync(
            IPage page,
            double xMinRatio = 0.30,
            double xMaxRatio = 0.70,
            double yMinRatio = 0.30,
            double yMaxRatio = 0.70,
            int xSteps = 5,
            int ySteps = 5,
            CancellationToken cancellationToken = default,
            bool excludeDownloadLinks = false)
        {
            var handles = new List<IElementHandle>();
            if (page == null || page.IsClosed)
                return handles;

            NormalizeArgs(
                page,
                ref xMinRatio,
                ref xMaxRatio,
                ref yMinRatio,
                ref yMaxRatio,
                ref xSteps,
                ref ySteps,
                out int vw,
                out int vh);

            var script = BuildFinderScript();
            await using var arrayHandle = await page.EvaluateHandleAsync(
                script,
                new object[] { vw, vh, xMinRatio, xMaxRatio, yMinRatio, yMaxRatio, xSteps, ySteps, excludeDownloadLinks })
                .WaitAsync(cancellationToken);

            var props = await arrayHandle.GetPropertiesAsync().WaitAsync(cancellationToken);
            foreach (var kv in props.OrderBy(p => int.TryParse(p.Key, out var idx) ? idx : int.MaxValue))
            {
                var el = kv.Value.AsElement();
                if (el != null)
                    handles.Add(el);
                else
                    await kv.Value.DisposeAsync();
            }
            return handles;
        }

        private static void NormalizeArgs(
            IPage page,
            ref double xMinRatio,
            ref double xMaxRatio,
            ref double yMinRatio,
            ref double yMaxRatio,
            ref int xSteps,
            ref int ySteps,
            out int vw,
            out int vh)
        {
            vw = page.ViewportSize?.Width ?? 0;
            vh = page.ViewportSize?.Height ?? 0;

            xMinRatio = ClampRatio(xMinRatio);
            xMaxRatio = ClampRatio(xMaxRatio);
            yMinRatio = ClampRatio(yMinRatio);
            yMaxRatio = ClampRatio(yMaxRatio);

            if (xMinRatio > xMaxRatio)
                (xMinRatio, xMaxRatio) = (xMaxRatio, xMinRatio);

            if (yMinRatio > yMaxRatio)
                (yMinRatio, yMaxRatio) = (yMaxRatio, yMinRatio);

            xSteps = Math.Clamp(xSteps, 2, 9);
            ySteps = Math.Clamp(ySteps, 2, 9);
        }

        private static double ClampRatio(double value)
        {
            if (value < 0) return 0;
            if (value > 1) return 1;
            return value;
        }


        private static string BuildFinderScript()
        {
            var sb = new StringBuilder();

            sb.Append(
@"([vwArg, vhArg, xMinRatio, xMaxRatio, yMinRatio, yMaxRatio, xSteps, ySteps, excludeDownloadLinks]) => {
    const vw = vwArg > 0 ? vwArg : (window.innerWidth || document.documentElement.clientWidth || 0);
    const vh = vhArg > 0 ? vhArg : (window.innerHeight || document.documentElement.clientHeight || 0);
    if (vw <= 0 || vh <= 0) return [];
    const downloadTextRe = /(立即下载|安全下载|官方下载|高速下载|极速下载|免费下载|安卓下载|下载app|下载应用|下载游戏|立即安装|点击下载|打开app|打开淘宝|打开京东|打开1688|打开爱采购|去app|立即登录|获取验证码|免费注册|隐私政策|用户协议|平台服务协议|服务条款|法律声明|营业执照|icp备|公网安备|版权声明)/i;
    const downloadUrlRe = /(\.apk(\?|$|#)|\.ipa(\?|$|#)|\.exe(\?|$|#)|\.zip(\?|$|#)|\.rar(\?|$|#)|\.7z(\?|$|#)|\/download(\/|\?|$)|appdown|downapk|terms\.alicdn\.com|legal-agreement|beian\.miit\.gov\.cn|\/privacy|\/legal)/i;

    function buildPercents(min, max, steps) {
        if (steps <= 1) return [(min + max) / 2];
        const arr = [];
        const span = max - min;
        for (let i = 0; i < steps; i++) {
            arr.push(min + span * (i / (steps - 1)));
        }
        return arr;
    }

    const xPercents = buildPercents(xMinRatio, xMaxRatio, xSteps);
    const yPercents = buildPercents(yMinRatio, yMaxRatio, ySteps);

    const results = [];
    const seen = new Set();
    let markedCount = 0;

    function tryParseUrl(raw) {
        if (!raw || typeof raw !== 'string') return null;
        const value = raw.trim();
        if (!value) return null;

        try {
            return new URL(value, location.href);
        } catch {
            return null;
        }
    }

    function isHttpProtocol(urlObj) {
        if (!urlObj || !urlObj.protocol) return false;
        const p = String(urlObj.protocol).toLowerCase();
        return p === 'http:' || p === 'https:';
    }

    function containsAny(text, keywords) {
        if (!text) return false;
        const s = String(text).toLowerCase();
        for (const k of keywords) {
            if (s.includes(k)) return true;
        }
        return false;
    }

    function isBlockedHost(hostname) {
        if (!hostname) return false;
        const h = String(hostname).toLowerCase();

        const exactBlockedHosts = [
            'work.weixin.qq.com',
            'weixin.qq.com',
            'open.weixin.qq.com',
            'qm.qq.com',
            'w.url.cn',
            'c.pc.qq.com',
            'connect.qq.com',
            'graph.qq.com'
        ];

        if (exactBlockedHosts.includes(h))
            return true;

        const suffixBlocked = [
            '.work.weixin.qq.com',
            '.weixin.qq.com',
            '.open.weixin.qq.com',
            '.qm.qq.com',
            '.url.cn'
        ];

        for (const s of suffixBlocked) {
            if (h.endsWith(s)) return true;
        }

        return false;
    }

    function isBlockedHttpAppLink(urlObj) {
        if (!urlObj) return false;
        if (!isHttpProtocol(urlObj)) return true;
        if (isBlockedHost(urlObj.hostname)) return true;

        const path = (urlObj.pathname || '').toLowerCase();
        const search = (urlObj.search || '').toLowerCase();
        const hash = (urlObj.hash || '').toLowerCase();
        const full = path + search + hash;

        const blockedPathParts = [
            '/ca/',
            '/cgi-bin/',
            '/deeplink',
            '/deep-link',
            '/deep_link',
            '/openapp',
            '/launch',
            '/jump',
            '/invoke',
            '/universal-link'
        ];

        for (const p of blockedPathParts) {
            if (path.includes(p)) return true;
        }

        const blockedKeywords = [
            'weixin',
            'wechat',
            'wxwork',
            'mqq',
            'qqlaunch',
            'customer_channel=',
            'scheme=',
            'scheme%3a',
            'deeplink',
            'deep_link',
            'openapp',
            'launchapp',
            'launch=',
            'intent:',
            'weixin:',
            'wxwork:',
            'mqq:',
            'qq:'
        ];

        if (containsAny(full, blockedKeywords))
            return true;

        return false;
    }

    function isSafeWebUrl(raw) {
        if (!raw || typeof raw !== 'string')
            return true;

        const value = raw.trim();
        if (!value)
            return true;

        const urlObj = tryParseUrl(value);
        if (!urlObj)
            return true;

        return !isBlockedHttpAppLink(urlObj);
    }

    function hasBlockedUrlAttribute(el) {
        if (!el || !el.getAttribute) return false;

        const attrs = [
            'href',
            'data-href',
            'data-url',
            'data-link',
            'data-jump',
            'data-redirect',
            'data-target-url',
            'formaction',
            'action',
            'xlink:href'
        ];

        for (const name of attrs) {
            const val = el.getAttribute(name);
            if (!val) continue;

            if (!isSafeWebUrl(val))
                return true;
        }

        return false;
    }

    function hasBlockedOnclick(el) {
        if (!el || !el.getAttribute) return false;

        const onclickText = el.getAttribute('onclick') || '';
        if (!onclickText) return false;

        const s = onclickText.toLowerCase();

        const blockedSnippets = [
            'javascript:',
            'mailto:',
            'tel:',
            'sms:',
            'intent:',
            'weixin:',
            'wxwork:',
            'wechat:',
            'mqq:',
            'qq:',
            'alipays:',
            'openapp',
            'launchapp',
            'deeplink',
            'deep_link'
        ];

        if (containsAny(s, blockedSnippets))
            return true;

        if ((s.includes('location.href') || s.includes('window.open') || s.includes('open(')) &&
            containsAny(s, ['weixin', 'wechat', 'wxwork', 'qq', 'mqq']))
            return true;

        return false;
    }

    function isAllowedTarget(el) {
        if (!el) return false;

        const linkLike = el.closest('a, area, form');
        if (linkLike && hasBlockedUrlAttribute(linkLike))
            return false;

        if (hasBlockedUrlAttribute(el))
            return false;

        if (hasBlockedOnclick(el))
            return false;

        if (excludeDownloadLinks) {
            if (el.hasAttribute && el.hasAttribute('download'))
                return false;
            if (linkLike && linkLike.hasAttribute && linkLike.hasAttribute('download'))
                return false;
            const text = ((el.innerText || el.textContent || '') + ' ' + (el.getAttribute ? (el.getAttribute('aria-label') || '') : '')).replace(/\s+/g, ' ').trim();
            if (text.length <= 40 && downloadTextRe.test(text))
                return false;
            const href = (linkLike && linkLike.getAttribute && (linkLike.getAttribute('href') || linkLike.getAttribute('data-url')))
                || (el.getAttribute && (el.getAttribute('href') || el.getAttribute('data-url'))) || '';
            if (href && downloadUrlRe.test(String(href).toLowerCase()))
                return false;
        }

        return true;
    }

    function isVisible(el) {
        if (!el) return false;

        const style = getComputedStyle(el);
        if (style.display === 'none') return false;
        if (style.visibility === 'hidden') return false;
        if (style.pointerEvents === 'none') return false;
        if (parseFloat(style.opacity || '1') <= 0.05) return false;

        const rect = el.getBoundingClientRect();
        if (!rect) return false;
        if (rect.width < 2 || rect.height < 2) return false;
        if (rect.bottom <= 0 || rect.right <= 0 || rect.left >= vw || rect.top >= vh) return false;

        return true;
    }

    function isReasonableArea(el) {
        const rect = el.getBoundingClientRect();
        if (!rect) return false;

        const area = rect.width * rect.height;
        if (area < 36) return false;

        // 太大的容器通常不是理想点击目标
        if (rect.width > vw * 0.95 && rect.height > vh * 0.45) return false;

        return true;
    }

    function isClickable(el) {
        if (!el) return false;
        if (el.disabled) return false;
        if (!isAllowedTarget(el)) return false;

        const tag = (el.tagName || '').toLowerCase();
        if (tag === 'html' || tag === 'body') return false;

        if (tag === 'a' || tag === 'area') {
            const href = el.getAttribute('href') || '';
            if (!href) return false;
            return isSafeWebUrl(href);
        }

        if (tag === 'button' || tag === 'summary' || tag === 'label') return true;
        if (tag === 'input' && el.type !== 'hidden') return true;

        const role = (el.getAttribute('role') || '').toLowerCase();
        if (role === 'button' || role === 'link' || role === 'menuitem' || role === 'tab')
            return true;

        if (el.hasAttribute('onclick')) return true;
        if (el.hasAttribute('tabindex') && el.tabIndex >= 0) return true;
        if (el.hasAttribute('aria-expanded')) return true;
        if (el.hasAttribute('aria-pressed')) return true;

        const style = getComputedStyle(el);
        if (style.cursor === 'pointer') return true;

        return false;
    }

    function getClickableAncestor(el) {
        let cur = el;
        while (cur && cur !== document.documentElement) {
            if (isVisible(cur) && isClickable(cur) && isReasonableArea(cur)) {
                return cur;
            }
            cur = cur.parentElement;
        }
        return null;
    }

    function getSelectorHint(el) {
        if (!el) return '';

        const tag = (el.tagName || '').toLowerCase();
        const id = el.id ? ('#' + el.id) : '';
        const cls = el.classList && el.classList.length > 0
            ? '.' + Array.from(el.classList).slice(0, 2).join('.')
            : '';

        const dataType = el.getAttribute('data-type');
        const dt = dataType ? ('[data-type=""' + dataType + '""]') : '';

        return '' + tag + id + cls + dt;
    }

    function addResult(hit) {
        const rect = hit.getBoundingClientRect();

        const key =
            (hit.tagName || '') + '|' +
            (hit.id || '') + '|' +
            (hit.className || '') + '|' +
            Math.round(rect.left) + '|' +
            Math.round(rect.top) + '|' +
            Math.round(rect.width) + '|' +
            Math.round(rect.height);

        if (seen.has(key))
            return false;

        seen.add(key);

        const cx = rect.left + rect.width / 2;
        const cy = rect.top + rect.height / 2;

        const dx = Math.abs(cx - vw / 2);
        const dy = Math.abs(cy - vh / 2);

        let score = 1000 - dx * 2 - dy * 2;

        const area = rect.width * rect.height;
        if (area < 100) score -= 120;
        else if (area < 180) score -= 50;
        else if (area > vw * vh * 0.20) score -= 120;

        const tag = (hit.tagName || '').toLowerCase();
        if (tag === 'button' || tag === 'a') score += 40;
        if (tag === 'input') score += 20;

        results.push({
            el: hit,
            score: score
        });

        return true;
    }

    for (const xp of xPercents) {
        for (const yp of yPercents) {
            const x = Math.round(vw * xp);
            const y = Math.round(vh * yp);

            const stack = document.elementsFromPoint(x, y);
            if (!stack || stack.length === 0) continue;

            for (const raw of stack) {
                const hit = getClickableAncestor(raw);
                if (!hit) continue;

                addResult(hit);
                break;
            }
        }
    }

    results.sort((a, b) => b.score - a.score);
    return results.map(r => r.el);
}");

            return sb.ToString();
        }
    }
}