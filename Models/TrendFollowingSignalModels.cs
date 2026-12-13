namespace XYN_Trader.Models;

public sealed record TrendSignalCheck(string Title, bool Passed, string Detail);

public sealed record TrendSignalLevel(string Label, decimal Price, string Source, bool InConfluence = false);

public sealed record TrendFollowingSignal(
    string Symbol,
    string Timeframe,
    DateTimeOffset GeneratedAtUtc,
    DateTimeOffset? SignalCandleClosedAtUtc,
    string Direction,
    string TrendBias,
    bool HasSetup,
    string SetupType,
    decimal? Entry,
    decimal? StopLoss,
    decimal? TakeProfit,
    decimal? RiskDistance,
    decimal? Atr14,
    decimal? Atr22,
    decimal? Adx14,
    decimal? PlusDi,
    decimal? MinusDi,
    decimal RiskPercent,
    int MaxOpenPositionsPerDirection,
    decimal? TrendZoneLow,
    decimal? TrendZoneHigh,
    decimal? ChandelierReference,
    IReadOnlyList<TrendSignalLevel> ProjectionLevels,
    IReadOnlyList<TrendSignalCheck> Checks,
    bool EntryAllowed,
    IReadOnlyList<string> EntryBlockReasons,
    string Message,
    decimal? SuggestedVolumeLots = null,
    decimal? TargetRiskAmount = null,
    string? AccountCurrency = null,
    string? LotSizingMessage = null);
