using System.Text.Json.Serialization;

namespace XYN_Trader.Models;

public sealed record MarketOrderRequest(
    [property: JsonPropertyName("symbol")] string Symbol,
    [property: JsonPropertyName("type")] string Type,
    [property: JsonPropertyName("volume")] decimal Volume,
    [property: JsonPropertyName("sl")] decimal StopLoss,
    [property: JsonPropertyName("tp")] decimal TakeProfit,
    [property: JsonPropertyName("comment")] string Comment,
    [property: JsonPropertyName("magic")] long Magic = 123456);

public sealed record MarketOrderReceipt(
    [property: JsonPropertyName("ticket")] long Ticket);

public sealed record MarketOrderResult(bool Succeeded, long? Ticket, string Message);

public sealed record PendingOrderRequest(
    [property: JsonPropertyName("symbol")] string Symbol,
    [property: JsonPropertyName("order_type")] string OrderType,
    [property: JsonPropertyName("volume")] decimal Volume,
    [property: JsonPropertyName("entry_price")] decimal EntryPrice,
    [property: JsonPropertyName("stop_loss")] decimal StopLoss,
    [property: JsonPropertyName("take_profit")] decimal TakeProfit,
    [property: JsonPropertyName("signal_id")] string SignalId,
    [property: JsonPropertyName("expires_at")] DateTimeOffset? ExpiresAt);

public sealed record PendingOrderReceipt(
    [property: JsonPropertyName("ticket")] long Ticket,
    [property: JsonPropertyName("state")] string State,
    [property: JsonPropertyName("order_type")] string OrderType,
    [property: JsonPropertyName("price")] decimal Price,
    [property: JsonPropertyName("expires_at")] DateTimeOffset? ExpiresAt,
    [property: JsonPropertyName("existing")] bool Existing);

public sealed record PendingOrderResult(
    bool Succeeded,
    long? Ticket,
    string State,
    decimal? EntryPrice,
    DateTimeOffset? ExpiresAt,
    bool Existing,
    string Message);
