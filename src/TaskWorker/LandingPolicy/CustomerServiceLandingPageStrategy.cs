using Microsoft.Playwright;
using QTP.Common;
using TaskWorker.Models;

namespace TaskWorker.LandingPolicy;

/// <summary>
/// 在线客服 / 咨询对话落地页策略：覆盖百度商桥/爱番番、53KF、快商通、商务通、易聊、乐语、美洽、
/// 智齿、七陌、Udesk 等独立客服域名以及未知域名上的嵌入式在线客服页。
/// 进入后先自然停顿阅读欢迎语，不空滑单屏聊天框，优先点选安全快捷问题或用真实触屏输入一句自然咨询。
/// </summary>
public sealed class CustomerServiceLandingPageStrategy : ILandingPageStrategy
{
    private static readonly string[] ExactHosts =
    [
        "ada.baidu.com",
        "affim.baidu.com",
        "p.qiao.baidu.com",
        "qiao.baidu.com",
        "chat.53kf.com",
        "tb.53kf.com"
    ];

    private static readonly string[] HostSuffixes =
    [
        ".53kf.com",
        ".kuaishang.cn",
        ".kuaishang.com",
        ".zoosnet.net",
        ".easyliao.com",
        ".looyu.com",
        ".looyuoms.com",
        ".bjmantis.net",
        ".sobot.com",
        ".meiqia.com",
        ".7moor.com",
        ".udesk.cn",
        ".kf5.com",
        ".qiyukf.com"
    ];

    private const string QuickReplySelector =
        ".quick-reply, .quick-item, .faq-item, .hot-question, .robot-question, [class*='quick-reply'] button, [class*='quick-reply'] a, [class*='quick'] [class*='item'], [class*='faq'] [class*='item'], [class*='question-item'], [class*='msg-btn'], [class*='hot-word'], [class*='suggest-item']";

    private const string SendButtonSelector =
        "button:has-text('发送'), a:has-text('发送'), [role='button']:has-text('发送'), .send-btn, .btn-send, [class*='send-btn'], [class*='sendBtn'], [class*='chat-send']";

    public bool CanHandle(string url) => IsKnownCustomerServiceUrl(url);

    public static bool IsKnownCustomerServiceUrl(string? url)
    {
        if (string.IsNullOrWhiteSpace(url) || !Uri.TryCreate(url, UriKind.Absolute, out var uri))
            return false;
        if (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps)
            return false;
        var host = uri.Host.ToLowerInvariant();
        if (ExactHosts.Contains(host, StringComparer.Ordinal))
            return true;
        foreach (var suffix in HostSuffixes)
        {
            if (host.EndsWith(suffix, StringComparison.Ordinal))
                return true;
        }
        return false;
    }

    public Task<FlowControl> HandleAsync(WorkerRunContext ctx, CancellationToken token)
        => HandleChatInteractionAsync(ctx, "客服咨询页", token);

