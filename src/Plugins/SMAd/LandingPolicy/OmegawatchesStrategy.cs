using Microsoft.Playwright;
using QTP.Common;
using QTP.Plugins;
using SMAd.Models;

namespace SMAd.LandingPolicy
{
    public sealed class OmegawatchesStrategy : ILandingPageStrategy
    {
        private readonly SMAdTask _owner;

        public OmegawatchesStrategy(SMAdTask owner)
        {
            _owner = owner;
        }

 
        private static bool IsOmegaUrl(string url)
        {
            return Uri.TryCreate(url, UriKind.Absolute, out var uri)
                && (
                    uri.Host.Equals("www.omegawatches.cn",
                        StringComparison.OrdinalIgnoreCase)
                    ||
                    uri.Host.Equals("omegawatches.cn",
                        StringComparison.OrdinalIgnoreCase)
                );
        }

        public bool CanHandle(string url) => IsOmegaUrl(url);
        public static async Task MonitorCookieAsync(
            IPage page,
            CancellationToken token)
        {
            var omegaButton = page
                .Locator("omega-cookies [data-slot='dialog-footer']")
                .GetByRole(AriaRole.Button, new()
                {
                    Name = "全部同意",
                    Exact = true
                });

            var klaroButton = page
                .Locator("#klaro-cookie-notice")
                .GetByRole(AriaRole.Button, new()
                {
                    Name = "全部同意",
                    Exact = true
                });

            var button = omegaButton
                .Or(klaroButton)
                .Filter(new() { Visible = true })
                .First;

            try
            {
                while (!token.IsCancellationRequested && !page.IsClosed)
                {
                    // 域名发生变化，直接结束监听任务
                    if (!IsOmegaUrl(page.Url))
                        return;

                    try
                    {
                        if (await button.IsVisibleAsync())
                        {
                            token.ThrowIfCancellationRequested();

                            // 防止检测按钮期间发生页面跳转
                            if (page.IsClosed || !IsOmegaUrl(page.Url))
                                return;

                            await button.ClickAsync(new()
                            {
                                Timeout = 2000
                            });

                            Console.WriteLine($"Cookie 已处理: {page.Url}");
                        }
                    }
                    catch (System.TimeoutException)
                    {
                        // 页面跳转或节点消失，继续检测
                    }
                    catch (PlaywrightException ex)
                    {
                        if (page.IsClosed ||
                            page.Context.Browser?.IsConnected == false ||
                            !IsOmegaUrl(page.Url))
                        {
                            return;
                        }

                        Console.WriteLine($"Cookie 监视异常: {ex.Message}");
                    }

                    await Task.Delay(1000, token);
                }
            }
            catch (OperationCanceledException)
                when (token.IsCancellationRequested)
            {
                // 正常取消
            }
            catch (Exception ex)
            {
                Console.WriteLine($"Cookie 监视任务结束: {ex.Message}");
            }
        }


        public async Task<FlowControl> HandleAsync(
            WorkerRunContext ctx,
            CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            if (ctx.Page == null || ctx.Page.IsClosed || !CanHandle(ctx.Page.Url)) return FlowControl.Continue;
 
            await Task.Delay(
                CommonHelper.RandomRange(3000, 5000),
                token);

            // 启动异步监听，不阻塞主流程
            _ = MonitorCookieAsync(ctx.Page!, token);



            return FlowControl.Continue;
        }
    }
}
