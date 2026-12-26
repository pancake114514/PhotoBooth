namespace PhotoBooth.Core.Services;

public readonly record struct GridRect(double X, double Y, double Size)
{
    public static GridRect Lerp(GridRect from, GridRect to, double t) => new(
        from.X + (to.X - from.X) * t,
        from.Y + (to.Y - from.Y) * t,
        from.Size + (to.Size - from.Size) * t);
}

/// <summary>
/// 网格动效纯数学模块：
/// - 精确复刻 CSS cubic-bezier(0.2, 0.8, 0.2, 1.0) 的 FLIP 重排缓动；
/// - 帧率无关的指数阻尼平滑滚动（60Hz / 120Hz / 144Hz / 240Hz 手感一致）。
/// </summary>
public static class GridMotion
{
    public const double FlipDurationSeconds = 0.28;
    public const double ResizeSettleMilliseconds = 200.0;
    public const double SmoothScrollLambda = 17.5;
    public const double SmoothScrollSnapPx = 0.5;

    /// <summary>cubic-bezier(0.2, 0.8, 0.2, 1.0) 缓动求值（与 Electron 版 FLIP 曲线一致）</summary>
    public static double EvaluateFlipEasing(double t) =>
        EvaluateCubicBezier(t, 0.2, 0.8, 0.2, 1.0);

    public static double EvaluateCubicBezier(double x, double x1, double y1, double x2, double y2)
    {
        if (x <= 0.0) return 0.0;
        if (x >= 1.0) return 1.0;

        // 牛顿迭代求解 B_x(u) = x，辅以区间二分兜底保证单调收敛
        double lo = 0.0, hi = 1.0;
        var u = x;
        for (var i = 0; i < 8; i++)
        {
            var bx = SampleBezier(u, x1, x2) - x;
            if (Math.Abs(bx) < 1e-6) break;
            if (bx < 0) lo = u;
            else hi = u;

            var slope = SampleBezierDerivative(u, x1, x2);
            if (Math.Abs(slope) > 1e-6)
            {
                var next = u - bx / slope;
                u = next > lo && next < hi ? next : (lo + hi) * 0.5;
            }
            else
            {
                u = (lo + hi) * 0.5;
            }
        }

        return SampleBezier(u, y1, y2);
    }

    private static double SampleBezier(double u, double p1, double p2)
    {
        var inv = 1.0 - u;
        return 3.0 * inv * inv * u * p1 + 3.0 * inv * u * u * p2 + u * u * u;
    }

    private static double SampleBezierDerivative(double u, double p1, double p2)
    {
        var inv = 1.0 - u;
        return 3.0 * inv * inv * p1 + 6.0 * inv * u * (p2 - p1) + 3.0 * u * u * (1.0 - p2);
    }

    /// <summary>
    /// 帧率无关指数阻尼步进：返回本帧新滚动位置与是否仍需继续下一帧动画。
    /// </summary>
    public static (double NextScroll, bool StillActive) StepSmoothScroll(
        double current,
        double target,
        double dtSeconds,
        double lambda = SmoothScrollLambda,
        double snapThreshold = SmoothScrollSnapPx)
    {
        var diff = target - current;
        if (Math.Abs(diff) <= snapThreshold)
        {
            return (target, false);
        }

        var dt = Math.Clamp(dtSeconds, 0.001, 0.05);
        var alpha = 1.0 - Math.Exp(-lambda * dt);
        var next = current + diff * alpha;
        if (Math.Abs(target - next) <= snapThreshold)
        {
            return (target, false);
        }
        return (next, true);
    }
}