    internal static async Task<FlowControl> HandleChatInteractionAsync(
        WorkerRunContext ctx,
        string label,
        CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var page = ctx.Page;
        if (page == null || page.IsClosed) return FlowControl.Continue;
        var initialUrl = page.Url;
        var binding = ctx.ActivePage;
        if (binding == null || !ReferenceEquals(binding.Page, page)) return FlowControl.Continue;

        // 客服页首屏通常为欢迎消息气泡：先静止阅读 1.8~3.2s，避免对固定聊天窗发起无效滑动
        var greetingPause = TimeSpan.FromMilliseconds(Random.Shared.Next(1800, 3201));
        ctx.Operator.Log($"{label}: 自然停顿阅读客服欢迎消息 ({greetingPause.TotalMilliseconds:0}ms)");
        await Task.Delay(greetingPause, token);
        ctx.human.Session.RecordObserve(greetingPause);

        if (page.IsClosed || !ReferenceEquals(ctx.ActivePage, binding) || page.Url != initialUrl)
            return ctx.TriggerDownloadSign > 0 ? FlowControl.EndTask : FlowControl.Continue;

        // 关闭可能遮挡聊天框的浮层（如好评/APP下载提示），排除电话/下载按钮
        await LandingPageInteractionHelper.TryDismissOverlayAsync(
            ctx, label, ".close-btn, .modal-close, .popup-close, [class*='close-icon']", token, budgetMs: 2200);

        bool interacted = false;
        // 1) 优先尝试点击可见未遮挡的安全快捷提问项（约 65% 概率）
        if (Random.Shared.Next(100) < 65)
        {
            interacted = await TryTapQuickReplyAsync(ctx, label, token);
            if (ctx.TriggerDownloadSign > 0) return FlowControl.EndTask;
        }

        if (page.IsClosed || !ReferenceEquals(ctx.ActivePage, binding) || page.Url != initialUrl)
            return ctx.TriggerDownloadSign > 0 ? FlowControl.EndTask : FlowControl.Continue;

        // 2) 若未点快捷提问（或 40% 概率追加一条自然短咨询），尝试在聊天输入框发一句常规提问
        bool shouldType = !interacted ? Random.Shared.Next(100) < 75 : Random.Shared.Next(100) < 35;
        if (shouldType)
        {
            await TrySendChatInquiryAsync(ctx, label, token);
            if (ctx.TriggerDownloadSign > 0) return FlowControl.EndTask;
        }

        return FlowControl.Continue;
    }

