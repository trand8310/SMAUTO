using Microsoft.Playwright;

namespace TaskWorker.Diagnostics;

public sealed class FlowFixture
{
    public FlowFixture(int round) { Site = round % 2 == 0 ? "BaiduB2B" : "1688"; FirstPopup = round % 2 == 0; SecondPopup = !FirstPopup; }
    public string Site { get; }
    public bool FirstPopup { get; }
    public bool SecondPopup { get; }
    public string EntryUrl => "https://search.fixture.invalid/entry";
    public string LandingUrl => Site == "BaiduB2B" ? "https://b2b.baidu.com/m/aitf/list" : "https://m.1688.com/list";
    public string DetailUrl => "https://detail.fixture.invalid/item";
    public int EntryHits, LandingHits, DetailHits;
    public async Task RouteAsync(IRoute route)
    {
        var url = route.Request.Url;
        string? html = null;
        if (route.Request.IsNavigationRequest)
        {
            if (url.StartsWith(EntryUrl))
            {
                Interlocked.Increment(ref EntryHits);
                html = $"<div style='height:1100px'>本地完整流程：入口阅读区</div><div ad_dot_url='{LandingUrl}'><a class='c-title' data-url='{LandingUrl}' href='{LandingUrl}' {(FirstPopup ? "target='_blank'" : "")}>本地测试目标，点击进入落地页</a><span>广告（本地夹具）</span></div><div style='height:2400px'>入口尾部阅读区</div>";
            }
            else if (url.StartsWith(LandingUrl))
            {
                Interlocked.Increment(ref LandingHits);
                html = "<header>本地落地页：浏览后随机二跳</header>" + string.Join("", Enumerable.Range(0, 35).Select(i =>
                {
                    var link = $"<a class='product-item-link list-title' href='{DetailUrl}?id={i}' {(SecondPopup ? "target='_blank'" : "")}>测试项目 {i}：点击进入详情</a>";
                    return Site == "BaiduB2B" ? link : $"<div class='offer-item'>{link}</div>";
                }));
            }
            else if (url.StartsWith(DetailUrl))
            {
                Interlocked.Increment(ref DetailHits);
                html = "<header>本地详情页：二跳已完成</header>" + string.Join("", Enumerable.Range(0, 40).Select(i => $"<p style='height:120px'>详情阅读内容 {i}</p>"));
            }
        }
        if (html == null) { await route.FulfillAsync(new() { Status = 204, Body = "" }); return; }
        await route.FulfillAsync(new() { Status = 200, ContentType = "text/html;charset=utf-8", Body = "<meta charset='utf-8'><meta name='viewport' content='width=device-width,initial-scale=1'><style>body{margin:0;padding:12px;font:18px sans-serif}a{display:block;box-sizing:border-box;padding:32px 16px;margin:12px 0;min-height:140px;background:#eef;color:#123;border:1px solid #abc}header{height:56px}span{font-size:14px}</style>" + html });
    }
}
