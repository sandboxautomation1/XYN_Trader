namespace XYN_Trader.Models;

public sealed record BullishTrendAssessment(
    string Timeframe,
    DateTimeOffset UpdatedAtUtc,
    decimal Price,
    IReadOnlyList<TrendCondition> Conditions)
{
    public const int CoreConditionCount = 4;

    public int ConfirmedCount => Conditions.Count(condition => condition.Status == TrendConditionStatus.Confirmed);

    public int ConfirmedCoreCount => Conditions
        .Take(CoreConditionCount)
        .Count(condition => condition.Status == TrendConditionStatus.Confirmed);

    public bool IsConfirmed => Conditions.Count == 7 &&
        Conditions.Take(CoreConditionCount).All(condition => condition.Status == TrendConditionStatus.Confirmed);
}
