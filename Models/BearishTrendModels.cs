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
    public int ConfirmedCount => Conditions.Count(condition => condition.Status == TrendConditionStatus.Confirmed);

    public bool IsConfirmed => Conditions.Count == 7 &&
        Conditions.All(condition => condition.Status == TrendConditionStatus.Confirmed);
}
