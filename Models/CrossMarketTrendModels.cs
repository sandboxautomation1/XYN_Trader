namespace XYN_Trader.Models;

public sealed record CrossMarketTrendReading(
    string Symbol,
    string Timeframe,
    decimal Price,
    double Ema20,
    double Ema50,
    DateTimeOffset UpdatedAtUtc,
    string Source = "MT5",
    string? SeriesId = null);

public sealed record CrossMarketTrendContext(
    CrossMarketTrendReading? DollarIndex,
    string? DollarIndexUnavailableReason,
    CrossMarketTrendReading? TreasuryYield,
    string? TreasuryYieldUnavailableReason);
