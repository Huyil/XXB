namespace XXB.Core.Woodcutting;

public enum WoodKey { Forward, Backward, Left, Right }

/// <summary>
/// 砍树路线参数。<see cref="Columns"/> 表示一行里的树木数量，不是屏幕列数。
/// </summary>
public sealed record WoodOptions(
    int Rows = 4,
    int Columns = 12,
    int RisePulse = 100,
    int RowAdvance = 4000,
    int BaselineDistance = 300,
    int ChopHold = 2000,
    bool PickupEnabled = true)
{
    public const int MinimumRowAdvance = 1000;
    public const int MaximumRowAdvance = 5000;
    public const int MinimumStaminaMonitorWindow = 100;
    public const int MaximumStaminaMonitorWindow = 10000;
    public const int MaximumStaminaPostKeyDelay = 3000;
    public const int MinimumPickupHold = 100;
    public const int MaximumPickupHold = 3000;
    public const int MaximumPitCenterTolerance = 1000;

    public int RowShift { get; init; } = 600;
    public int RowEntryPulse { get; init; } = 300;
    public int PitSideDistance { get; init; } = 500;
    public int PitSideAlignHold { get; init; } = 400;
    public int InitialMouseDown { get; init; } = 1000;
    public int InitialMouseLift { get; init; } = 300;
    public int StaminaMonitorWindowMilliseconds { get; init; } = 550;
    public int StaminaPostKeyDelayMilliseconds { get; init; } = 1500;
    public int PickupHoldMilliseconds { get; init; } = 500;
    public int PitCenterNegativeTolerance { get; init; } = -30;
    public int PitCenterPositiveTolerance { get; init; } = 40;
    public int EffectiveRowAdvance => Math.Clamp(RowAdvance, MinimumRowAdvance, MaximumRowAdvance);

    public bool IsValid => Rows > 0 && Columns > 0 && RisePulse > 0 &&
        RowAdvance > 0 &&
        RowShift > 0 && RowEntryPulse > 0 && PitSideDistance >= 0 && PitSideAlignHold > 0 &&
        InitialMouseDown >= 0 && InitialMouseLift >= 0 &&
        PitCenterNegativeTolerance is >= -MaximumPitCenterTolerance and <= 0 &&
        PitCenterPositiveTolerance is >= 0 and <= MaximumPitCenterTolerance &&
        StaminaMonitorWindowMilliseconds is >= MinimumStaminaMonitorWindow and <= MaximumStaminaMonitorWindow &&
        StaminaPostKeyDelayMilliseconds is >= 0 and <= MaximumStaminaPostKeyDelay &&
        PickupHoldMilliseconds is >= MinimumPickupHold and <= MaximumPickupHold &&
        BaselineDistance >= 0 && ChopHold > 0;
}

/// <summary>
/// 键鼠动作接口。新路线需要「同时按住方向键时插入 W 脉冲，再按左键后一起抬起」，
/// 所以必须拆成按下/抬起原语，而不是一次只按一个键的阻塞式 Hold。
/// </summary>
public interface IWoodInput
{
    Task PressAsync(WoodKey key, CancellationToken cancellationToken);
    Task ReleaseAsync(WoodKey key, CancellationToken cancellationToken);
    Task ReleaseAllAsync(CancellationToken cancellationToken);
    Task PressChopAsync(CancellationToken cancellationToken);
    Task ReleaseChopAsync(CancellationToken cancellationToken);
    Task DelayAsync(int milliseconds, CancellationToken cancellationToken);

    async Task HoldAsync(WoodKey key, int milliseconds, CancellationToken cancellationToken)
    {
        await PressAsync(key, cancellationToken);
        try
        {
            await DelayAsync(milliseconds, cancellationToken);
        }
        finally
        {
            await ReleaseAsync(key, cancellationToken);
        }
    }

    async Task ChopAsync(int milliseconds, CancellationToken cancellationToken)
    {
        await PressChopAsync(cancellationToken);
        try
        {
            await DelayAsync(milliseconds, cancellationToken);
        }
        finally
        {
            await ReleaseChopAsync(cancellationToken);
        }
    }
}

/// <summary>屏幕参考坐标（1920×1080）下的一个砖位检测框。</summary>
public sealed record WoodPit(double CenterX, double CenterY, double Width, double Height,
    bool IsPredicted = false);

