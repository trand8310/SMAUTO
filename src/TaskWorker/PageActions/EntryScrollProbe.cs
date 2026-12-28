using Microsoft.Playwright;

namespace TaskWorker.PageActions;

/// <summary>Conservative read-only check: uncertainty must retain normal browsing.</summary>
public static class EntryScrollProbe
{
    public static async Task<bool?> HasScrollSpaceAsync(IPage page, CancellationToken token)
    {
        try
        {
            return await page.EvaluateAsync<bool?>(@"() => {
                const root = document.scrollingElement;
                if (!root || !document.body || document.querySelector('iframe,frame')) return null;
                // 仅统计有意义的纵向可滚动空间（>24px），避免仅因横向标签条或几像素边距而对首屏短页发起无效竖向滑动
                if (root.scrollHeight > root.clientHeight + 24) return true;
                for (const el of document.querySelectorAll('body *')) {
                    if (el === root) continue;
                    const s = getComputedStyle(el), r = el.getBoundingClientRect();
                    if (s.display === 'none' || s.visibility !== 'visible' || Number(s.opacity) === 0 || r.width <= 0 || r.height <= 0) continue;
                    if (/(auto|scroll)/.test(s.overflowY) && el.scrollHeight > el.clientHeight + 24) return true;
                }
                return false;
            }").WaitAsync(TimeSpan.FromSeconds(2), token);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
        catch (OperationCanceledException) { return null; }
        catch (TimeoutException) { return null; }
        catch (PlaywrightException) { return null; }
    }
}
