namespace XYN_Trader.Services;

public sealed record AutomaticMt5RiskPolicy(
    decimal MaxRiskPercentPerSignal,
    decimal MaxOpenExposurePercent,
    decimal DailyLossLimitPercent,
    decimal DrawdownReducePercent,
    decimal DrawdownStopPercent,
    int MaxPositionsPerSignal,
    int NewsWindowMinutesBefore,
    int NewsWindowMinutesAfter,
    decimal NewsRiskMultiplier,
    decimal MinimumFreeMarginPercent,
    decimal MaxSlippagePoints,
    string DailyResetTimeZone,
    int DailyResetHour,
    int DailyResetMinute,
    string RiskBasis,
    decimal PnlReferenceLots,
    decimal BreakEvenAtR,
    string NewsMode)
{
    public static AutomaticMt5RiskPolicy FromConfiguration(IConfiguration configuration) => new(
        ReadDecimal(configuration, "AutoTradeRisk:MaxRiskPercentPerSignal", 1m),
        ReadDecimal(configuration, "AutoTradeRisk:MaxOpenExposurePercent", 1.5m),
        ReadDecimal(configuration, "AutoTradeRisk:DailyLossLimitPercent", 2m),
        ReadDecimal(configuration, "AutoTradeRisk:DrawdownReducePercent", 5m),
        ReadDecimal(configuration, "AutoTradeRisk:DrawdownStopPercent", 10m),
        ReadInt(configuration, "AutoTradeRisk:MaxPositionsPerSignal", 5),
        ReadInt(configuration, "AutoTradeRisk:NewsWindowMinutesBefore", 15),
        ReadInt(configuration, "AutoTradeRisk:NewsWindowMinutesAfter", 15),
        ReadDecimal(configuration, "AutoTradeRisk:NewsRiskMultiplier", 0.5m),
        ReadDecimal(configuration, "AutoTradeRisk:MinimumFreeMarginPercent", 20m),
        ReadDecimal(configuration, "AutoTradeRisk:MaxSlippagePoints", 20m),
        configuration["AutoTradeRisk:DailyResetTimeZone"]?.Trim() is { Length: > 0 } timezone ? timezone : "UTC",
        ReadInt(configuration, "AutoTradeRisk:DailyResetHour", 0),
        ReadInt(configuration, "AutoTradeRisk:DailyResetMinute", 0),
        configuration["AutoTradeRisk:RiskBasis"]?.Trim() is { Length: > 0 } riskBasis ? riskBasis : "Balance",
        ReadDecimal(configuration, "AutoTradeRisk:PnlReferenceLots", 0.01m),
        ReadDecimal(configuration, "AutoTradeRisk:BreakEvenAtR", 1m),
        configuration["AutoTradeRisk:NewsMode"]?.Trim() is { Length: > 0 } newsMode ? newsMode : "Reduce");

    public string? Validate()
    {
        if (MaxRiskPercentPerSignal is <= 0m or > 100m || MaxOpenExposurePercent is <= 0m or > 100m ||
            DailyLossLimitPercent is <= 0m or > 100m || DrawdownReducePercent < 0m ||
            DrawdownStopPercent <= DrawdownReducePercent || DrawdownStopPercent > 100m ||
            MaxPositionsPerSignal is < 1 or > 5 || NewsWindowMinutesBefore is < 0 or > 1440 ||
            NewsWindowMinutesAfter is < 0 or > 1440 || NewsRiskMultiplier is <= 0m or > 1m ||
            MinimumFreeMarginPercent is < 0m or > 100m || MaxSlippagePoints is < 0m or > 100000m ||
            DailyResetHour is < 0 or > 23 || DailyResetMinute is < 0 or > 59 || PnlReferenceLots is < 0.01m or > 1000m ||
            BreakEvenAtR is <= 0m or > 20m ||
            string.IsNullOrWhiteSpace(DailyResetTimeZone) ||
            !(string.Equals(RiskBasis, "Balance", StringComparison.OrdinalIgnoreCase) ||
              string.Equals(RiskBasis, "Equity", StringComparison.OrdinalIgnoreCase)) ||
            !(string.Equals(NewsMode, "Reduce", StringComparison.OrdinalIgnoreCase) ||
              string.Equals(NewsMode, "Block", StringComparison.OrdinalIgnoreCase)))
        {
            return "Настройките AutoTradeRisk са невалидни.";
        }

        try
        {
            _ = TimeZoneInfo.FindSystemTimeZoneById(DailyResetTimeZone);
        }
        catch (TimeZoneNotFoundException)
        {
            return $"Часовата зона за дневното нулиране не е разпозната: {DailyResetTimeZone}.";
        }
        catch (InvalidTimeZoneException)
        {
            return $"Часовата зона за дневното нулиране е невалидна: {DailyResetTimeZone}.";
        }

        return null;
    }

    private static decimal ReadDecimal(IConfiguration configuration, string key, decimal fallback) =>
        decimal.TryParse(configuration[key], System.Globalization.NumberStyles.Number,
            System.Globalization.CultureInfo.InvariantCulture, out var value) ? value : fallback;

    private static int ReadInt(IConfiguration configuration, string key, int fallback) =>
        int.TryParse(configuration[key], System.Globalization.NumberStyles.Integer,
            System.Globalization.CultureInfo.InvariantCulture, out var value) ? value : fallback;
}