/// <summary>砖位检测的只读快照。由独立的视觉线程发布，砍树线程只读。</summary>
public sealed record WoodScene(IReadOnlyList<WoodPit> Pits, PitLineFit? Line, long Sequence = 0)
{
    public static readonly WoodScene Empty = new([], null);

    public bool HasLine => Line is { IsValid: true };

    public IReadOnlyList<WoodPit> Ordered =>
        Pits.Count < 2 ? Pits : Pits.OrderBy(pit => pit.CenterX).ToArray();
}

public interface IWoodVision
{
    /// <summary>最近一帧的砖位场景；视觉线程未就绪时为 null。</summary>
    WoodScene? Scene { get; }
}

/// <summary>人物基点，取自钓鱼白线参数里的「人物坐标 X/Y」。</summary>
public readonly record struct WoodViewport(int FeetX, int FeetY);

public sealed record WoodRunResult(int Rows, int Columns, int TreesChopped)
{
    public int Total => TreesChopped;
}

public static class WoodRoute
{
    private const int PollInterval = 16;
    private const int AlignTolerance = 8;
    private const int BaselineTolerance = 5;
    private const int NextPitTimeout = 5000;
    private const int AlignTimeout = 6000;
    private const int MinPulse = 20;
    private const int MaxPulse = 240;
    private const double MoveScale = 2.0;
    private const int RowEdgeConfirmationFrames = 2;
    private const int RowEdgeConfirmationTimeout = 750;
    /// <summary>行尾人物基点越过边缘真实砖框中心时沿用的容差。</summary>
    private const double RowEdgePitCenterTolerance = 30;
    /// <summary>排除集里的框与当前框 x 相差在此范围内，视为同一棵，跳过判定。</summary>
    private const double IgnoredMatchDistance = 60;
    /// <summary>
    /// 第一行向右、下一行向左的蛇形路线：
    /// 行首长按右键砍第一棵 → 按住方向键行进，人物基点相对砖框中心进入配置范围即算到达 →
    /// 按住 W 插入脉冲，按下左键后再释放方向键和 W；重复 (Columns-1) 次。
    /// 换行后使用新行真实砖框拟合线对齐基线，再按行号锁定边缘砖框并对齐到对应一侧。
    /// </summary>
    public static async Task<WoodRunResult> RunAsync(WoodOptions options, IWoodInput input, IWoodVision vision,
        WoodViewport viewport, Action<int, int> progress, CancellationToken cancellationToken,
        Func<CancellationToken, Task>? waitForPickup = null,
        Func<CancellationToken, Task>? waitForStaminaRecovery = null,
        Func<CancellationToken, Task<bool>>? detectPickup = null)
    {
        if (!options.IsValid)
            throw new ArgumentException("砍树参数无效。", nameof(options));

        var treesChopped = 0;
        for (var row = 1; row <= options.Rows; row++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var direction = row % 2 == 1 ? WoodKey.Right : WoodKey.Left;

            if (row > 1)
            {
                await AdvanceRowAsync(options, input, vision, viewport, row,
                    waitForStaminaRecovery, waitForPickup, detectPickup, cancellationToken);
            }
            else
            {
                await input.ChopAsync(options.ChopHold, cancellationToken);
                await WaitForPostChopAsync(options.PickupEnabled, waitForStaminaRecovery,
                    waitForPickup, detectPickup, cancellationToken);
            }

            treesChopped++;
            progress(row, 1);
            if (options.Columns > 1 &&
                await HasPassedRowEdgeAsync(input, vision, viewport, direction, cancellationToken))
            {
                await input.ReleaseAllAsync(cancellationToken);
                continue;
            }

            for (var tree = 2; tree <= options.Columns; tree++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                await AdvanceTreeAsync(options, input, vision, viewport, direction,
                    options.PickupEnabled, waitForPickup, waitForStaminaRecovery, detectPickup, cancellationToken);
                treesChopped++;
                progress(row, tree);
                if (tree < options.Columns &&
                    await HasPassedRowEdgeAsync(input, vision, viewport, direction, cancellationToken))
                    break;
            }

            await input.ReleaseAllAsync(cancellationToken);
        }

        return new WoodRunResult(options.Rows, options.Columns, treesChopped);
    }

