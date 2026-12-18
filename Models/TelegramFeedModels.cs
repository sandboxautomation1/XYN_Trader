namespace XYN_Trader.Models;

public sealed record TelegramFeedSnapshot(
    bool IsConfigured,
    bool IsConnected,
    string Status,
    string Message,
    string? PendingInputKey,
    string? PendingInputLabel,
    bool PendingInputIsSecret,
    IReadOnlyList<TelegramChannelPost> Posts)
{
    public static TelegramFeedSnapshot NotConfigured { get; } = new(
        false,
        false,
        "not-configured",
        "Попълнете Telegram API настройките и поне едно ChannelId в appsettings.json.",
        null,
        null,
        false,
        []);
}

public sealed record TelegramChannelPost(
    string Key,
    long ChannelId,
    string ChannelTitle,
    int MessageId,
    DateTimeOffset PostedAtUtc,
    string Text)
{
    public long? Mt5Ticket { get; init; }
}
