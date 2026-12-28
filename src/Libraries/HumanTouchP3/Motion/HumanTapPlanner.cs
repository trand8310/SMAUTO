using System;
using System.Collections.Generic;

namespace HumanTouchP3.Input;

public sealed class HumanTapPlan
{
    public int HoldMs { get; init; }
    public IReadOnlyList<TouchSample> Samples { get; init; } = Array.Empty<TouchSample>();
    public GesturePlan Gesture { get; init; } = new();
}

public sealed class HumanTapTrace
{
    public double X { get; init; }
    public double Y { get; init; }
    public int PlannedHoldMs { get; init; }
    public double ActualDurationMs { get; init; }
    public double PeakForce { get; init; }
    public double RadiusX { get; init; }
    public double RadiusY { get; init; }
}

/// <summary>
/// 贴合真机安卓触屏的点击规划：
/// 约 88% 零移动点击（touchStart -> 停留 35~135ms -> touchEnd），
/// 约 12% 夹带 1 次亚像素~1.4px 指腹微移（严格在 Android touchSlop 内，不会取消点击）。
/// </summary>
public sealed class HumanTapPlanner
{
    public HumanTapPlan Plan(HumanTouchSession session, double x, double y)
    {
        if (!double.IsFinite(x) || !double.IsFinite(y)) throw new ArgumentOutOfRangeException(nameof(x));
        session.RecoverToNow();
        var user = session.UserProfile;
        var device = session.DeviceProfile;
        var random = session.Random;

        // 实测真机安卓点击停留中位 ~60ms，分布 35~135ms
        double median = 62 * Math.Clamp(user.ReactionBias, .6, 1.6)
            / Math.Clamp(user.SpeedBias, .7, 1.4) * (1 + session.Fatigue * .22);
        int hold = (int)Math.Round(RandomMath.LogNormal(random, median, .24, 35, 145));

        bool reportArea = device.SupportsTouchArea &&
                          device.ContactStyle != TouchContactStyle.AndroidZeroAreaFixedForce;
        bool variablePressure = device.SupportsForce &&
                                device.ContactStyle == TouchContactStyle.AndroidFingerAreaPressure;

        double force = !device.SupportsForce
            ? 0
            : variablePressure
                ? Math.Clamp(Math.Round(
                    Math.Clamp(.58 * user.ForceBias * device.ForceScale * session.NextForceDrift()
                        * RandomMath.TruncatedNormal(random, 1, .05, .85, 1.15), .20, .96) * 25.0) / 25.0, .16, 1.0)
                : 1.0;

        double radiusX = reportArea
            ? Math.Clamp(user.PreferredTouchRadiusPx * user.TouchAreaBias * device.RadiusScale * RandomMath.NextDouble(random, .92, 1.08), 9.5, 23.0)
            : 0;
        double radiusY = reportArea
            ? Math.Clamp(radiusX * RandomMath.NextDouble(random, .94, 1.14), 9.5, 25.0)
            : 0;
        double rotation = device.SupportsRotationAngle
            ? Math.Clamp(user.PreferredRotationDeg * device.RotationScale, 0, 180)
            : 0;

        var startPoint = new PointD(x, y);
        var startSample = new TouchSample
        {
            TimeMs = 0,
            Point = startPoint,
            Force = force,
            RadiusX = radiusX,
            RadiusY = radiusY,
            RotationAngle = rotation
        };

        // ~12% 概率产生 1 次轻微手指滚压微移（0.3~1.4px，不超 touchSlop）
        if (hold >= 48 && RandomMath.Chance(random, 0.12))
        {
            int moveAt = (int)Math.Round(hold * RandomMath.NextDouble(random, 0.28, 0.68));
            double angle = random.NextDouble() * Math.PI * 2.0;
            double driftPx = RandomMath.NextDouble(random, 0.30, 1.40);
            var driftPoint = new PointD(x + Math.Cos(angle) * driftPx, y + Math.Sin(angle) * driftPx);
            double moveForce = variablePressure
                ? Math.Clamp(Math.Round(Math.Clamp(force * RandomMath.NextDouble(random, .96, 1.08), .16, 1.0) * 25.0) / 25.0, .16, 1.0)
                : force;
            var moveSample = new TouchSample
            {
                TimeMs = moveAt,
                Point = driftPoint,
                Force = moveForce,
                RadiusX = reportArea ? Math.Clamp(radiusX * RandomMath.NextDouble(random, .97, 1.04), 9.5, 23.0) : 0,
                RadiusY = reportArea ? Math.Clamp(radiusY * RandomMath.NextDouble(random, .97, 1.04), 9.5, 25.0) : 0,
                RotationAngle = rotation
            };
            return new HumanTapPlan
            {
                HoldMs = hold,
                Samples = new[] { startSample, moveSample },
                Gesture = new GesturePlan { Start = startPoint, End = driftPoint, DurationMs = hold, EndHoldMs = Math.Max(1, hold - moveAt) }
            };
        }

        // 主流真机点击：仅 touchStart -> 停留 hold ms -> touchEnd（0 次 touchMove）
        return new HumanTapPlan
        {
            HoldMs = hold,
            Samples = new[] { startSample },
            Gesture = new GesturePlan { Start = startPoint, End = startPoint, DurationMs = hold, EndHoldMs = hold }
        };
    }
}
