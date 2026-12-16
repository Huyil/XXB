using XXB.Core.Abstractions;

namespace XXB.Core.Cooking;

public sealed record CookingOptions
{
    public const int DefaultSimilarity = 80;
    public const int DefaultMinimumScalePercent = 70;
    public const int DefaultMaximumScalePercent = 210;
    public const int DefaultClickCount = 3;
    public const int DefaultClickIntervalMilliseconds = 100;
    public const int DefaultFallbackClickIntervalMilliseconds = 150;
    public const int DefaultMatchCooldownMilliseconds = 300;
    public const int DefaultNoMatchTimeoutSeconds = 6;
    public const int DefaultCookingCount = 0;
    public const int InfiniteCookingCount = -1;
    public const int MaximumCookingCount = 9999;

    public WindowRegion SkipRegion { get; init; } = WindowRegion.FromEdges(1680, 40, 1760, 100);
    public int FallbackClickX { get; init; } = 1740;
    public int FallbackClickY { get; init; } = 1000;
    public int MatchOffsetX { get; init; } = 120;
    public int ClickCount { get; init; } = DefaultClickCount;
    public int ClickIntervalMilliseconds { get; init; } = DefaultClickIntervalMilliseconds;
    public int FallbackClickIntervalMilliseconds { get; init; } =
        DefaultFallbackClickIntervalMilliseconds;
    public int MatchCooldownMilliseconds { get; init; } = DefaultMatchCooldownMilliseconds;
    public int NoMatchTimeoutSeconds { get; init; } = DefaultNoMatchTimeoutSeconds;
    /// <summary>要处理的跳过次数：0 不可运行，-1 无限循环，正数按识别到跳过提示计数。</summary>
    public int CookingCount { get; init; } = DefaultCookingCount;
    public int Similarity { get; init; } = DefaultSimilarity;
    public int MinimumScalePercent { get; init; } = DefaultMinimumScalePercent;
    public int MaximumScalePercent { get; init; } = DefaultMaximumScalePercent;
    public bool RequireSixteenByNine { get; init; } = true;

    public bool IsValid =>
        SkipRegion == SkipRegion.Normalize() &&
        FallbackClickX is >= 0 and < WindowRegion.ReferenceWidth &&
        FallbackClickY is >= 0 and < WindowRegion.ReferenceHeight &&
        MatchOffsetX >= 0 &&
        ClickCount is >= 1 and <= 10 &&
        ClickIntervalMilliseconds is >= 10 and <= 1000 &&
        FallbackClickIntervalMilliseconds is >= 50 and <= 5000 &&
        MatchCooldownMilliseconds is >= 0 and <= 5000 &&
        NoMatchTimeoutSeconds is >= 1 and <= 3600 &&
        (CookingCount == InfiniteCookingCount || CookingCount is >= 0 and <= MaximumCookingCount) &&
        Similarity is >= 0 and <= 100 &&
        MinimumScalePercent is >= 25 and <= 300 &&
        MaximumScalePercent >= MinimumScalePercent && MaximumScalePercent <= 300;
}
