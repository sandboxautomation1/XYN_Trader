using System.Text.Json.Serialization;

namespace XYN_Trader.Models;

public sealed record Mt5PositionRiskRequest(
    [property: JsonPropertyName("positions")] IReadOnlyList<Mt5PositionRiskInput> Positions);

public sealed record Mt5PositionRiskInput(
    [property: JsonPropertyName("ticket")] long Ticket,
    [property: JsonPropertyName("symbol")] string Symbol,
    [property: JsonPropertyName("type")] string Type,
    [property: JsonPropertyName("volume")] decimal Volume,
    [property: JsonPropertyName("price_open")] decimal PriceOpen,
    [property: JsonPropertyName("stop_loss")] decimal StopLoss);

public sealed record Mt5PositionRiskResponse(
    [property: JsonPropertyName("account_balance")] decimal AccountBalance,
    [property: JsonPropertyName("account_equity")] decimal AccountEquity,
    [property: JsonPropertyName("margin_free")] decimal MarginFree,
    [property: JsonPropertyName("account_currency")] string AccountCurrency,
    [property: JsonPropertyName("total_open_risk")] decimal TotalOpenRisk,
    [property: JsonPropertyName("unprotected_positions")] int UnprotectedPositions,
    [property: JsonPropertyName("positions")] IReadOnlyList<Mt5PositionRiskItem> Positions,
    [property: JsonPropertyName("calculated_at_utc")] DateTimeOffset CalculatedAtUtc);

public sealed record Mt5PositionRiskItem(
    [property: JsonPropertyName("ticket")] long Ticket,
    [property: JsonPropertyName("risk_amount")] decimal? RiskAmount);
