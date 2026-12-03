namespace XYN_Trader.Models;

public enum TrendConditionStatus
{
    Confirmed,
    NotConfirmed,
    Pending,
    Unavailable
}

public sealed record TrendCondition(
    string Title,
    TrendConditionStatus Status,
    string Detail);

public sealed record BearishTrendAssessment(
    string Timeframe,
    DateTimeOffset UpdatedAtUtc,
    decimal Price,
    IReadOnlyList<TrendCondition> Conditions)
{
    public const int CoreConditionCount = 7;

    public int ConfirmedCount => Conditions.Count(condition => condition.Status == TrendConditionStatus.Confirmed);

    public bool IsConfirmed => Conditions.Count == CoreConditionCount + 1 &&
        Conditions.Take(CoreConditionCount).All(condition => condition.Status == TrendConditionStatus.Confirmed);
}
