using Microsoft.Playwright;
using System.Text;
using HumanTouchP3.Input;
using System.Runtime.CompilerServices;

namespace TaskWorker;

public static class WorkerTouch
{
    public static bool AllowDirectScrollFallback { get; set; }
    private sealed record Binding(ICDPSession Session, HumanTouchOperator Human, CancellationToken Token);
    private static readonly ConditionalWeakTable<IPage, Binding> Bindings = new();
    public static void Bind(IPage page, ICDPSession session, CancellationToken token, HumanTouchOperator? human = null)
    {
        lock (Bindings)
        {
            Bindings.Remove(page);
            Bindings.Add(page, new(session, human ?? new(), token));
        }
    }
    private static Binding Get(IPage page, ICDPSession? session = null)
    {
        if (!Bindings.TryGetValue(page, out var b) || (session != null && !ReferenceEquals(b.Session, session)))
            throw new InvalidOperationException("The page has no matching touch session.");
        return b;
    }
    public static Task<bool> TapAsync(IPage page, ICDPSession session, ILocator target, int dir = 0,
        int timeout = 5000, Action<string>? action = null)
    {
        var b = Get(page, session);
        return TryTapAsync(page, b, () => b.Human.Engine.TapAsync(page, session, target, dir, timeout,
            action ?? b.Human.Options.Log, b.Token), b.Token, action);
    }
    public static Task<bool> TapAsync(IPage page, ICDPSession session, IElementHandle target, int dir = 0,
        int timeout = 5000, Action<string>? action = null)
    {
        var b = Get(page, session);
        return TryTapAsync(page, b, () => b.Human.Engine.TapAsync(page, session, target, dir, timeout,
            action ?? b.Human.Options.Log, b.Token), b.Token, action);
    }
    public static async Task<bool> TapAsync(IPage page, ILocator target, CancellationToken token = default)
    {
        var b = Get(page);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(token, b.Token);
        return await TryTapAsync(page, b, () => b.Human.Engine.TapAsync(page, b.Session, target,
            cancellationToken: linked.Token), linked.Token);
    }

    private static async Task<bool> TryTapAsync(IPage page, Binding binding, Func<Task<bool>> tap,
        CancellationToken token, Action<string>? log = null)
    {
        token.ThrowIfCancellationRequested();
        try { return await tap(); }
        catch (OperationCanceledException) when (!token.IsCancellationRequested &&
            !binding.Token.IsCancellationRequested && !page.IsClosed && !CdpTouchRuntime.IsInvalid(binding.Session))
        {
            (log ?? binding.Human.Options.Log)?.Invoke("Tap skipped: local deadline exceeded; task remains active");
            return false;
        }
        catch (TimeoutException ex) when (!token.IsCancellationRequested &&
            !binding.Token.IsCancellationRequested && !page.IsClosed)
        {
            (log ?? binding.Human.Options.Log)?.Invoke($"Tap skipped: {ex.Message}");
            return false;
        }
        catch (PlaywrightException ex) when (!token.IsCancellationRequested &&
            !binding.Token.IsCancellationRequested && !page.IsClosed &&
            (ex.Message.Contains("Timeout", StringComparison.OrdinalIgnoreCase) ||
             ex.Message.Contains("not attached", StringComparison.OrdinalIgnoreCase)))
        {
            (log ?? binding.Human.Options.Log)?.Invoke($"Tap skipped: {ex.Message}");
            return false;
        }
    }

    public static Task<bool> FindItemAndClickAsync(IPage page, ICDPSession session, string selector, int dir = 0,
        int timeout = 5000, Action<string>? action = null)
        => TapAsync(page, session, page.Locator(selector).First, dir, timeout, action);

    public static async Task ReplaceTextAsync(IPage page, ILocator target, string text, CancellationToken token)
    {
        var b = Get(page);
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token, b.Token);
        int budgetMs = Math.Clamp(15000 + text.Length * 220, 15000, 60000);
        deadline.CancelAfter(budgetMs);
        var ct = deadline.Token;

        // 1. 聚焦前若尚未激活，先通过真实移动端触摸轻点输入框（产生完整 touchstart/touchend/pointer/focus 链路）
        bool alreadyFocused = false;
        try
        {
            alreadyFocused = await target.EvaluateAsync<bool>(
                "el => el === el.ownerDocument.activeElement",
                new LocatorEvaluateOptions { Timeout = 1500 }).WaitAsync(ct);
        }
        catch { }

