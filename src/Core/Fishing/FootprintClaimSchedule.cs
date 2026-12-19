namespace XXB.Core.Fishing;

public static class FootprintClaimSchedule
{
    public static DateTime NextOccurrence(DateTime localNow, TimeOnly dailyTime)
    {
        var today = localNow.Date.Add(dailyTime.ToTimeSpan());
        return localNow <= today ? today : today.AddDays(1);
    }
}
