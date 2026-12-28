using Microsoft.Playwright;
using QTP.Common;
using QTP;
using TaskWorker.Models;

namespace TaskWorker.LandingPolicy
{
    internal sealed class QianhuPage(AdeHelper _adeHelper, ChineseNameGenerator _nameGenerator)
    {
        internal async Task HandleAsync(WorkerRunContext ctx, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();

            if (!ctx.Page!.Url.StartsWith("https://qianhu.wejianzhan.com/"))
                return;

            try
            {
                var phone = await _adeHelper.GetPhoneNumberAsync();
                if (string.IsNullOrWhiteSpace(phone))
                    return;

                var surname = _nameGenerator.GetDisplayName(phone);

                var inputName = ctx.Page.Locator("input[placeholder='请输入您的称呼']").First;
                if (await inputName.CountAsync() > 0)
                {
                    await ctx.Operator.InputAsync(inputName, surname, token);
                }

                await Task.Delay(CommonHelper.RandomRange(500, 800), token);

                var inputPhone = ctx.Page.Locator("input[placeholder='请输入手机号']").First;
                if (await inputPhone.CountAsync() > 0)
                {
                    await ctx.Operator.InputAsync(inputPhone, phone, token);
                }

                var radio = ctx.Page.Locator(".phone-agrement-container .phone-agrement-radio");
                if (await radio.CountAsync() > 0)
                    await WorkerTouch.TapAsync(ctx.Page, ctx.CdpSession!, radio.First);

                var btnSubmit = ctx.Page.Locator("div:has-text('免费领票')").First;
                if (await btnSubmit.CountAsync() > 0)
                {
                    await WorkerTouch.TapAsync(ctx.Page, ctx.CdpSession!, btnSubmit);
                    await Task.Delay(CommonHelper.RandomRange(3000, 5000), token);
                }
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch { }
        }
    }
}
