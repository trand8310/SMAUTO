using System.Text.Json;
using System.Diagnostics;
using Microsoft.Playwright;

namespace TaskWorker.DeviceEmulation;

public static class DevicePageDisplay
{
    public static async Task<JsonElement> ApplyAsync(ICDPSession session, DeviceDisplayProfile display, CancellationToken token)
    {
        // Screen, DPR and viewport are supplied natively by the custom Chromium kernel.
        var window = await session.SendAsync("Browser.getWindowForTarget").WaitAsync(TimeSpan.FromSeconds(5), token);
        int windowId = window!.Value.GetProperty("windowId").GetInt32();
        JsonElement? actual;
        if (display.Mobile)
        {
            // 移动端模式已由定制内核按四栏高度和宿主屏幕 fit-scale 自动计算外框尺寸，
            // 不要调用 Browser.setWindowBounds 强行覆写，否则会挤压顶部状态栏/地址栏并破坏视口联动。
            actual = await session.SendAsync("Browser.getWindowBounds", new Dictionary<string, object> { ["windowId"] = windowId }).WaitAsync(TimeSpan.FromSeconds(5), token);
        }
        else
        {
            await session.SendAsync("Browser.setWindowBounds", new Dictionary<string, object>
            { ["windowId"] = windowId, ["bounds"] = new { windowState = "normal" } }).WaitAsync(TimeSpan.FromSeconds(5), token);
            await session.SendAsync("Browser.setWindowBounds", new Dictionary<string, object>
            { ["windowId"] = windowId, ["bounds"] = new { width = display.WindowWidth, height = display.WindowHeight } }).WaitAsync(TimeSpan.FromSeconds(5), token);
            long started = Stopwatch.GetTimestamp();
            int requestedWidth = display.WindowWidth, requestedHeight = display.WindowHeight, adjustments = 0;
            await Task.Delay(100, token);
            do
            {
                actual = await session.SendAsync("Browser.getWindowBounds", new Dictionary<string, object> { ["windowId"] = windowId }).WaitAsync(TimeSpan.FromSeconds(5), token);
                var bounds = actual!.Value.GetProperty("bounds");
                if (bounds.GetProperty("width").GetInt32() == display.WindowWidth && bounds.GetProperty("height").GetInt32() == display.WindowHeight) break;
                if (Stopwatch.GetElapsedTime(started) >= TimeSpan.FromSeconds(2)) break;
                if (adjustments++ < 3)
                {
                    requestedWidth = Math.Max(1, requestedWidth + display.WindowWidth - bounds.GetProperty("width").GetInt32());
                    requestedHeight = Math.Max(1, requestedHeight + display.WindowHeight - bounds.GetProperty("height").GetInt32());
                    await session.SendAsync("Browser.setWindowBounds", new Dictionary<string, object>
                    { ["windowId"] = windowId, ["bounds"] = new { width = requestedWidth, height = requestedHeight } }).WaitAsync(TimeSpan.FromSeconds(5), token);
                }
                await Task.Delay(100, token);
            } while (true);
        }
        return actual!.Value.Clone();
    }
}