        if (!alreadyFocused)
        {
            bool tapped = false;
            try
            {
                tapped = await b.Human.Engine.TapAsync(page, b.Session, target, timeout: 3000,
                    log: b.Human.Options.Log, cancellationToken: ct);
            }
            catch (OperationCanceledException) { throw; }
            catch { }

            if (tapped)
            {
                await Task.Delay(Random.Shared.Next(120, 260), ct);
            }
        }

        using var input = await HumanInputCoordinator.AcquireAsync(b.Human.Session, ct);
        if (!b.Human.Engine.IsCurrentBinding(page, b.Session)) throw new InvalidOperationException("Active page changed before keyboard input.");
        using var lease = await CdpTouchRuntime.AcquireAsync(b.Session, ct);
        if (!b.Human.Engine.IsCurrentBinding(page, b.Session)) throw new InvalidOperationException("Active binding changed before keyboard input.");

        // 兜底确保输入框处于聚焦态，并将光标移到末尾（避免 FillAsync 触发桌面 Control+A 全选特征）
        await target.FocusAsync(new() { Timeout = 2000 }).WaitAsync(ct);
        int existingLen = await target.EvaluateAsync<int>(
            """
            el => {
                if (typeof el.value === 'string') {
                    try { el.setSelectionRange(el.value.length, el.value.length); } catch {}
                    return Array.from(el.value).length;
                }
                return Array.from(el.textContent || '').length;
            }
            """, new LocatorEvaluateOptions { Timeout = 2000 }).WaitAsync(ct);

        // 移动端虚拟键盘逐个 Backspace 删除（code 为空字符串，贴合真机 Android IME）
        for (int i = 0; i < existingLen; i++)
        {
            ct.ThrowIfCancellationRequested();
            if (!b.Human.Engine.IsCurrentBinding(page, b.Session)) throw new InvalidOperationException("Active binding changed during backspace.");
            await DispatchMobileKeyAsync(b.Session, "rawKeyDown", "Backspace", "", 8, ct);
            await DispatchMobileKeyAsync(b.Session, "keyUp", "Backspace", "", 8, ct);
            await Task.Delay(Random.Shared.Next(20, 48), ct);
        }

        // 移动端软键盘 IME 拟人节律输入
        await TypeMobileImeTextCoreAsync(page, b.Session, b.Human, text, ct);

