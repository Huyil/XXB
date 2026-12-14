using System.Diagnostics;
using System.Globalization;
using System.ComponentModel;
using System.Windows.Media;
using XXB.Core.CreatureOcr;
using XXB.Desktop.Session;

namespace XXB.Desktop.ViewModels;

internal sealed partial class WorkbenchViewModel
{
    private const string AllFishFilterKey = "all";
    private const double HabitatBarMaximumWidth = 54;
    private static readonly string[] KnownQualities = ["金色", "紫色", "蓝色", "白色"];
    private static readonly Brush GoldQualityBrush = CreateFrozenBrush(245, 179, 1);
    private static readonly Brush PurpleQualityBrush = CreateFrozenBrush(155, 89, 182);
    private static readonly Brush BlueQualityBrush = CreateFrozenBrush(52, 152, 219);
    private static readonly Brush WhiteQualityBrush = CreateFrozenBrush(189, 195, 199);
    private static readonly Brush UnknownQualityBrush = CreateFrozenBrush(145, 150, 160);
    private static readonly Brush WhiteQualityOutlineBrush = CreateFrozenBrush(115, 121, 132);
    private bool recognitionCardView = true;
    private bool recognitionCumulativeScope;
    private string recognitionCardFilterKey = AllFishFilterKey;
    private bool hasLoadedRecognitionCardData;
    private IReadOnlyList<RecognitionDetailGroup>? lastRecognitionCardDetails;
    private IReadOnlyList<RecognitionFishData> recognitionFishData = [];
    private IReadOnlyList<RecognitionCardFilter> recognitionAllFilters = [];
    private IReadOnlyList<RecognitionCardFilter> recognitionQualityFilters = [];
    private IReadOnlyList<RecognitionCardFilter> recognitionHabitatFilters = [];
    private IReadOnlyList<RecognitionFishCard> recognitionFishCards = [];

    public UiCommand SelectRecognitionCardFilter { get; private set; } = null!;