    /// <summary>
    /// 走向下一棵树：按住方向键，等人物基点 x 跨过某个砖框的 x 中心，
    /// 补一个 W 脉冲踩到砖位上，按下左键后立刻松开方向键。
    /// </summary>
    private static async Task AdvanceTreeAsync(WoodOptions options, IWoodInput input, IWoodVision vision,
        WoodViewport viewport, WoodKey direction, bool pickupEnabled,
        Func<CancellationToken, Task>? waitForPickup,
        Func<CancellationToken, Task>? waitForStaminaRecovery,
        Func<CancellationToken, Task<bool>>? detectPickup, CancellationToken cancellationToken)
    {
        await input.PressAsync(direction, cancellationToken);
        try
        {
            await WaitForNextPitAsync(options, input, vision, viewport, cancellationToken);
            await input.PressAsync(WoodKey.Forward, cancellationToken);
            await input.DelayAsync(options.RisePulse, cancellationToken);
            await input.PressChopAsync(cancellationToken);
            await input.ReleaseAsync(direction, cancellationToken);
            await input.ReleaseAsync(WoodKey.Forward, cancellationToken);
            await input.DelayAsync(options.ChopHold, cancellationToken);
        }
        finally
        {
            await input.ReleaseAsync(direction, cancellationToken);
            await input.ReleaseAsync(WoodKey.Forward, cancellationToken);
            await input.ReleaseChopAsync(cancellationToken);
        }

        await WaitForPostChopAsync(pickupEnabled, waitForStaminaRecovery, waitForPickup,
            detectPickup, cancellationToken);
    }

    private static async Task<bool> HasPassedRowEdgeAsync(IWoodInput input, IWoodVision vision,
        WoodViewport viewport, WoodKey direction, CancellationToken cancellationToken)
    {
        var elapsed = 0;
        var lastSequence = vision.Scene?.Sequence ?? -1;
        var confirmedFrames = 0;

        while (elapsed < RowEdgeConfirmationTimeout)
        {
            cancellationToken.ThrowIfCancellationRequested();
            await input.DelayAsync(PollInterval, cancellationToken);
            elapsed += PollInterval;

            var scene = vision.Scene;
            if (scene is null || scene.Sequence <= lastSequence)
                continue;

            lastSequence = scene.Sequence;
            var realPits = scene.Pits.Where(pit => !pit.IsPredicted).ToArray();
            if (realPits.Length < 2)
            {
                confirmedFrames = 0;
                continue;
            }

            var edgePit = direction == WoodKey.Right
                ? realPits.MaxBy(pit => pit.CenterX)!
                : realPits.MinBy(pit => pit.CenterX)!;
            var passed = direction == WoodKey.Right
                ? viewport.FeetX >= edgePit.CenterX - RowEdgePitCenterTolerance
                : viewport.FeetX <= edgePit.CenterX + RowEdgePitCenterTolerance;
            confirmedFrames = passed ? confirmedFrames + 1 : 0;
            if (confirmedFrames >= RowEdgeConfirmationFrames)
                return true;
        }

        return false;
    }

    /// <summary>
    /// 按住方向键期间，只要人物基点相对任意砖框（真实框或预测框）中心的有符号偏移
    /// 落入配置范围，就判定到达；负值表示人物在砖位中心左侧，正值表示在右侧。
    /// 起步第一帧先把已经在容差内的框（刚砍完的那一棵）记入排除集，之后每帧跟随它们移动并跳过，
    /// 避免站在原地就被判成「又走到了一棵」。
    /// </summary>
    private static async Task WaitForNextPitAsync(WoodOptions options, IWoodInput input, IWoodVision vision,
        WoodViewport viewport, CancellationToken cancellationToken)
    {
        var deadline = Environment.TickCount64 + NextPitTimeout;
        List<double> ignored = [];
        var primed = false;
        while (Environment.TickCount64 < deadline)
        {
            cancellationToken.ThrowIfCancellationRequested();
            await input.DelayAsync(PollInterval, cancellationToken);

            var scene = vision.Scene;
            if (scene is null || scene.Pits.Count == 0)
                continue;

            var centers = new List<double>(scene.Pits.Count);
            foreach (var pit in scene.Pits)
                centers.Add(pit.CenterX);

            if (!primed)
            {
                primed = true;
                foreach (var center in centers)
                    if (IsWithinPitCenterRange(center, viewport.FeetX, options))
                        ignored.Add(center);
                continue;
            }

            for (var index = 0; index < ignored.Count; index++)
                ignored[index] = NearestCenter(centers, ignored[index]);

            foreach (var center in centers)
            {
                if (!IsWithinPitCenterRange(center, viewport.FeetX, options))
                    continue;
                if (ignored.Any(known => Math.Abs(known - center) < IgnoredMatchDistance))
                    continue;
                return;
            }
        }

        throw new TimeoutException("等待走到砖位中心超时，请检查砖位识别或移动速度。");
    }

