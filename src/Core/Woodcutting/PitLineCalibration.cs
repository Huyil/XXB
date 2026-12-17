namespace XXB.Core.Woodcutting;

public sealed record PitLinePoint(double X, double Y);

/// <summary>
/// 屏幕坐标中的砖位拟合结果。角度范围归一到 [-90, 90]，正角度表示右侧更低。
/// </summary>
public sealed record PitLineFit(
    double AngleDegrees,
    double CenterX,
    double CenterY,
    double DirectionX,
    double DirectionY,
    double MinProjection,
    double MaxProjection)
{
    public bool IsValid => double.IsFinite(AngleDegrees) &&
                           double.IsFinite(CenterX) && double.IsFinite(CenterY) &&
                           double.IsFinite(DirectionX) && double.IsFinite(DirectionY) &&
                           MaxProjection >= MinProjection;

    public PitLinePoint Start =>
        new(CenterX + DirectionX * MinProjection, CenterY + DirectionY * MinProjection);

    public PitLinePoint End =>
        new(CenterX + DirectionX * MaxProjection, CenterY + DirectionY * MaxProjection);
}

public static class PitLineCalibration
{
    public static PitLineFit? Fit(IReadOnlyList<PitLinePoint> points)
    {
        if (points.Count < 2)
            return null;

        var centerX = points.Average(point => point.X);
        var centerY = points.Average(point => point.Y);
        var xx = 0d;
        var xy = 0d;
        var yy = 0d;
        foreach (var point in points)
        {
            var x = point.X - centerX;
            var y = point.Y - centerY;
            xx += x * x;
            xy += x * y;
            yy += y * y;
        }

        if (xx + yy <= double.Epsilon)
            return null;

        var angle = 0.5 * Math.Atan2(2 * xy, xx - yy);
        var directionX = Math.Cos(angle);
        var directionY = Math.Sin(angle);
        if (directionX < 0)
        {
            directionX = -directionX;
            directionY = -directionY;
        }

        var min = double.PositiveInfinity;
        var max = double.NegativeInfinity;
        foreach (var point in points)
        {
            var projection = (point.X - centerX) * directionX + (point.Y - centerY) * directionY;
            min = Math.Min(min, projection);
            max = Math.Max(max, projection);
        }

        var angleDegrees = Math.Atan2(directionY, directionX) * 180 / Math.PI;
        if (angleDegrees > 90)
            angleDegrees -= 180;
        else if (angleDegrees < -90)
            angleDegrees += 180;

        return new PitLineFit(angleDegrees, centerX, centerY, directionX, directionY, min, max);
    }

    /// <summary>
    /// 屏幕坐标中左上到右下为正斜率，对应鼠标向右；反向斜率对应鼠标向左。
    /// </summary>
    public static int MouseDirection(PitLineFit fit, double toleranceDegrees) =>
        Math.Abs(fit.AngleDegrees) <= Math.Max(0, toleranceDegrees)
            ? 0
            : fit.AngleDegrees > 0 ? 1 : -1;

    public static double ProportionalSpeed(PitLineFit fit, double toleranceDegrees, double maxSpeed,
        double minimumSpeed = 0)
    {
        var tolerance = Math.Clamp(toleranceDegrees, 0, 90);
        var error = Math.Max(0, Math.Abs(fit.AngleDegrees) - tolerance);
        if (error <= 0 || maxSpeed <= 0)
            return 0;
        var maximum = Math.Max(0, maxSpeed);
        var minimum = Math.Clamp(minimumSpeed, 0, maximum);
        // 45° is the practical full-speed correction point; above it stays capped,
        // while every angle between the tolerance and 45° gets a distinct speed.
        var correctionRange = Math.Max(1, 45d - tolerance);
        var ratio = Math.Clamp(error / correctionRange, 0, 1);
        return Math.Clamp(minimum + (maximum - minimum) * ratio, 0, maximum);
    }
}