    private static async Task<bool> TryTapQuickReplyAsync(WorkerRunContext ctx, string label, CancellationToken token)
    {
        var active = ctx.ActivePage;
        if (active == null || active.Page.IsClosed) return false;
        var page = active.Page;
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(token);
        budget.CancelAfter(3500);
        try
        {
            var quickReplies = page.Locator(QuickReplySelector);
            var safeIndices = await ViewportLandingInteraction.GetSafeVisibleCandidateIndicesAsync(
                quickReplies, excludeDownload: true, excludeLoginAndAppWake: true, token: budget.Token);
            if (safeIndices.Length == 0) return false;

            var pickIdx = safeIndices[Random.Shared.Next(safeIndices.Length)];
            var target = quickReplies.Nth(pickIdx);
            var dispatched = await ctx.human.Engine.TapAsync(page, active.Session, target, cancellationToken: budget.Token);
            if (!dispatched) return false;

            ctx.Operator.Log($"{label}: 已真实触屏点击快捷提问项 (候选={safeIndices.Length}, 选中={pickIdx})");
            var readReply = TimeSpan.FromMilliseconds(Random.Shared.Next(2000, 3501));
            await Task.Delay(readReply, token);
            ctx.human.Session.RecordObserve(readReply);
            return true;
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        {
            return false;
        }
        catch (TimeoutException)
        {
            return false;
        }
        catch (PlaywrightException)
        {
            return false;
        }
    }

    private static async Task<bool> TrySendChatInquiryAsync(WorkerRunContext ctx, string label, CancellationToken token)
    {
        var active = ctx.ActivePage;
        if (active == null || active.Page.IsClosed) return false;
        var page = active.Page;
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(token);
        budget.CancelAfter(8000);
        var ct = budget.Token;
        try
        {
            // 查找视口内真实聊天输入框，严格排除手机号、验证码、密码和顶部搜索框
            var inputHandle = await FindSafeChatInputAsync(page, ct);
            if (inputHandle == null) return false;
            try
            {
                var message = ChatTextHelper.GetChatText();
                if (string.IsNullOrWhiteSpace(message)) return false;

                bool tapped = await ctx.human.Engine.TapAsync(page, active.Session, inputHandle, cancellationToken: ct);
                if (!tapped) return false;
                await Task.Delay(CommonHelper.RandomRange(350, 700), ct);

                using (await HumanTouchP3.Input.HumanInputCoordinator.AcquireAsync(ctx.human.Session, ct))
                {
                    await page.Keyboard.InsertTextAsync(message).WaitAsync(TimeSpan.FromSeconds(3), ct);
                }

                ctx.Operator.Log($"{label}: 已输入咨询内容「{message}」");
                await Task.Delay(CommonHelper.RandomRange(600, 1200), ct);

                var sendButtons = page.Locator(SendButtonSelector);
                var sendIndices = await ViewportLandingInteraction.GetSafeVisibleCandidateIndicesAsync(
                    sendButtons, excludeDownload: true, excludeLoginAndAppWake: true, token: ct);
                if (sendIndices.Length > 0)
                {
                    await ctx.human.Engine.TapAsync(page, active.Session, sendButtons.Nth(sendIndices[0]), cancellationToken: ct);
                    ctx.Operator.Log($"{label}: 已真实触屏点击发送按钮");
                }
                else
                {
                    using (await HumanTouchP3.Input.HumanInputCoordinator.AcquireAsync(ctx.human.Session, ct))
                    {
                        await page.Keyboard.PressAsync("Enter").WaitAsync(TimeSpan.FromSeconds(2), ct);
                    }
                    ctx.Operator.Log($"{label}: 未找到显式发送按钮，已按回车发送咨询");
                }

                var waitReply = TimeSpan.FromMilliseconds(Random.Shared.Next(2400, 4201));
                await Task.Delay(waitReply, token);
                ctx.human.Session.RecordObserve(waitReply);
                return true;
            }
            finally
            {
                try { await inputHandle.DisposeAsync(); } catch { }
            }
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        {
            return false;
        }
        catch (TimeoutException)
        {
            return false;
        }
        catch (PlaywrightException)
        {
            return false;
        }
    }

    private static async Task<IElementHandle?> FindSafeChatInputAsync(IPage page, CancellationToken token)
    {
        var handle = await page.EvaluateHandleAsync("""
            () => {
                const vw = window.innerWidth || document.documentElement.clientWidth || 0;
                const vh = window.innerHeight || document.documentElement.clientHeight || 0;
                if (vw <= 0 || vh <= 0) return null;
                const forbiddenRe = /(手机|电话|tel|phone|mobile|验证|captcha|code|sms|密码|password|搜索|search|邮箱|email|姓名|name|身份证)/i;
                const chatHintRe = /(输入|咨询|提问|消息|对话|回复|说点什么|请描述|chat|msg|message|talk|im)/i;
                const candidates = document.querySelectorAll('textarea, input[type="text"], input:not([type]), [contenteditable="true"]');
                let best = null;
                let bestScore = -1;
                for (const el of candidates) {
                    if (!el.isConnected || el.disabled || el.readOnly || el.closest('[inert]')) continue;
                    const s = getComputedStyle(el);
                    if (s.display === 'none' || s.visibility === 'hidden' || Number(s.opacity) <= 0.05) continue;
                    const r = el.getBoundingClientRect();
                    if (r.width < 90 || r.height < 22 || r.top < 0 || r.bottom > vh || r.left < 0 || r.right > vw) continue;
                    const meta = [
                        el.getAttribute('placeholder') || '',
                        el.getAttribute('name') || '',
                        el.getAttribute('id') || '',
                        typeof el.className === 'string' ? el.className : '',
                        el.getAttribute('aria-label') || ''
                    ].join(' ');
                    if (forbiddenRe.test(meta)) continue;
                    // 命中检测确保未被浮层遮挡
                    const hit = document.elementFromPoint(r.left + r.width * 0.5, r.top + r.height * 0.5);
                    if (!hit || !(hit === el || el.contains(hit))) continue;
                    let score = 10;
                    if (r.top >= vh * 0.45) score += 50; // 聊天输入框通常位于下半屏或底部
                    if (el.tagName === 'TEXTAREA' || el.isContentEditable) score += 30;
                    if (chatHintRe.test(meta)) score += 40;
                    if (score > bestScore) { bestScore = score; best = el; }
                }
                return best;
            }
            """).WaitAsync(TimeSpan.FromMilliseconds(2200), token);
        var el = handle.AsElement();
        if (el == null)
        {
            await handle.DisposeAsync();
            return null;
        }
        return el;
    }
}
