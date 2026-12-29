using System.Collections.Concurrent;
using QTP.Common;
using QTP.Common.Models;

namespace MainClient.Browser;

internal sealed record KernelTotals(int Succeeded = 0, int Failed = 0, int Canceled = 0, int Timeouts = 0, int Pvs = 0)
{
    public int Total => Succeeded + Failed + Canceled;
    public string SuccessRate => Succeeded + Failed == 0 ? "—" : $"{(double)Succeeded / (Succeeded + Failed):P1}";
}

internal sealed class KernelStatistics
{
    private readonly ConcurrentDictionary<string, KernelTotals> _versions = new();
    private int _skipped;
    public int Skipped => Volatile.Read(ref _skipped);
    public void Skip() => Interlocked.Increment(ref _skipped);
    public KernelTotals Get(string version) => _versions.GetValueOrDefault(version) ?? new();

    public void Record(string version, WorkerExecutionResult result)
    {
        KernelTotals Add(KernelTotals t) => new(
            t.Succeeded + (result.Status == WorkerExecutionStatus.Succeeded ? 1 : 0),
            t.Failed + (result.Status == WorkerExecutionStatus.Failed ? 1 : 0),
            t.Canceled + (result.Status == WorkerExecutionStatus.Canceled ? 1 : 0),
            t.Timeouts + (result.BrowserStopKind is BrowserStopKind.OperationTimedOut or BrowserStopKind.LifetimeExpired ? 1 : 0),
            t.Pvs + result.CompletedPvs);
        _versions.AddOrUpdate(version, _ => Add(new()), (_, t) => Add(t));
    }
}
