using Microsoft.Playwright;
using System.Text.RegularExpressions;

namespace TaskWorker.LandingPolicy;

public enum LandingPageCategory
{
    GeneralContent,
    GameAppDownload,
    FinanceAppDownload,
    GeneralAppDownload
}

public sealed record LandingPageInspection(
    LandingPageCategory Category,
    bool HasDownloadCta,
    bool HasApkLink,
    string Reason);

/// <summary>
/// 识别游戏 APP、金融/借贷 APP、通用 APP 下载落地页与普通内容页，
/// 并提供只读的视口内安全下载主按钮定位。
/// </summary>
public static class AppDownloadLandingClassifier
{
    private static readonly Regex GameKeywordRegex = new(
        @"(手游|传奇|仙侠|三国|魔域|棋牌|捕鱼|回合制|放置挂机|开服|礼包码|满v|攻速版|打金|首充|下载游戏|游戏下载|立即试玩|安卓游戏|手机游戏|角色扮演|竞技手游|修仙|挂机版|复古版|折扣手游|手游平台|手游盒子|bt手游|0\.1折|0\.05折|游戏充值|变态版|福利手游|游戏盒|千款游戏)",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex GameUrlRegex = new(
        @"(game|sy\.|shouyou|chuanqi|xianxia|qipai|play\.|appgame|gamedown|52wan|mygm|gmzhe|wan\.|youxi)",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex FinanceKeywordRegex = new(
        @"(借款|贷款|借钱|小额贷|信用贷|分期|年化利率|综合年化|最高可借|测测额度|查看额度|可借额度|极速放款|下款|授信|还款|金融|理财|基金|证券开户|股票开户|保险|信用卡|征信|白条|花呗|现金贷|借条|应急借钱)",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex FinanceUrlRegex = new(
        @"(loan|jiekuan|daikuan|finance|jinrong|credit|fenqi|licai|bank|borrow|cash|edu)",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex DownloadTextRegex = new(
        @"(立即下载|安全下载|官方下载|高速下载|极速下载|免费下载|安卓下载|下载app|下载应用|下载游戏|立即安装|点击下载|去下载|普通下载|本地下载|下载客户端|下载体验|立即试玩)",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex DownloadUrlRegex = new(
        @"(\.apk(\?|$|#)|\.ipa(\?|$|#)|\/download(\/|\?|$)|appdown|downapk|dl\.apk|\/down\/)",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    public static LandingPageInspection Classify(
        string? url,
        string? title,
        string? bodySnippet,
        bool hasDownloadCta,
        bool hasApkLink)
    {
        var safeUrl = url ?? string.Empty;
        var combined = $"{title} {bodySnippet}";
        bool urlLooksDownload = DownloadUrlRegex.IsMatch(safeUrl);
        bool textHasDownload = DownloadTextRegex.IsMatch(combined);
        bool downloadSignal = hasDownloadCta || hasApkLink || urlLooksDownload || textHasDownload;

        bool isGame = GameKeywordRegex.IsMatch(combined) || GameUrlRegex.IsMatch(safeUrl);
        bool isFinance = FinanceKeywordRegex.IsMatch(combined) || FinanceUrlRegex.IsMatch(safeUrl);

        if (isFinance && downloadSignal)
            return new(LandingPageCategory.FinanceAppDownload, hasDownloadCta || textHasDownload, hasApkLink || urlLooksDownload, "命中金融/借贷特征与下载/APP信号");

        if (isGame && downloadSignal)
            return new(LandingPageCategory.GameAppDownload, hasDownloadCta || textHasDownload, hasApkLink || urlLooksDownload, "命中游戏特征与下载/试玩信号");

        if (hasApkLink || urlLooksDownload || (hasDownloadCta && textHasDownload))
            return new(LandingPageCategory.GeneralAppDownload, hasDownloadCta || textHasDownload, hasApkLink || urlLooksDownload, "命中通用APP下载CTA/APK特征");

        return new(LandingPageCategory.GeneralContent, hasDownloadCta, hasApkLink, "普通内容/资讯落地页");
    }

    public static async Task<LandingPageInspection> InspectPageAsync(IPage page, CancellationToken token)
    {
        if (page == null || page.IsClosed)
            return new(LandingPageCategory.GeneralContent, false, false, "页面不可用");
        try
        {
            var probe = await page.EvaluateAsync<PageProbeDto>("""
                () => {
                    const title = document.title || '';
                    const bodyText = (document.body?.innerText || '').replace(/\s+/g, ' ').trim().slice(0, 1400);
                    const downloadTextRe = /(立即下载|安全下载|官方下载|高速下载|极速下载|免费下载|安卓下载|下载app|下载应用|下载游戏|立即安装|点击下载|去下载|普通下载|本地下载|下载客户端|下载体验|立即试玩)/i;
                    const apkRe = /(\.apk(\?|$|#)|\/download(\/|\?|$)|appdown|downapk)/i;
                    let hasDownloadCta = false;
                    let hasApkLink = false;
                    const nodes = document.querySelectorAll('a, button, [role="button"], [class*="download"], [class*="down-btn"], [class*="downbtn"], [class*="bottom-fixed"], [class*="btn"]');
                    const maxScan = Math.min(nodes.length, 180);
                    for (let i = 0; i < maxScan; i++) {
                        const el = nodes[i];
                        const r = el.getBoundingClientRect();
                        if (r.width < 20 || r.height < 16) continue;
                        const s = getComputedStyle(el);
                        if (s.display === 'none' || s.visibility === 'hidden' || Number(s.opacity) <= 0.05) continue;
                        const href = (el.getAttribute('href') || el.getAttribute('data-url') || el.getAttribute('data-href') || el.getAttribute('onclick') || '').toLowerCase();
                        if (el.hasAttribute('download') || apkRe.test(href)) {
                            hasApkLink = true;
                            hasDownloadCta = true;
                        }
                        const imgAlt = Array.from(el.querySelectorAll('img')).map(im => im.getAttribute('alt') || '').join(' ');
                        const txt = ((el.innerText || el.textContent || '') + ' ' + (el.getAttribute('aria-label') || '') + ' ' + imgAlt).replace(/\s+/g, ' ').trim();
                        if (txt.length > 0 && txt.length <= 36 && downloadTextRe.test(txt)) {
                            hasDownloadCta = true;
                        }
                        if (hasDownloadCta && hasApkLink) break;
                    }
                    return { title, bodyText, hasDownloadCta, hasApkLink };
                }
                """).WaitAsync(TimeSpan.FromMilliseconds(2500), token);
            return Classify(page.Url, probe?.Title, probe?.BodyText, probe?.HasDownloadCta == true, probe?.HasApkLink == true);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            throw;
        }
        catch
        {
            return Classify(page.Url, string.Empty, string.Empty, false, false);
        }
    }

    /// <summary>
    /// 在当前视口内查找可见且未被遮挡的主下载 CTA 按钮句柄（调用方负责释放），
    /// 排除危险协议(tel/weixin/intent)、登录/短信验证码提交以及微小协议链接。
    /// </summary>
    public static async Task<IElementHandle?> FindVisibleDownloadCtaAsync(
        IPage page,
        LandingPageCategory category,
        CancellationToken token)
    {
        if (page == null || page.IsClosed) return null;
        try
        {
            var handle = await page.EvaluateHandleAsync("""
                (categoryName) => {
                    const vw = window.innerWidth || document.documentElement.clientWidth || 0;
                    const vh = window.innerHeight || document.documentElement.clientHeight || 0;
                    if (vw <= 0 || vh <= 0) return null;

                    const blockedSchemes = ['javascript:', 'mailto:', 'tel:', 'sms:', 'weixin:', 'wxwork:', 'mqq:', 'qq:', 'alipays:'];
                    const forbiddenTextRe = /(隐私政策|用户协议|权限说明|权限列表|版本信息|备案号|客服电话|投诉|举报|登录|注册|获取验证码|发送验证码|短信验证|同意并提交)/i;
                    const primaryTextRe = /(官方下载|安全下载|立即下载|安卓下载|极速下载|高速下载|免费下载|下载app|下载游戏|立即安装|下载客户端|立即试玩)/i;
                    const secondaryTextRe = /(下载|安装app|去下载|下载体验)/i;
                    const apkRe = /(\.apk(\?|$|#)|\/download(\/|\?|$)|appdown|downapk)/i;

                    const nodes = document.querySelectorAll('a, button, [role="button"], [class*="download"], [class*="down"], [class*="bottom-fixed"], [class*="btn"]');
                    const maxScan = Math.min(nodes.length, 220);
                    let best = null;
                    let bestScore = -1;

                    for (let i = 0; i < maxScan; i++) {
                        const el = nodes[i];
                        if (!el.isConnected || el.disabled || el.closest('[inert]')) continue;
                        const s = getComputedStyle(el);
                        if (s.display === 'none' || s.visibility === 'hidden' || s.pointerEvents === 'none' || Number(s.opacity) <= 0.05) continue;
                        const r = el.getBoundingClientRect();
                        if (r.width < 48 || r.height < 24) continue;
                        if (r.width > vw * 0.98 && r.height > vh * 0.35) continue;
                        if (r.left < 0 || r.right > vw || r.top < 0 || r.bottom > vh) continue;

                        const linkLike = el.closest('a, area');
                        const href = ((linkLike && (linkLike.getAttribute('href') || linkLike.getAttribute('data-url')))
                            || el.getAttribute('href') || el.getAttribute('data-url') || el.getAttribute('onclick') || '').trim().toLowerCase();
                        if (href && blockedSchemes.some(sc => href.startsWith(sc))) continue;

                        const imgAlt = Array.from(el.querySelectorAll('img')).map(im => im.getAttribute('alt') || '').join(' ');
                        const txt = ((el.innerText || el.textContent || '') + ' ' + (el.getAttribute('aria-label') || '') + ' ' + imgAlt).replace(/\s+/g, ' ').trim();
                        if (txt.length > 36) continue;
                        if (forbiddenTextRe.test(txt)) continue;

                        const cls = (typeof el.className === 'string' ? el.className : '').toLowerCase();
                        const hasApk = el.hasAttribute('download') || (linkLike && linkLike.hasAttribute('download')) || apkRe.test(href);
                        const isPrimary = primaryTextRe.test(txt);
                        const isSecondary = !isPrimary && secondaryTextRe.test(txt);
                        const isImageDownloadBar = !txt && (cls.includes('download') || cls.includes('down-btn') || cls.includes('downbtn') || (cls.includes('bottom-fixed') && el.querySelector('img')));
                        if (!hasApk && !isPrimary && !isSecondary && !isImageDownloadBar) continue;

                        // 中心 3 点命中检测确保未被其他弹窗遮挡
                        let hitOk = true;
                        for (const rx of [0.35, 0.5, 0.65]) {
                            const x = r.left + r.width * rx;
                            const y = r.top + r.height * 0.5;
                            const hit = document.elementFromPoint(x, y);
                            if (!hit || !(hit === el || el.contains(hit))) { hitOk = false; break; }
                        }
                        if (!hitOk) continue;

                        let score = 0;
                        if (hasApk) score += 80;
                        if (isPrimary) score += 100;
                        else if (isSecondary) score += 45;
                        if (categoryName === 'GameAppDownload' && /(游戏|试玩|官方|安全|安卓)/.test(txt)) score += 25;
                        if (categoryName === 'FinanceAppDownload' && /(app|官方|安全|安卓|下载)/.test(txt)) score += 25;
                        // 偏好宽度合理、醒目的主按钮
                        if (r.width >= vw * 0.35 && r.height >= 36) score += 20;
                        if (r.top >= vh * 0.15 && r.bottom <= vh * 0.96) score += 15;

                        if (score > bestScore) {
                            bestScore = score;
                            best = el;
                        }
                    }
                    return best;
                }
                """, category.ToString()).WaitAsync(TimeSpan.FromMilliseconds(2500), token);
            var element = handle.AsElement();
            if (element == null)
            {
                await handle.DisposeAsync();
                return null;
            }
            return element;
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

    private sealed class PageProbeDto
    {
        public string? Title { get; set; }
        public string? BodyText { get; set; }
        public bool HasDownloadCta { get; set; }
        public bool HasApkLink { get; set; }
    }
}
