using HumanTouchP3.Input;

internal static class V3Checks
{
    public static void Run(Action<bool, string> check)
    {
        check(typeof(HumanTouchEngine).Assembly.GetName().Name == "HumanTouchP3", "业务与测试实际使用 P3 程序集");
        check(typeof(TaskWorker.Models.WorkerRunContext).GetProperty("human")!.PropertyType.Assembly.GetName().Name == "HumanTouchP3",
            "TaskWorker 页面触屏会话来自 P3 程序集");
        var behavior = new HumanBehaviorModel();
        var generalSession = new HumanTouchSession(new HumanUserProfile(), null, 519);
        var detailSession = new HumanTouchSession(new HumanUserProfile(), null, 519);
        var generic = Enumerable.Range(0, 5000).Select(_ => behavior.DecideNextIntent(generalSession)).ToArray();
        var detail = Enumerable.Range(0, 5000).Select(_ => behavior.DecideNextIntent(detailSession, true, null, BrowsePageKind.Detail)).ToArray();
        check(detail.Count(x => x == SwipeIntent.Reading) > generic.Count(x => x == SwipeIntent.Reading) &&
              detail.Count(x => x == SwipeIntent.BackReview) < 200 &&
              detail.Any(x => x == SwipeIntent.BackReview), "详情阅读优先且只偶尔回看");
        var clock = new RhythmClock();
        var user = HumanUserProfile.CreateRandom(123);
        var a = new HumanTouchSession(user, null, 456, clock);
        var b = new HumanTouchSession(user, null, 456, clock);
        var planner = new HumanTapPlanner();
        bool reproducible = true, valid = true;
        int zeroMoveCount = 0, microMoveCount = 0;
        for (int i = 0; i < 100; i++)
        {
            var pa = planner.Plan(a, 40, 50);
            var pb = planner.Plan(b, 40, 50);
            reproducible &= pa.HoldMs == pb.HoldMs && pa.Samples.Count == pb.Samples.Count &&
                pa.Samples.Zip(pb.Samples).All(pair =>
                    pair.First.TimeMs == pair.Second.TimeMs &&
                    pair.First.Force == pair.Second.Force &&
                    pair.First.RadiusX == pair.Second.RadiusX &&
                    pair.First.Point.X == pair.Second.Point.X &&
                    pair.First.Point.Y == pair.Second.Point.Y);
            if (pa.Samples.Count == 1) zeroMoveCount++;
            else if (pa.Samples.Count == 2) microMoveCount++;
            valid &= pa.HoldMs is >= 35 and <= 145
                && pa.Samples.Count is 1 or 2
                && pa.Samples[0].TimeMs == 0
                && pa.Samples[0].Point.X == 40 && pa.Samples[0].Point.Y == 50
                && pa.Samples.All(s =>
                    s.Force > 0 && s.Force <= 1 && s.RadiusX >= 0 && s.RadiusY >= 0 &&
                    Math.Sqrt(Math.Pow(s.Point.X - 40, 2) + Math.Pow(s.Point.Y - 50, 2)) <= 1.5)
                && (pa.Samples.Count == 1 || pa.Samples[1].TimeMs > 0 && pa.Samples[1].TimeMs < pa.HoldMs)
                && Math.Abs(pa.Samples[^1].TimeMs + pa.Gesture.EndHoldMs - pa.HoldMs) < .001;
        }
        check(reproducible, "固定画像与会话种子可复现 v3 点击接触计划");
        check(valid && zeroMoveCount >= 70 && microMoveCount >= 3, "真机点击以零移动为主、偶发触控容差内微移且时序有界");
        var fast = new HumanTouchSession(new() { SpeedBias = 1.4, ReactionBias = .6 }, null, 789, clock);
        var slow = new HumanTouchSession(new() { SpeedBias = .7, ReactionBias = 1.6 }, null, 789, clock);
        double FastMean() => Enumerable.Range(0, 100).Average(_ => planner.Plan(fast, 40, 50).HoldMs);
        double SlowMean() => Enumerable.Range(0, 100).Average(_ => planner.Plan(slow, 40, 50).HoldMs);
        check(SlowMean() > FastMean() * 1.5, "反应与速度画像改变按压节奏");
        var rhythm = new HumanActionRhythm();
        a.RecordTap();
        check(a.TapCount == 1 && a.SwipeCount == 0 && !a.LastInputWasSwipe, "点击单独计数且不污染滑动计数");
        check(rhythm.NextPause(a) > TimeSpan.Zero, "连续输入保留短观察间隔");
        clock.Advance(TimeSpan.FromSeconds(2));
        check(rhythm.NextPause(a) == TimeSpan.Zero, "已有观察时间抵扣动作间隔");
        clock.JumpUtc(TimeSpan.FromDays(-1));
        check(rhythm.NextPause(a) == TimeSpan.Zero, "系统时间回拨不重加操作停顿");
        rhythm.Enabled = false;
        check(rhythm.NextPause(b) == TimeSpan.Zero, "上层可关闭 v3 自动操作节奏");
    }

    private sealed class RhythmClock : TimeProvider
    {
        private long _ticks;
        private DateTimeOffset _utc = new(2026, 10, 8, 0, 0, 0, TimeSpan.Zero);
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
        public override long GetTimestamp() => _ticks;
        public override DateTimeOffset GetUtcNow() => _utc;
        public void Advance(TimeSpan value) { _ticks += value.Ticks; _utc += value; }
        public void JumpUtc(TimeSpan value) => _utc += value;
    }
}
