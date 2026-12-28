using TaskWorker.Models;
using TaskWorker.Diagnostics;

namespace TaskWorker.LandingPolicy
{
    public sealed class LandingPageStrategyDispatcher
    {
        private readonly List<ILandingPageStrategy> _strategies;

        public LandingPageStrategyDispatcher(IEnumerable<ILandingPageStrategy> strategies)
        {
            _strategies = strategies.ToList();
        }

        internal static LandingPageStrategyDispatcher CreateDefault(AliRecommendations recommendations) => new(
        [
            new ReadOnlyBoundaryLandingPageStrategy(),
            new AabcxLandingPageStrategy(),
            new HuaweiDeveloperLandingPageStrategy(),
            new UMobLandingPageStrategy(),
            new AiSiteLandingPageStrategy(),
            new AiStudyLandingPageStrategy(),
            new AliLandingPageStrategy(recommendations),
            new BaiduB2BLandingPageStrategy(),
            new BaiduSJHLandingPageStrategy(),
            new TaobaoLandingPageStrategy(),
            new JdLandingPageStrategy(),
            new CustomerServiceLandingPageStrategy(),
            new DefaultLandingPageStrategy()
        ]);

        public ILandingPageStrategy? Resolve(string url) => _strategies.FirstOrDefault(s => s.CanHandle(url));

        public async Task<FlowControl> DispatchAsync(WorkerRunContext ctx, CancellationToken token)
        {
            return (await DispatchWithResultAsync(ctx, token)).Flow;
        }

        public async Task<LandingPageResult> DispatchWithResultAsync(WorkerRunContext ctx, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            ctx.Config.LinkedCts.Token.ThrowIfCancellationRequested();
            if (ctx.Page is not { IsClosed: false } page)
                return new(null, FlowControl.Continue, LandingStatus.Unavailable);

            // 风控/验证页只做只读识别与诊断，不进入任何站点动作；有风险 SDK/脚本的落地页同样记录浏览器环境快照。
            var risk = await RiskChallengeDetector.InspectAsync(page, token);
            if (risk is { IsChallenge: true })
            {
                RiskDiagnosticRecorder.Record(ctx, risk, "landing");
                var env = risk.BrowserEnv;
                ctx.Operator.Log($"落地页风控拦截: kind={risk.Kind}, 证据={string.Join("|", risk.Evidence)}, 风险SDK={string.Join(",", risk.RiskSdks)}, webdriver={env["webdriver"]}, 跳过全部页面动作");
                return new LandingPageResult("RiskChallengeGate", FlowControl.Continue, LandingStatus.Skipped, null);
            }
            if (risk != null && (risk.RiskSdks.Count > 0 || risk.RiskScripts.Count > 0))
                RiskDiagnosticRecorder.Record(ctx, risk, "landing");

            var strategy = Resolve(page.Url);
            if (strategy == null) return new(null, FlowControl.Continue, LandingStatus.NotMatched);

            var name = strategy.GetType().Name;
            var flow = FlowControl.Continue;
            var previous = ctx.Operator.LastClick;
            var completed = await ctx.Operator.OptionalAsync(name,
                async () => flow = await strategy.HandleAsync(ctx, token), token);
            var click = ReferenceEquals(previous, ctx.Operator.LastClick) ? null : ctx.Operator.LastClick;
            var result = new LandingPageResult(name, flow,
                completed ? LandingStatus.Completed : LandingStatus.Skipped, click);
            ctx.Operator.Log($"落地页策略 {name}，执行结果 {result.Status}，导航操作 {click?.Outcome.ToString() ?? "无"}，后续流程 {flow}");
            return result;
        }
    }
}
