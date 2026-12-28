namespace TaskWorker.Models;

/// <summary>单轮页面状态。跨轮命中、统计、浏览器与触屏会话仍归 WorkerRunContext。</summary>
public sealed class VisitContext
{
    private int _completed;
    internal bool TryComplete() => Interlocked.Exchange(ref _completed, 1) == 0;
    public bool CurrentVisitReady { get; set; }
    public bool EntryAdObserved { get; set; }
    public int PageAdsCount { get; set; }
    public bool PageTriggerClick { get; set; }
    public bool JumpClick { get; set; }
    public int PagesCount { get; set; }
    public string CurrentPageUrl { get; set; } = "";
}