    private static bool IsWithinPitCenterRange(double centerX, int feetX, WoodOptions options)
    {
        var offset = feetX - centerX;
        return offset >= options.PitCenterNegativeTolerance &&
               offset <= options.PitCenterPositiveTolerance;
    }

    private static double NearestCenter(IReadOnlyList<double> centers, double x)
    {
        var best = x;
        var bestDistance = double.MaxValue;
        foreach (var candidate in centers)
        {
            var distance = Math.Abs(candidate - x);
            if (distance >= bestDistance)
                continue;
            bestDistance = distance;
            best = candidate;
        }

        return best;
    }

    private static async Task AdvanceRowAsync(WoodOptions options, IWoodInput input, IWoodVision vision,
        WoodViewport viewport, int destinationRow, Func<CancellationToken, Task>? waitForStaminaRecovery,
        Func<CancellationToken, Task>? waitForPickup,
        Func<CancellationToken, Task<bool>>? detectPickup, CancellationToken cancellationToken)
    {
        var movingRight = destinationRow % 2 == 0;
        var shiftDirection = movingRight ? WoodKey.Right : WoodKey.Left;
        // 换行开头第2行 D、第3行 A，后续逐行交替；再按住 W 等新行基线出现。
        await input.HoldAsync(shiftDirection, options.RowShift, cancellationToken);
        var beforeAdvanceSequence = vision.Scene?.Sequence ?? 0;
        await HoldForwardUntilBaselineAsync(input, vision, options.EffectiveRowAdvance, beforeAdvanceSequence,
            cancellationToken);

        // 第2行锁定右侧边缘框，人物站在砖位右侧；第3行反向，之后逐行交替。
        await AlignToBaselineAsync(input, vision, viewport, options.BaselineDistance, cancellationToken);
        var pitOffset = movingRight ? -options.PitSideDistance : options.PitSideDistance;
        await AlignToPitOffsetAsync(input, vision, viewport, options, movingRight, pitOffset, cancellationToken);
        await input.HoldAsync(WoodKey.Forward, options.RowEntryPulse, cancellationToken);
        await input.ChopAsync(options.ChopHold, cancellationToken);
        await WaitForPostChopAsync(options.PickupEnabled, waitForStaminaRecovery, waitForPickup,
            detectPickup, cancellationToken);
    }

    private static async Task WaitForPostChopAsync(bool pickupEnabled,
        Func<CancellationToken, Task>? waitForStaminaRecovery,
        Func<CancellationToken, Task>? waitForPickup,
        Func<CancellationToken, Task<bool>>? detectPickup, CancellationToken cancellationToken)
    {
        await WaitForStaminaRecoveryAsync(waitForStaminaRecovery, cancellationToken);
        if (!pickupEnabled)
            return;
        if (waitForPickup is null)
            throw new InvalidOperationException("已开启拾取提示识别，但没有提供识别器。");

        if (detectPickup is null)
        {
            await waitForPickup(cancellationToken);
            return;
        }

        if (await detectPickup(cancellationToken))
            await waitForPickup(cancellationToken);
    }

    private static Task WaitForStaminaRecoveryAsync(
        Func<CancellationToken, Task>? waitForStaminaRecovery,
        CancellationToken cancellationToken) =>
        waitForStaminaRecovery?.Invoke(cancellationToken) ?? Task.CompletedTask;

