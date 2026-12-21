namespace XYN_Trader.Services;

public static class TelegramSignalText
{
    public static string Normalize(string text) => text
        .Replace(@"\*", "*", StringComparison.Ordinal)
        .Replace("\\\r\n", "\r\n", StringComparison.Ordinal)
        .Replace("\\\n", "\n", StringComparison.Ordinal);
}
