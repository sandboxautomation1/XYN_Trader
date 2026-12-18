namespace XYN_Trader.Models;

public sealed record MethodologySignalTarget(string Label, decimal Price, string Source);

public sealed record MethodologySignalCheck(string Title, bool Passed, string Detail);

public sealed record MethodologySignal(
    string Symbol,
    string Timeframe,
    DateTimeOffset GeneratedAtUtc,
    DateTimeOffset? SignalCandleClosedAtUtc,
    string Direction,
    string TrendBias,
    bool HasSetup,
    string SetupType,
    decimal? EntryLow,
    decimal? EntryHigh,
    decimal? StopLoss,
    IReadOnlyList<MethodologySignalTarget> TakeProfits,
    IReadOnlyList<MethodologySignalCheck> Checks,
    string Message);
