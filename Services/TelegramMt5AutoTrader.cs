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
    private readonly AccountSettingsService _accountSettings;
    private readonly Mt5MarketDataProvider _marketProvider;
    private readonly AutomaticMt5OrderJournal _journal;

    public TelegramMt5AutoTrader(
        IHttpClientFactory httpClientFactory,
        IConfiguration configuration,
        AccountSettingsService accountSettings,
        Mt5MarketDataProvider marketProvider,
        ILogger<TelegramMt5AutoTrader> logger,
        AutomaticMt5OrderJournal journal)
    {
        _httpClientFactory = httpClientFactory;
        _accountSettings = accountSettings;
        _marketProvider = marketProvider;
        _logger = logger;
        _journal = journal;
        _symbol = string.IsNullOrWhiteSpace(configuration["MT5Bridge:Symbol"])
            ? "XAUUSD"
            : configuration["MT5Bridge:Symbol"]!.Trim();
    }

    public async Task<long?> TryOpenPositionAsync(TelegramChannelPost post)
    {
        if (_accountSettings.RiskPercent is not { } riskPercent)
        {
            _logger.LogWarning("Telegram auto trading is disabled until an account risk percentage is saved.");
            return null;
        }

        if (!TryReadOrderLevels(post.Text, out var side, out var stopLoss, out var takeProfit))
        {
            _logger.LogWarning("Telegram post {PostKey} passed the display filter but its trade levels could not be parsed.", post.Key);
            return null;
        }

        try
        {
            var tick = await _marketProvider.GetLatestTickAsync(_symbol);
            var entry = side == "BUY" ? tick.Tick?.Ask : tick.Tick?.Bid;
            if (!tick.Available || tick.Freshness != MarketFreshness.Fresh || entry is null or <= 0m)
            {
                _logger.LogWarning("Skipping Telegram post {PostKey}: a fresh MT5 quote is unavailable.", post.Key);
                return null;
            }

            var calculationRequest = new SignalRiskCalculatorRequest(riskPercent, 0.01m,
            [new SignalRiskCalculatorSignal(post.Key, _symbol, side, entry.Value, stopLoss,
                takeProfit, takeProfit, takeProfit)]);
            using var calculationResponse = await _httpClientFactory.CreateClient("TelegramAutoTrade")
                .PostAsJsonAsync("signal-calculator", calculationRequest);
            if (!calculationResponse.IsSuccessStatusCode)
            {
                _logger.LogWarning("MT5 risk calculation failed for {PostKey}: HTTP {StatusCode}.",
                    post.Key, (int)calculationResponse.StatusCode);
                return null;
            }

            var calculation = await calculationResponse.Content.ReadFromJsonAsync<SignalRiskCalculatorResponse>();
            var result = calculation?.Results.FirstOrDefault(item => item.SignalId == post.Key);
            if (calculation?.RiskPercent != riskPercent || result is null ||
                result.Status != "calculated" || result.VolumeLots <= 0m)
            {
                _logger.LogWarning("Skipping Telegram post {PostKey}: MT5 could not calculate an executable volume.", post.Key);
                return null;
            }

            var volume = result.VolumeLots;
            var order = new MarketOrderRequest(_symbol, side, volume, stopLoss, takeProfit,
                $"TG:{post.MessageId}", TelegramMagicNumber);
            var journalOrder = new AutomaticMt5Order(Guid.NewGuid(), DateTimeOffset.UtcNow, post,
                _symbol, side, volume, stopLoss, takeProfit, "pending", null);
            _journal.Save(journalOrder);
            HttpResponseMessage response;
            try
            {
                response = await _httpClientFactory.CreateClient("TelegramAutoTrade")
                    .PostAsJsonAsync("order", order);
            }
            catch
            {
                _journal.Save(journalOrder with { Status = "unknown" });
                throw;
            }
            using var responseLifetime = response;

            if (!response.IsSuccessStatusCode)
            {
                _journal.Save(journalOrder with { Status = "rejected" });
                var responseBody = await response.Content.ReadAsStringAsync();
                _logger.LogError(
                    "MT5 rejected the Telegram order for post {PostKey}. HTTP {StatusCode}: {ResponseBody}",
                    post.Key,
                    (int)response.StatusCode,
                    responseBody);
                return null;
            }

            MarketOrderReceipt? receipt;
            try
            {
                receipt = await response.Content.ReadFromJsonAsync<MarketOrderReceipt>();
            }
            catch
            {
                _journal.Save(journalOrder with { Status = "unknown" });
                throw;
            }
            if (receipt is null ||
                receipt.Ticket <= 0 ||
                !string.Equals(receipt.Status, "ok", StringComparison.OrdinalIgnoreCase))
            {
                _journal.Save(journalOrder with { Status = "unknown" });
                _logger.LogError("MT5 returned an invalid order receipt for Telegram post {PostKey}.", post.Key);
                return null;
            }

            _journal.Save(journalOrder with { Status = "accepted", Ticket = receipt.Ticket });

            _logger.LogInformation(
                "Opened MT5 {Side} {Symbol} position for Telegram post {PostKey}, volume {Volume}, ticket {Ticket}.",
                side,
                _symbol,
                post.Key,
                volume,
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
