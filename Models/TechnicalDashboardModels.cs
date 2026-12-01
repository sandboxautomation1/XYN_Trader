namespace XYN_Trader.Models;

public enum TechnicalSignal
{
    Buy,
    Sell,
    StrongBuy,
    StrongSell,
    Neutral,
    Unavailable
}

public sealed record SignalCount(int Buy, int Sell, int Neutral)
{
    public int Total => Buy + Sell + Neutral;
}

public sealed record MovingAverageReading(
    int Period,
    double? Simple,
    TechnicalSignal SimpleSignal,
    double? Exponential,
    TechnicalSignal ExponentialSignal);

public sealed record TechnicalIndicatorReading(
    string Name,
    double? Value,
    string Format,
    TechnicalSignal Signal,
    string? Note = null);

public sealed record PivotPointRow(
    string Name,
    double? Classic,
    double? Woodies,
    double? Camarilla,
    double? DeMarks,
    double? Fibonacci);

public sealed record TechnicalDashboardSnapshot(
    string Symbol,
    string Timeframe,
    DateTimeOffset UpdatedAtUtc,
    int Score,
    TechnicalSignal OverallSignal,
    SignalCount MovingAverageSummary,
    SignalCount IndicatorSummary,
    SignalCount TotalSummary,
    IReadOnlyList<MovingAverageReading> MovingAverages,
    IReadOnlyList<TechnicalIndicatorReading> Indicators,
    IReadOnlyList<PivotPointRow> PivotPoints,
    string? PivotWarning);

public sealed record TechnicalDashboardResult(
    string Source,
    MarketFreshness Freshness,
    DateTimeOffset? ReceivedAtUtc,
    TechnicalDashboardSnapshot Dashboard);
