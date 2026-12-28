namespace TaskWorker.Models;

public enum LandingStatus { NotMatched, Unavailable, Skipped, Completed }

/// <summary>Completed 只表示策略返回。导航结果与后续任务决策分别记录。</summary>
public sealed record LandingPageResult(string? Strategy, FlowControl Flow, LandingStatus Status, ClickResult? LastClick = null);
