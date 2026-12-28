using Microsoft.Playwright;
using System;
using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;

namespace HumanTouchP3.Input;

public enum ScrollVerificationStatus { MovedAndSettled, MovedStillMoving, NoMovement, TargetChanged }

public sealed class ScrollTargetResolver
{
    // 全程不向 window/DOM 写入任何自定义属性或 Symbol，通过 Playwright IElementHandle 保持节点级身份识别。
    private const string FindAtPointScript = @"({x, y, axis}) => {
        const doc = document.scrollingElement || document.documentElement;
        const can = el => {
            const s = getComputedStyle(el);
            const canY = /auto|scroll|overlay/.test(s.overflowY) && el.scrollHeight > el.clientHeight + 2;
            const canX = /auto|scroll|overlay/.test(s.overflowX) && el.scrollWidth > el.clientWidth + 2;
            if (axis === 'vertical') return canY;
            if (axis === 'horizontal') return canX;
            return canY || canX;
        };
        let el = document.elementFromPoint(x, y);
        while (el && el !== doc && !can(el)) el = el.parentElement;
        return el || doc;
    }";

    private const string ReadElementMetricsScript = @"el => {
        if (!el || !el.isConnected) return null;
        const doc = el.ownerDocument?.scrollingElement || el.ownerDocument?.documentElement;
        const isDoc = el === doc;
        return {
            Kind: isDoc ? 'document' : 'element',
            Key: isDoc ? 'document' : 'element',
            ScrollLeft: el.scrollLeft,
            ScrollTop: el.scrollTop,
            ScrollWidth: el.scrollWidth,
            ScrollHeight: el.scrollHeight,
            ClientWidth: el.clientWidth,
            ClientHeight: el.clientHeight
        };
    }";

    private const string ReadDocumentMetricsScript = @"() => {
        const doc = document.scrollingElement || document.documentElement;
        if (!doc || !doc.isConnected) return null;
        return {
            Kind: 'document',
            Key: 'document',
            ScrollLeft: doc.scrollLeft,
            ScrollTop: doc.scrollTop,
            ScrollWidth: doc.scrollWidth,
            ScrollHeight: doc.scrollHeight,
            ClientWidth: doc.clientWidth,
            ClientHeight: doc.clientHeight
        };
    }";

    public Task<ScrollTargetState> GetAtPointAsync(IPage page, double x, double y, CancellationToken token = default)
        => GetAtPointAsync(page, x, y, direction: null, token);

    public async Task<ScrollTargetState> GetAtPointAsync(IPage page, double x, double y, HumanSwipeDirection? direction, CancellationToken token = default)
    {
        var frame = page.MainFrame;
        double localX = x, localY = y;
        // Descend through the frame tree using main viewport bounding boxes, including cross-origin frames.
        while (true)
        {
            Microsoft.Playwright.IFrame? child = null;
            foreach (var candidate in frame.ChildFrames)
            {
                await using var element = await candidate.FrameElementAsync().WaitAsync(token);
                var box = await element.BoundingBoxAsync().WaitAsync(token);
                if (box == null || x < box.X || y < box.Y || x >= box.X + box.Width || y >= box.Y + box.Height) continue;
                var dimensions = await element.EvaluateAsync<double[]>("el => [el.clientWidth,el.clientHeight,el.offsetWidth,el.offsetHeight,el.clientLeft,el.clientTop]").WaitAsync(token);
                localX = (x - box.X) * dimensions[2] / box.Width - dimensions[4];
                localY = (y - box.Y) * dimensions[3] / box.Height - dimensions[5];
                if (localX < 0 || localY < 0 || localX >= dimensions[0] || localY >= dimensions[1]) continue;
                child = candidate; break;
            }
            if (child == null) break;
            frame = child;
        }

        string? axis = direction switch
        {
            HumanSwipeDirection.Up or HumanSwipeDirection.Down => "vertical",
            HumanSwipeDirection.Left or HumanSwipeDirection.Right => "horizontal",
            _ => null
        };
        var jsHandle = await frame.EvaluateHandleAsync(FindAtPointScript, new { x = localX, y = localY, axis })
            .WaitAsync(TimeSpan.FromSeconds(2), token);
        var elHandle = jsHandle.AsElement();
        if (elHandle == null)
        {
            await jsHandle.DisposeAsync();
            return await GetDocumentOnFrameAsync(frame, token);
        }

        try
        {
            var state = await elHandle.EvaluateAsync<ScrollTargetState?>(ReadElementMetricsScript)
                .WaitAsync(TimeSpan.FromSeconds(2), token)
                ?? throw new InvalidOperationException("Scroll target disappeared.");
            state.OwnerFrame = frame;
            if (state.Kind == "document")
            {
                await elHandle.DisposeAsync();
            }
            else
            {
                state.ElementHandle = elHandle;
            }
            return state;
        }
        catch
        {
            try { await elHandle.DisposeAsync(); } catch { }
            throw;
        }
    }

    public Task<ScrollTargetState> GetDocumentAsync(IPage page, CancellationToken token = default)
        => GetDocumentOnFrameAsync(page.MainFrame, token);

    private static async Task<ScrollTargetState> GetDocumentOnFrameAsync(IFrame frame, CancellationToken token)
    {
        var state = await frame.EvaluateAsync<ScrollTargetState?>(ReadDocumentMetricsScript)
            .WaitAsync(TimeSpan.FromSeconds(2), token)
            ?? throw new InvalidOperationException("Scroll target disappeared.");
        state.OwnerFrame = frame;
        return state;
    }

    public async Task<ScrollTargetState?> TryReadCurrentAsync(IPage page, ScrollTargetState target, CancellationToken token = default)
    {
        if (target.ElementHandle != null)
        {
            var state = await target.ElementHandle.EvaluateAsync<ScrollTargetState?>(ReadElementMetricsScript)
                .WaitAsync(TimeSpan.FromSeconds(2), token);
            if (state != null) state.OwnerFrame = target.OwnerFrame ?? page.MainFrame;
            return state;
        }
        return await GetDocumentOnFrameAsync(target.OwnerFrame ?? page.MainFrame, token);
    }

    public async Task<ScrollTargetState> ReadCurrentAsync(IPage page, ScrollTargetState target, CancellationToken token = default)
        => await TryReadCurrentAsync(page, target, token) ?? throw new InvalidOperationException("Scroll target disappeared.");

    public async Task<bool> MatchesElementAsync(ScrollTargetState state, IElementHandle expected, CancellationToken token = default)
    {
        if (state.ElementHandle == null || expected == null) return false;
        try
        {
            return await state.ElementHandle.EvaluateAsync<bool>("(a, b) => a === b", expected)
                .WaitAsync(TimeSpan.FromSeconds(2), token);
        }
        catch
        {
            return false;
        }
    }

    public bool CanScroll(ScrollTargetState state, HumanSwipeDirection direction) => direction switch
    {
        HumanSwipeDirection.Up => state.CanScrollVertically && !state.IsNearBottom,
        HumanSwipeDirection.Down => state.CanScrollVertically && !state.IsNearTop,
        HumanSwipeDirection.Left => state.CanScrollHorizontally && !state.IsNearRight,
        HumanSwipeDirection.Right => state.CanScrollHorizontally && !state.IsNearLeft,
        _ => false
    };

    public async Task<bool> DidScrollAsync(IPage page, ScrollTargetState before, ScrollTargetState documentBefore,
        double x, double y, HumanSwipeDirection direction, double minDelta, CancellationToken token = default)
        => await VerifyScrollAsync(page, before, direction, minDelta, token) == ScrollVerificationStatus.MovedAndSettled;

    public async Task<ScrollVerificationStatus> VerifyScrollAsync(IPage page, ScrollTargetState before,
        HumanSwipeDirection direction, double minDelta, CancellationToken token = default)
    {
        var clock = Stopwatch.StartNew();
        var previous = before;
        int stable = 0;
        while(clock.ElapsedMilliseconds < 2500)
        {
            await Task.Delay(80, token);
            var current = await TryReadCurrentAsync(page, before, token);
            if (current == null || current.Kind != before.Kind || current.Key != before.Key) return ScrollVerificationStatus.TargetChanged;
            stable = Math.Abs(current.ScrollLeft-previous.ScrollLeft)<.5 &&
                Math.Abs(current.ScrollTop-previous.ScrollTop)<.5 ? stable+1 : 0;
            previous=current;
            if(stable>=3)
            {
                var delta=direction is HumanSwipeDirection.Left or HumanSwipeDirection.Right ?
                    current.ScrollLeft-before.ScrollLeft : current.ScrollTop-before.ScrollTop;
                bool moved = direction is HumanSwipeDirection.Up or HumanSwipeDirection.Left ? delta>=minDelta : delta<=-minDelta;
                return moved ? ScrollVerificationStatus.MovedAndSettled : ScrollVerificationStatus.NoMovement;
            }
        }
        var finalDelta = direction is HumanSwipeDirection.Left or HumanSwipeDirection.Right ?
            previous.ScrollLeft-before.ScrollLeft : previous.ScrollTop-before.ScrollTop;
        bool observed = direction is HumanSwipeDirection.Up or HumanSwipeDirection.Left ? finalDelta>=minDelta : finalDelta<=-minDelta;
        return observed ? ScrollVerificationStatus.MovedStillMoving : ScrollVerificationStatus.NoMovement;
    }

    public async Task<ElementRect?> GetElementRectAsync(ILocator locator)
    {
        var b=await locator.BoundingBoxAsync(new() { Timeout=2000 }).WaitAsync(TimeSpan.FromSeconds(3));
        return b==null ? null : new() { X=b.X, Y=b.Y, Width=b.Width, Height=b.Height };
    }
    public async Task<ElementRect?> GetElementRectAsync(IElementHandle element)
    {
        var b=await element.BoundingBoxAsync().WaitAsync(TimeSpan.FromSeconds(3));
        return b==null ? null : new() { X=b.X, Y=b.Y, Width=b.Width, Height=b.Height };
    }
}
