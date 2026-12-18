using System.Globalization;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.RegularExpressions;
using XYN_Trader.Models;

namespace XYN_Trader.Services;

public sealed class TelegramMt5AutoTrader
{
    private const int TelegramMagicNumber = 234567;
    private static readonly Regex DirectionPattern = CreatePattern(@"\b(?<side>BUY|SELL)\b");
    private static readonly Regex StopLossPattern = CreatePattern(@"\bSL\s*:\s*\*?\s*(?<price>\d+(?:[.,]\d+)?)");
    private static readonly Regex TakeProfitPattern = CreatePattern(@"\bTP\s*1\s*:\s*\*?\s*(?<price>\d+(?:[.,]\d+)?)");

    private readonly IHttpClientFactory _httpClientFactory;
    private readonly ILogger<TelegramMt5AutoTrader> _logger;
    private readonly string _symbol;
    private readonly decimal _volume;

    public TelegramMt5AutoTrader(
        IHttpClientFactory httpClientFactory,
        IConfiguration configuration,
        ILogger<TelegramMt5AutoTrader> logger)
    {
        _httpClientFactory = httpClientFactory;
        _logger = logger;
        _symbol = string.IsNullOrWhiteSpace(configuration["MT5Bridge:Symbol"])
            ? "XAUUSD"
            : configuration["MT5Bridge:Symbol"]!.Trim();
        _volume = decimal.TryParse(
                configuration["Telegram:AutoTradeVolume"],
                NumberStyles.AllowDecimalPoint,
                CultureInfo.InvariantCulture,
                out var volume) && volume > 0
            ? volume
            : 0;
    }

    public async Task<long?> TryOpenPositionAsync(TelegramChannelPost post)
    {
        if (_volume <= 0)
        {
            _logger.LogError("Telegram auto trading is disabled because Telegram:AutoTradeVolume is missing or invalid.");
            return null;
        }

        if (!TryReadOrderLevels(post.Text, out var side, out var stopLoss, out var takeProfit))
        {
            _logger.LogWarning("Telegram post {PostKey} passed the display filter but its trade levels could not be parsed.", post.Key);
            return null;
        }

        var order = new MarketOrderRequest(
            _symbol,
            side,
            _volume,
            stopLoss,
            takeProfit,
            $"TG:{post.MessageId}",
            TelegramMagicNumber);

        try
        {
            using var response = await _httpClientFactory
                .CreateClient("TelegramAutoTrade")
                .PostAsJsonAsync("order", order);

            if (!response.IsSuccessStatusCode)
            {
                var responseBody = await response.Content.ReadAsStringAsync();
                _logger.LogError(
                    "MT5 rejected the Telegram order for post {PostKey}. HTTP {StatusCode}: {ResponseBody}",
                    post.Key,
                    (int)response.StatusCode,
                    responseBody);
                return null;
            }

            var receipt = await response.Content.ReadFromJsonAsync<MarketOrderReceipt>();
            if (receipt is null ||
                receipt.Ticket <= 0 ||
                !string.Equals(receipt.Status, "ok", StringComparison.OrdinalIgnoreCase))
            {
                _logger.LogError("MT5 returned an invalid order receipt for Telegram post {PostKey}.", post.Key);
                return null;
            }

            _logger.LogInformation(
                "Opened MT5 {Side} {Symbol} position for Telegram post {PostKey}, volume {Volume}, ticket {Ticket}.",
                side,
                _symbol,
                post.Key,
                _volume,
                receipt.Ticket);
            return receipt.Ticket;
        }
        catch (Exception exception)
        {
            _logger.LogError(exception, "Failed to send the MT5 order for Telegram post {PostKey}.", post.Key);
            return null;
        }
    }

    private static bool TryReadOrderLevels(string text, out string side, out decimal stopLoss, out decimal takeProfit)
    {
        side = string.Empty;
        stopLoss = 0;
        takeProfit = 0;

        var directions = DirectionPattern.Matches(text);
        if (directions.Count != 1 ||
            !TryReadPrice(StopLossPattern.Match(text), out stopLoss) ||
            !TryReadPrice(TakeProfitPattern.Match(text), out takeProfit))
            return false;

        side = directions[0].Groups["side"].Value.ToUpperInvariant();
        return true;
    }

    private static bool TryReadPrice(Match match, out decimal price)
    {
        price = 0;
        if (!match.Success)
            return false;

        var normalizedPrice = match.Groups["price"].Value.Replace(',', '.');
        return decimal.TryParse(
                   normalizedPrice,
                   NumberStyles.AllowDecimalPoint,
                   CultureInfo.InvariantCulture,
                   out price) &&
               price > 0;
    }

    private static Regex CreatePattern(string pattern) => new(
        pattern,
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled,
        TimeSpan.FromMilliseconds(100));

    private sealed record MarketOrderRequest(
        string Symbol,
        string Type,
        decimal Volume,
        decimal Sl,
        decimal Tp,
        string Comment,
        int Magic);

    private sealed record MarketOrderReceipt(string Status, long Ticket);
}
