namespace XYN_Trader.Models;

public sealed record SetupCheckTrend(
    string Timeframe,
    string Direction,
    string Summary,
    int ConfirmedHighCount,
    int ConfirmedLowCount,
    DateTimeOffset? UpdatedAtUtc);

public sealed record SetupCheckPoint(
    DateTimeOffset TimeUtc,
    decimal Price,
    string Label,
    string Direction,
    bool IsSignal = false);

public sealed record SetupCheckLine(
    string Label,
    DateTimeOffset StartUtc,
    decimal StartPrice,
    DateTimeOffset EndUtc,
    decimal EndPrice,
    string Color,
    string Style = "solid");

public sealed record SetupCheckPattern(
    string Id,
    string Name,
    string Direction,
    string Status,
    string Summary,
    DateTimeOffset StartUtc,
    DateTimeOffset SignalUtc,
    decimal? BoundaryPrice,
    decimal? InvalidationPrice,
    bool RetestConfirmed,
    IReadOnlyList<SetupCheckPoint> Points,
    IReadOnlyList<SetupCheckLine> Lines);

public sealed record SetupCheckLevel(
    string Name,
    string Kind,
    decimal Price,
    bool IsNear);

public sealed record SetupCheckItem(
    string Name,
    string Status,
    string Detail);

public sealed record SetupCheckRiskPlan(
    string Direction,
    decimal? Entry,
    decimal? StopLoss,
    decimal? TakeProfit,
    decimal? StopDistance,
    decimal? RewardRisk,
    decimal RiskPercent,
    bool IsValid,
    string Summary);

public sealed record SetupCheckContext(
    bool IsAvailable,
    bool CalendarAvailable,
    bool CalendarStale,
    bool ImportantEventSoon,
    string CalendarSummary,
    DateTimeOffset? ImportantEventAtUtc,
    string? ImportantEventTitle,
    CrossMarketTrendReading? DollarIndex,
    CrossMarketTrendReading? TreasuryYield,
    string MacroTone,
    string MacroSummary,
    string MomentumDirection,
    string MomentumSummary,
    string NewsRisk,
    int NewsRiskScore,
    string NewsSummary);

public sealed record SetupCheckReport(
    DateTimeOffset GeneratedAtUtc,
    string Symbol,
    string Timeframe,
    string DataSource,
    string Freshness,
    bool IsMarketAvailable,
    int ClosedCandleCount,
    decimal? CurrentPrice,
    SetupCheckTrend H4Trend,
    SetupCheckTrend D1Trend,
    IReadOnlyList<Candle> Candles,
    IReadOnlyList<SetupCheckPattern> Patterns,
    IReadOnlyList<SetupCheckLevel> Levels,
    IReadOnlyList<SetupCheckItem> Checks,
    SetupCheckContext Context,
    SetupCheckRiskPlan Risk,
    bool IsTradeReady,
    string Decision,
    string DecisionReason);