        var actual = await target.EvaluateAsync<string>(
            "el => typeof el.value === 'string' ? el.value : (el.textContent || '')",
            new LocatorEvaluateOptions { Timeout = 2000 }).WaitAsync(ct);
        if (!string.Equals(actual, text, StringComparison.Ordinal))
            throw new InvalidOperationException("Input value differs from the requested text.");
        b.Human.Options.Log?.Invoke($"Input verified (mobile IME): {text.Length} characters");
    }

    public static async Task TypeMobileImeTextAsync(IPage page, ICDPSession session, HumanTouchOperator human,
        string text, CancellationToken ct)
    {
        using var input = await HumanInputCoordinator.AcquireAsync(human.Session, ct);
        if (!human.Engine.IsCurrentBinding(page, session)) throw new InvalidOperationException("Active page changed before mobile IME input.");
        using var lease = await CdpTouchRuntime.AcquireAsync(session, ct);
        if (!human.Engine.IsCurrentBinding(page, session)) throw new InvalidOperationException("Active binding changed before mobile IME input.");
        await TypeMobileImeTextCoreAsync(page, session, human, text, ct);
    }

    public static async Task PressMobileEnterAsync(IPage page, ICDPSession session, HumanTouchOperator human,
        CancellationToken ct)
    {
        using var input = await HumanInputCoordinator.AcquireAsync(human.Session, ct);
        if (!human.Engine.IsCurrentBinding(page, session)) throw new InvalidOperationException("Active page changed before mobile Enter.");
        using var lease = await CdpTouchRuntime.AcquireAsync(session, ct);
        if (!human.Engine.IsCurrentBinding(page, session)) throw new InvalidOperationException("Active binding changed before mobile Enter.");
        await DispatchMobileKeyAsync(session, "rawKeyDown", "Enter", "", 13, ct);
        await Task.Delay(Random.Shared.Next(28, 65), ct);
        await DispatchMobileKeyAsync(session, "keyUp", "Enter", "", 13, ct);
    }

    private static async Task TypeMobileImeTextCoreAsync(IPage page, ICDPSession session, HumanTouchOperator human,
        string text, CancellationToken ct)
    {
        var runes = text.EnumerateRunes().ToArray();
        int idx = 0;
        int nextPauseAt = Random.Shared.Next(3, 7);
        while (idx < runes.Length)
        {
            ct.ThrowIfCancellationRequested();
            if (!human.Engine.IsCurrentBinding(page, session))
                throw new InvalidOperationException("Active binding changed during keyboard input.");

            // 中文等 CJK 连续字符偶发按 2 字词组上屏，贴合手机拼音候选词点击提交特征
            int chunkLen = 1;
            if (idx + 1 < runes.Length && IsCjkRune(runes[idx]) && IsCjkRune(runes[idx + 1]) &&
                Random.Shared.NextDouble() < 0.35)
            {
                chunkLen = 2;
            }

            var chunk = chunkLen == 1
                ? runes[idx].ToString()
                : string.Concat(runes[idx].ToString(), runes[idx + 1].ToString());

            await DispatchMobileKeyAsync(session, "rawKeyDown", "Unidentified", "", 229, ct);
            await session.SendAsync("Input.insertText", new Dictionary<string, object> { ["text"] = chunk })
                .WaitAsync(TimeSpan.FromSeconds(2), ct);
            await DispatchMobileKeyAsync(session, "keyUp", "Unidentified", "", 229, ct);

            idx += chunkLen;
            if (idx >= runes.Length) break;

            int delayMs;
            if (idx >= nextPauseAt)
            {
                delayMs = Random.Shared.Next(110, 230);
                nextPauseAt = idx + Random.Shared.Next(3, 7);
            }
            else if (chunkLen > 1)
            {
                delayMs = Random.Shared.Next(75, 165);
            }
            else
            {
                delayMs = Random.Shared.Next(35, 105);
            }
            await Task.Delay(delayMs, ct);
        }
    }

    private static bool IsCjkRune(Rune r) =>
        (r.Value >= 0x4E00 && r.Value <= 0x9FFF) ||
        (r.Value >= 0x3400 && r.Value <= 0x4DBF);

    private static Task DispatchMobileKeyAsync(ICDPSession session, string type, string key, string code, int keyCode, CancellationToken ct)
    {
        return session.SendAsync("Input.dispatchKeyEvent", new Dictionary<string, object>
        {
            ["type"] = type,
            ["key"] = key,
            ["code"] = code,
            ["windowsVirtualKeyCode"] = keyCode,
            ["nativeVirtualKeyCode"] = keyCode,
        }).WaitAsync(TimeSpan.FromSeconds(2), ct);
    }

    public static async Task<bool> ScrollFallbackAsync(IPage page, ILocator target, CancellationToken token)
    {
        var b = Get(page);
        if (!AllowDirectScrollFallback) { b.Human.Options.Log?.Invoke("Direct scroll fallback disabled"); return false; }
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token, b.Token);
        deadline.CancelAfter(5000);
        using var input = await HumanInputCoordinator.AcquireAsync(b.Human.Session, deadline.Token);
        if (!b.Human.Engine.IsCurrentBinding(page, b.Session)) return false;
        using var lease = await CdpTouchRuntime.AcquireAsync(b.Session, deadline.Token);
        await target.ScrollIntoViewIfNeededAsync(new() { Timeout = 2000 });
        var previous = await target.BoundingBoxAsync(new() { Timeout = 1000 }).WaitAsync(deadline.Token);
        for (int i = 0, stable = 0; i < 15; i++)
        {
            await Task.Delay(80, deadline.Token);
            var current = await target.BoundingBoxAsync(new() { Timeout = 1000 }).WaitAsync(deadline.Token);
            if (current == null || previous == null) return false;
            stable = Math.Abs(current.X - previous.X) < .5 && Math.Abs(current.Y - previous.Y) < .5 ? stable + 1 : 0;
            previous = current;
            if (stable >= 3) { b.Human.Options.Log?.Invoke("Direct scroll fallback: layout stable"); return true; }
        }
        return false;
    }
}