    /// <summary>按住 W 至少 1 秒；之后等待新一行的真实砖框拟合出基线，最多按住 maxDuration 毫秒。</summary>
    private static async Task HoldForwardUntilBaselineAsync(IWoodInput input, IWoodVision vision, int maxDuration,
        long afterSequence, CancellationToken cancellationToken)
    {
        await input.PressAsync(WoodKey.Forward, cancellationToken);
        try
        {
            var elapsed = WoodOptions.MinimumRowAdvance;
            await input.DelayAsync(elapsed, cancellationToken);

            while (true)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (HasFreshBaseline(vision.Scene, afterSequence))
                    return;
                if (elapsed >= maxDuration)
                    break;

                var delay = Math.Min(PollInterval, maxDuration - elapsed);
                await input.DelayAsync(delay, cancellationToken);
                elapsed += delay;
            }

            if (!HasFreshBaseline(vision.Scene, afterSequence))
                throw new TimeoutException("换行前进期间未识别到新一行的砖位基线。");
        }
        finally
        {
            await input.ReleaseAsync(WoodKey.Forward, CancellationToken.None);
        }
    }

    private static bool HasFreshBaseline(WoodScene? scene, long afterSequence) =>
        scene is { HasLine: true } && scene.Sequence > afterSequence &&
        scene.Pits.Count(pit => !pit.IsPredicted) >= 2;

    /// <summary>调整到与拟合直线的垂直距离等于 target，容差 ±5px。</summary>
    private static async Task AlignToBaselineAsync(IWoodInput input, IWoodVision vision, WoodViewport viewport,
        int target, CancellationToken cancellationToken)
    {
        var deadline = Environment.TickCount64 + AlignTimeout;
        while (Environment.TickCount64 < deadline)
        {
            cancellationToken.ThrowIfCancellationRequested();
            await input.DelayAsync(PollInterval, cancellationToken);
            if (vision.Scene is not { HasLine: true } scene || scene.Line is not { } line)
                continue;

            var distance = SignedDistance(line, viewport.FeetX, viewport.FeetY);
            var error = distance - target;
            if (Math.Abs(error) <= BaselineTolerance)
                return;

            // 距离过大说明站得太远，前进靠近；过小说明贴太近，后退拉开。
            var key = error > 0 ? WoodKey.Forward : WoodKey.Backward;
            await input.HoldAsync(key, PulseFor(error), cancellationToken);
        }

        throw new TimeoutException("对齐砖位基线超时。");
    }

    /// <summary>
    /// 选取换行方向对应的边缘真实框，根据目标偏移做一次固定时长的横移。
    /// pitOffset 是砖位中心相对人物基点的偏移，因此负数表示人物站在砖位右侧。
    /// </summary>
    private static async Task AlignToPitOffsetAsync(IWoodInput input, IWoodVision vision, WoodViewport viewport,
        WoodOptions options, bool chooseRightmost, double pitOffset, CancellationToken cancellationToken)
    {
        var deadline = Environment.TickCount64 + AlignTimeout;
        var desiredCenter = viewport.FeetX + pitOffset;

        while (Environment.TickCount64 < deadline)
        {
            cancellationToken.ThrowIfCancellationRequested();
            await input.DelayAsync(PollInterval, cancellationToken);
            var scene = vision.Scene;
            var realPits = scene?.Pits.Where(item => !item.IsPredicted).ToArray() ?? [];
            if (realPits.Length == 0)
                continue;

            var pit = chooseRightmost
                ? realPits.MaxBy(item => item.CenterX)!
                : realPits.MinBy(item => item.CenterX)!;
            var error = desiredCenter - pit.CenterX;
            if (Math.Abs(error) <= AlignTolerance)
                return;

            var direction = chooseRightmost ? WoodKey.Left : WoodKey.Right;
            await input.HoldAsync(direction, options.PitSideAlignHold, cancellationToken);
            return;
        }

        throw new TimeoutException("横向对齐真实砖框超时。");
    }

    /// <summary>点到直线的有符号垂直距离，正数表示点在直线下方（屏幕 y 更大一侧）。</summary>
    public static double SignedDistance(PitLineFit line, double x, double y) =>
        (x - line.CenterX) * -line.DirectionY + (y - line.CenterY) * line.DirectionX;

    private static int PulseFor(double delta)
    {
        var pulse = (int)Math.Round(Math.Abs(delta) * MoveScale);
        return Math.Clamp(pulse, MinPulse, MaxPulse);
    }

}