    public bool RecognitionCardView
    {
        get => recognitionCardView;
        set
        {
            if (recognitionCardView == value)
                return;
            recognitionCardView = value;
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(RecognitionCardView)));
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(RecognitionTableView)));
            Recognition.Refresh();
        }
    }

    public bool RecognitionTableView
    {
        get => !recognitionCardView;
        set
        {
            if (value)
                RecognitionCardView = false;
        }
    }

    public bool RecognitionRunScopeSelected
    {
        get => !recognitionCumulativeScope;
        set
        {
            if (value)
                SetRecognitionCardScope(cumulative: false);
        }
    }

    public bool RecognitionCumulativeScopeSelected
    {
        get => recognitionCumulativeScope;
        set
        {
            if (value)
                SetRecognitionCardScope(cumulative: true);
        }
    }

    public string RecognitionRunEfficiency =>
        FormatRecognitionEfficiency(RecognitionRunTotalCount, CurrentRecognitionRunDuration());

    public string RecognitionEfficiency =>
        FormatRecognitionEfficiency(RecognitionTotalCount, CurrentRecognitionDuration());

    public IReadOnlyList<RecognitionCardFilter> RecognitionAllFilters => recognitionAllFilters;
    public IReadOnlyList<RecognitionCardFilter> RecognitionQualityFilters => recognitionQualityFilters;
    public IReadOnlyList<RecognitionCardFilter> RecognitionHabitatFilters => recognitionHabitatFilters;
    public IReadOnlyList<RecognitionFishCard> RecognitionFishCards => recognitionFishCards;

    private void InitializeRecognitionStatistics()
    {
        SelectRecognitionCardFilter = new UiCommand(parameter =>
        {
            if (parameter is RecognitionCardFilter filter &&
                recognitionCardFilterKey != filter.Key)
            {
                recognitionCardFilterKey = filter.Key;
                RefreshRecognitionCardLists();
                Recognition.Refresh();
            }
        });
        RefreshRecognitionCardData();
    }

    private void SetRecognitionCardScope(bool cumulative)
    {
        if (recognitionCumulativeScope == cumulative)
            return;
        recognitionCumulativeScope = cumulative;
        RefreshRecognitionCardLists();
        Recognition.Refresh();
    }

    private void RefreshRecognitionCardData()
    {
        var details = session.RecognitionDetailGroups;
        if (hasLoadedRecognitionCardData && ReferenceEquals(details, lastRecognitionCardDetails))
            return;

        var catalog = session.GetCatalog().GroupBy(entry => entry.Name, StringComparer.Ordinal)
            .ToDictionary(group => group.Key, group => group.ToArray(), StringComparer.Ordinal);
        recognitionFishData = details.SelectMany(group => group.Rows)
            .GroupBy(row => row.Name, StringComparer.Ordinal)
            .Select(group =>
            {
                var entries = catalog.GetValueOrDefault(group.Key, []);
                var habitats = entries.Select(entry => entry.Habitat.Trim())
                    .Where(habitat => habitat.Length > 0 && habitat != "未收录")
                    .Distinct(StringComparer.Ordinal)
                    .OrderBy(habitat => habitat, StringComparer.CurrentCulture)
                    .ToArray();
                var qualities = entries.Select(entry => NormalizeQuality(entry.Quality))
                    .Where(quality => quality.Length > 0)
                    .Distinct(StringComparer.Ordinal)
                    .ToArray();
                var quality = qualities.Length == 1 ? qualities[0] : "未标注";
                return new RecognitionFishData(
                    group.Key,
                    group.Sum(row => row.RunCount),
                    group.Sum(row => row.TotalCount),
                    habitats.Length == 0 ? ["未收录"] : habitats,
                    quality);
            })
            .Where(fish => fish.RunCount > 0 || fish.TotalCount > 0)
            .ToArray();

        lastRecognitionCardDetails = details;
        hasLoadedRecognitionCardData = true;
        if (!FilterExists(recognitionCardFilterKey))
            recognitionCardFilterKey = AllFishFilterKey;
        RefreshRecognitionCardLists();
    }

    private void RefreshRecognitionCardLists()
    {
        var fish = recognitionFishData
            .Where(item => CurrentCount(item) > 0)
            .ToArray();
        var total = fish.Sum(CurrentCount);
        recognitionAllFilters =
        [
            new RecognitionCardFilter(AllFishFilterKey, "全部鱼类", total, false, false,
                recognitionCardFilterKey == AllFishFilterKey, UnknownQualityBrush,
                UnknownQualityBrush, 0, false)
        ];

        var qualities = KnownQualities.Concat(fish.Select(item => item.Quality)
                .Where(quality => !KnownQualities.Contains(quality, StringComparer.Ordinal))
                .Distinct(StringComparer.Ordinal)
                .OrderBy(quality => quality, StringComparer.CurrentCulture))
            .Distinct(StringComparer.Ordinal);
        recognitionQualityFilters = qualities.Select(quality =>
        {
            var count = fish.Where(item => item.Quality == quality).Sum(CurrentCount);
            var brush = QualityBrush(quality);
            return new RecognitionCardFilter(QualityFilterKey(quality), ShortQuality(quality), count,
                true, false, recognitionCardFilterKey == QualityFilterKey(quality), brush,
                quality == "白色" ? WhiteQualityOutlineBrush : brush, 0,
                fish.Any(item => item.Quality == quality && item.HasShimmer));
        }).ToArray();

        var habitatCounts = fish.SelectMany(item => item.Habitats
                .Select(habitat => (Habitat: habitat, Count: CurrentCount(item), item.HasShimmer)))
            .GroupBy(item => item.Habitat, StringComparer.Ordinal)
            .Select(group => new
            {
                Habitat = group.Key,
                Count = group.Sum(item => item.Count),
                HasShimmer = group.Any(item => item.HasShimmer)
            })
            .ToArray();
        var maxHabitatCount = habitatCounts.Select(item => item.Count).DefaultIfEmpty().Max();
        recognitionHabitatFilters = habitatCounts
            .Select(item => new RecognitionCardFilter(HabitatFilterKey(item.Habitat), item.Habitat,
                item.Count, false, true, recognitionCardFilterKey == HabitatFilterKey(item.Habitat),
                UnknownQualityBrush, UnknownQualityBrush,
                maxHabitatCount == 0 ? 0 : Math.Max(3, HabitatBarMaximumWidth * item.Count / maxHabitatCount),
                item.HasShimmer))
            .OrderBy(item => item.Label == "未收录")
            .ThenByDescending(item => item.Count)
            .ThenBy(item => item.Label, StringComparer.CurrentCulture)
            .ToArray();

        recognitionFishCards = fish
            .Where(MatchesSelectedRecognitionFilter)
            .OrderByDescending(CurrentCount)
            .ThenBy(item => item.Name, StringComparer.CurrentCulture)
            .Select(item =>
            {
                var brush = QualityBrush(item.Quality);
                return new RecognitionFishCard(item.Name, CurrentCount(item), item.Habitats,
                    item.Quality, brush,
                    item.Quality == "白色" ? WhiteQualityOutlineBrush : brush,
                    item.HasShimmer);
            })
            .ToArray();
    }

    private bool FilterExists(string filterKey) =>
        filterKey == AllFishFilterKey ||
        recognitionFishData.Any(item =>
            filterKey == QualityFilterKey(item.Quality) ||
            item.Habitats.Any(habitat => filterKey == HabitatFilterKey(habitat)));

    private bool MatchesSelectedRecognitionFilter(RecognitionFishData fish) =>
        recognitionCardFilterKey == AllFishFilterKey ||
        recognitionCardFilterKey == QualityFilterKey(fish.Quality) ||
        fish.Habitats.Any(habitat => recognitionCardFilterKey == HabitatFilterKey(habitat));

    private int CurrentCount(RecognitionFishData fish) =>
        recognitionCumulativeScope ? fish.TotalCount : fish.RunCount;

    private static string QualityFilterKey(string quality) => $"quality:{quality}";
    private static string HabitatFilterKey(string habitat) => $"habitat:{habitat}";

    private static string NormalizeQuality(string? quality)
    {
        var normalized = quality?.Trim() ?? "";
        if (normalized.Length == 1 && normalized is "金" or "紫" or "蓝" or "白")
            normalized += "色";
        return normalized;
    }

    private static string ShortQuality(string quality) =>
        quality.EndsWith('色') ? quality[..^1] : quality;

    private static Brush QualityBrush(string quality) => quality switch
    {
        "金色" => GoldQualityBrush,
        "紫色" => PurpleQualityBrush,
        "蓝色" => BlueQualityBrush,
        "白色" => WhiteQualityBrush,
        _ => UnknownQualityBrush
    };

    private static Brush CreateFrozenBrush(byte red, byte green, byte blue)
    {
        var brush = new SolidColorBrush(Color.FromRgb(red, green, blue));
        brush.Freeze();
        return brush;
    }

    private TimeSpan? CurrentRecognitionRunDuration() =>
        recognitionRunStartedTimestamp is { } started
            ? Stopwatch.GetElapsedTime(started)
            : recognitionRunDuration;

    private TimeSpan? CurrentRecognitionDuration() =>
        recognitionStartedTimestamp is { } started
            ? (recognitionAccumulatedDuration ?? TimeSpan.Zero) + Stopwatch.GetElapsedTime(started)
            : recognitionAccumulatedDuration;

    private static string FormatRecognitionEfficiency(int count, TimeSpan? duration)
    {
        var hours = duration?.TotalHours ?? 0;
        var hourlyCount = hours <= 0 ? 0 : count / hours;
        return $"{hourlyCount.ToString("0.0", CultureInfo.CurrentCulture)} 条/小时";
    }

    private sealed record RecognitionFishData(string Name, int RunCount, int TotalCount,
        IReadOnlyList<string> Habitats, string Quality)
    {
        public bool HasShimmer { get; init; }
    }
}

internal sealed record RecognitionFishCard(
    string Name,
    int Count,
    IReadOnlyList<string> Habitats,
    string Quality,
    Brush QualityBrush,
    Brush QualityOutlineBrush,
    bool HasShimmer);

internal sealed record RecognitionCardFilter(
    string Key,
    string Label,
    int Count,
    bool IsQuality,
    bool IsHabitat,
    bool IsSelected,
    Brush MarkerBrush,
    Brush MarkerOutlineBrush,
    double BarWidth,
    bool HasShimmer);
