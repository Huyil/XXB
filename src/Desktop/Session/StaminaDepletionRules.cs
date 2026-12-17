using XXB.Windows.Ocr;

namespace XXB.Desktop.Session;

internal static class StaminaDepletionRules
{
    internal static HsvOcrOptions HsvOptions { get; } = new(
        HueMinimum: 8,
        HueMaximum: 18,
        SaturationMinimum: 110,
        SaturationMaximum: 255,
        ValueMinimum: 130,
        ValueMaximum: 255);

    internal static HsvOcrOptions FishingHsvOptions { get; } = HsvOptions with
    {
        MaximumMaskCoverageRatio = 0.5,
        UseMaskOnlyForRecognition = true
    };

    internal static bool IsFishingDepleted(IEnumerable<HsvOcrResult> results) =>
        HasDigit(results, "0");

    internal static bool IsWoodDepleted(IEnumerable<HsvOcrResult> results) =>
        HasDigit(results, "2") || HasDigit(results, "1") || HasDigit(results, "0");

    private static bool HasDigit(IEnumerable<HsvOcrResult> results, string digit) =>
        results.Any(result => string.Equals(result.Text.Trim(), digit, StringComparison.Ordinal));
}
