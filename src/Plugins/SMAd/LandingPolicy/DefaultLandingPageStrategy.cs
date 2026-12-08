using PlaywrightHumanInput;
using QTP.Common;
using QTP.Plugins;
using SMAd.Models;
using System;

namespace SMAd.LandingPolicy
{
    /// <summary>
    /// 默认的落地页处理策略
    /// </summary>
    public sealed class DefaultLandingPageStrategy : ILandingPageStrategy
    {
        private readonly SMAdTask _owner;

        public DefaultLandingPageStrategy(SMAdTask owner)
        {
            _owner = owner;
        }

        public bool CanHandle(string url) => true;

        public async Task<FlowControl> HandleAsync(WorkerRunContext ctx, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            await Task.Delay(CommonHelper.RandomRange(3000, 5000), token);

            var goods = ctx.Page!.Locator(".cms_draggable_href_component_Body a,.hover-goods-info");
            var count = await goods.CountAsync();
            if (count > 0)
            {
                var startIndex = Random.Shared.Next(count);
                for (var offset = 0; offset < count; offset++)
                {
                    var index = (startIndex + offset) % count;
                    var item = goods.Nth(index);
                    // 寻找第一个满足条件的节点
                    if (!await CDPHelper.WaitForAsync(item, 5000))
                        continue;

                    await ctx.human!.MoveToElementAsync(
                        ctx.Page!,
                        ctx.CdpSession!,
                        item,
                        maxSwipes: 10,
                        cancellationToken: token);

                    await item.ScrollIntoViewIfNeededAsync();
                    // 只执行一次触发动作
                    var resultClicked = await _owner.ClickAndDetectNavigationAsync(ctx, item, token);
                    if (resultClicked.Navigated)
                    {
                        // 已发生导航
                        break;
                    }
                }
            }

            return FlowControl.Continue;
        }
    }

}
