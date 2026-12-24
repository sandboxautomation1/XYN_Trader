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
    private static readonly Regex TakeProfitPattern = CreatePattern(@"\bTP\s*(?<index>[1-9]\d*)\s*:\s*\*?\s*(?<price>\d+(?:[.,]\d+)?)");
    private static readonly Regex TakeProfitLabelPattern = CreatePattern(@"\bTP\s*[1-9]\d*\s*:");
    private readonly IHttpClientFactory _httpClientFactory;
    private readonly ILogger<TelegramMt5AutoTrader> _logger;
    private readonly string _symbol;
    private readonly AccountSettingsService _accountSettings;
    private readonly Mt5MarketDataProvider _marketProvider;
    private readonly AutomaticMt5OrderJournal _journal;
    private readonly AutomaticMt5ActionLog _actionLog;
    private readonly PublicationOrderStatusService _statuses;

    public TelegramMt5AutoTrader(
        IHttpClientFactory httpClientFactory, IConfiguration configuration,
        AccountSettingsService accountSettings, Mt5MarketDataProvider marketProvider,
        ILogger<TelegramMt5AutoTrader> logger, AutomaticMt5OrderJournal journal,
        AutomaticMt5ActionLog actionLog, PublicationOrderStatusService statuses)
    {
        _httpClientFactory = httpClientFactory;
        _accountSettings = accountSettings;
        _marketProvider = marketProvider;
        _logger = logger;
        _journal = journal;
        _actionLog = actionLog;
        _statuses = statuses;
        _symbol = string.IsNullOrWhiteSpace(configuration["MT5Bridge:Symbol"])
            ? "XAUUSD" : configuration["MT5Bridge:Symbol"]!.Trim();
    }

    public async Task<long?> TryOpenPositionAsync(TelegramChannelPost post, bool manual = false)
    {
        _actionLog.Write("processing_started", post, manual, new { post.ChannelId, post.MessageId, existingTicket = post.Mt5Ticket });
        if (post.Mt5Ticket is not null || _journal.HasOrder(post.Key))
        {
            _actionLog.Write("processing_skipped_duplicate", post, manual,
                new { reason = post.Mt5Ticket is not null ? "source_has_ticket" : "order_already_journaled", ticket = post.Mt5Ticket });
            return null;
        }
        if (_accountSettings.RiskPercent is not { } riskPercent)
        {
            SetStatus(post, manual, "skipped", "Няма запазен процент риск в „Акаунт“.");
            return null;
        }
        if (!TryReadTargets(post.Text, out var side, out var stopLoss, out var targets, out var reason))
        {
            SetStatus(post, manual, "skipped", reason);
            return null;
        }

        var stage = "Получаване на MT5 котировка";
        SetStatus(post, manual, "processing", stage + "…");
        try
        {
            _actionLog.Write("quote_request_started", post, manual, new { symbol = _symbol });
            var tick = await _marketProvider.GetLatestTickAsync(_symbol);
            var entry = side == "BUY" ? tick.Tick?.Ask : tick.Tick?.Bid;
            _actionLog.Write("quote_request_completed", post, manual, new
            {
                tick.Available,
                freshness = tick.Freshness.ToString(),
                bid = tick.Tick?.Bid,
                ask = tick.Tick?.Ask,
                entry,
                message = tick.Message
            });
            if (!tick.Available || tick.Freshness != MarketFreshness.Fresh || entry is null or <= 0m)
            {
                SetStatus(post, manual, "skipped", tick.Message ?? "Няма актуална валидна MT5 котировка.");
                return null;
            }

            var price = entry.Value;
            var firstTarget = targets[0];
            var quoteSide = side == "BUY" ? "ASK" : "BID";
            if (side == "BUY" ? price <= stopLoss : price >= stopLoss)
            {
                SetStatus(post, manual, "skipped",
                    $"{side}: текущата {quoteSide} цена {price:0.#####} е от неправилната страна на SL {stopLoss:0.#####}.");
                return null;
            }
            if (side == "BUY" ? price >= firstTarget.Price : price <= firstTarget.Price)
            {
                SetStatus(post, manual, "skipped",
                    $"{side}: текущата {quoteSide} цена {price:0.#####} е достигнала или преминала TP{firstTarget.Index} {firstTarget.Price:0.#####}.");
                return null;
            }

            stage = "Изчисляване на обема според риска";
            var request = new SignalRiskCalculatorRequest(riskPercent, 0.01m,
                [new SignalRiskCalculatorSignal(post.Key, _symbol, side, entry.Value, stopLoss,
                    targets[0].Price, targets[Math.Min(1, targets.Count - 1)].Price, targets[Math.Min(2, targets.Count - 1)].Price)]);
            _actionLog.Write("risk_calculation_request_started", post, manual, request);
            using var calculationResponse = await _httpClientFactory.CreateClient("TelegramAutoTrade")
                .PostAsJsonAsync("signal-calculator", request);
            if (!calculationResponse.IsSuccessStatusCode)
            {
                var calculationFailure = $"Изчислението на риска е неуспешно (HTTP {(int)calculationResponse.StatusCode}).";
                _actionLog.Write("risk_calculation_request_failed", post, manual,
                    new { httpStatus = (int)calculationResponse.StatusCode, reason = calculationFailure });
                SetStatus(post, manual, "skipped", calculationFailure);
                return null;
            }
            var calculation = await calculationResponse.Content.ReadFromJsonAsync<SignalRiskCalculatorResponse>();
            var result = calculation?.Results.FirstOrDefault(item => item.SignalId == post.Key);
            _actionLog.Write("risk_calculation_request_completed", post, manual, new
            {
                httpStatus = (int)calculationResponse.StatusCode,
                returnedRiskPercent = calculation?.RiskPercent,
                resultStatus = result?.Status,
                volumeLots = result?.VolumeLots,
                volumeMin = result?.VolumeMin,
                volumeStep = result?.VolumeStep,
                hedgingEnabled = calculation?.HedgingEnabled,
                resultMessage = result?.Message
            });
            if (calculation?.RiskPercent != riskPercent || result is null ||
                result.Status != "calculated" || result.VolumeLots <= 0m)
            {
                SetStatus(post, manual, "skipped", result?.Message ?? "MT5 не върна валиден изчислен обем.");
                return null;
            }

            var positionCount = targets.Count;
            if (positionCount > 1 && result.VolumeMin is > 0m && result.VolumeStep is > 0m)
            {
                var availableSteps = decimal.Floor(result.VolumeLots / result.VolumeStep.Value);
                var minimumSteps = decimal.Ceiling(result.VolumeMin.Value / result.VolumeStep.Value);
                positionCount = (int)Math.Min(positionCount, decimal.Floor(availableSteps / minimumSteps));
            }
            if (positionCount < 1)
            {
                SetStatus(post, manual, "skipped", "Обемът е под минималния лот на брокера.");
                return null;
            }
            if (positionCount > 1 && calculation.HedgingEnabled != true)
            {
                SetStatus(post, manual, "skipped", "За отделни позиции по TP е необходима потвърдена MT5 hedging сметка.");
                return null;
            }
            if (!TrySplitVolume(result.VolumeLots, positionCount, result.VolumeMin, result.VolumeStep,
                    out var volumes, out reason))
            {
                SetStatus(post, manual, "skipped", reason);
                return null;
            }
            _actionLog.Write("order_plan_created", post, manual, new
            {
                symbol = _symbol,
                side,
                entry,
                stopLoss,
                targetCount = targets.Count,
                positionCount,
                volumes,
                takeProfits = targets.Take(positionCount).Select(target => new { target.Index, target.Price })
            });

            var originalTargetCount = TakeProfitPattern.Matches(TelegramSignalText.Normalize(post.Text))
                .Select(match => int.Parse(match.Groups["index"].Value)).Max();
            var orders = targets.Take(positionCount).Select((target, index) => new AutomaticMt5Order(
                Guid.NewGuid(), DateTimeOffset.UtcNow, post, _symbol, side, volumes[index], stopLoss,
                target.Price, "pending", null, manual ? "manual" : "automatic", target.Index, originalTargetCount)).ToArray();
            if (!_journal.TryReserveGroup(orders))
            {
                _actionLog.Write("order_plan_reservation_failed", post, manual,
                    new { reason = "source_already_reserved", orderCount = orders.Length });
                return null;
            }
            _actionLog.Write("order_plan_reserved", post, manual,
                new { orderIds = orders.Select(order => order.Id), orderCount = orders.Length });

            stage = "Изпращане на заявките към MT5";
            SetStatus(post, manual, "pending", stage + "…");
            long? firstTicket = null;
            var accepted = 0;
            var rejected = 0;
            var rejectionDetails = new List<string>();
            var unknown = false;
            for (var index = 0; index < orders.Length; index++)
            {
                var order = orders[index];
                var (updated, detail) = await SendOrderAsync(order, manual);
                _journal.Save(updated);
                _actionLog.Write("order_journal_updated", post, manual,
                    new { order.Id, order.TakeProfitIndex, updated.Status, updated.Ticket, updated.Detail });
                if (updated.Status == "accepted")
                {
                    accepted++;
                    firstTicket ??= updated.Ticket;
                }
                else if (updated.Status == "rejected")
                {
                    rejected++;
                    rejectionDetails.Add($"TP{order.TakeProfitIndex}: {detail}");
                    _logger.LogWarning("TP{Index} for {Source} rejected: {Detail}", order.TakeProfitIndex, post.Key, detail);
                    // A smaller subsequent leg may still fit when volume steps are uneven.
                    if (detail.StartsWith("NO_MONEY:", StringComparison.Ordinal) &&
                        !orders.Skip(index + 1).Any(next => next.Volume < order.Volume))
                    {
                        for (var remaining = index + 1; remaining < orders.Length; remaining++)
                        {
                            _journal.Save(orders[remaining] with { Status = "not_sent", Detail = detail });
                            _actionLog.Write("order_not_sent", post, manual, new
                            {
                                orders[remaining].Id,
                                orders[remaining].TakeProfitIndex,
                                reason = detail
                            });
                        }
                        break;
                    }
                }
                else
                {
                    unknown = true;
                    for (var remaining = index + 1; remaining < orders.Length; remaining++)
                    {
                        _journal.Save(orders[remaining] with { Status = "not_sent" });
                        _actionLog.Write("order_not_sent", post, manual, new
                        {
                            orders[remaining].Id,
                            orders[remaining].TakeProfitIndex,
                            reason = "previous_order_result_unconfirmed"
                        });
                    }
                    break;
                }
            }
            var summary = $"Приети {accepted} от {targets.Count} позиции по TP.";
            var skippedTargets = Enumerable.Range(1, originalTargetCount)
                .Where(index => targets.All(target => target.Index != index)).ToArray();
            if (skippedTargets.Length > 0)
                summary += $" Пропуснати заради посоката: {string.Join(", ", skippedTargets.Select(index => $"TP{index}"))}.";
            if (positionCount < targets.Count)
                summary += $" Минималният лот позволява {positionCount} позиции при изчисления риск.";
            if (unknown)
                SetStatus(post, manual, "unknown", summary + " Има непотвърден резултат. Проверете MT5 преди нов опит.");
            else if (rejected > 0)
                SetStatus(post, manual, accepted > 0 ? "partial" : "rejected",
                    summary + $" Отхвърлени {rejected}. " + string.Join(" · ", rejectionDetails));
            else if (accepted < targets.Count || skippedTargets.Length > 0)
                SetStatus(post, manual, "partial", summary);
            else
                SetStatus(post, manual, "accepted", summary);
            _actionLog.Write("processing_completed", post, manual,
                new { accepted, rejected, unknown, targetCount = targets.Count, firstTicket });
            return firstTicket;
        }
        catch (Exception exception)
        {
            if (!_journal.HasOrder(post.Key))
                SetStatus(post, manual, "skipped", $"{stage} е неуспешно. Проверете връзката с MT5.");
            else
                SetStatus(post, manual, "unknown", "Обработката е прекъсната. Проверете заявките в MT5.");
            _actionLog.Write("processing_failed", post, manual,
                new { stage, exceptionType = exception.GetType().FullName, exception.Message });
            _logger.LogError(exception, "Failed to process MT5 orders for {Source}.", post.Key);
            return null;
        }
    }

    private async Task<(AutomaticMt5Order Order, string Detail)> SendOrderAsync(AutomaticMt5Order order, bool manual)
    {
        var source = order.Source;
        var prefix = source.ChannelId == 0 ? $"GD:{source.Key[^Math.Min(12, source.Key.Length)..]}" : $"TG:{source.MessageId}";
        var request = new MarketOrderRequest(order.Symbol, order.Side, order.Volume, order.StopLoss,
            order.TakeProfit, $"{prefix}:TP{order.TakeProfitIndex}", TelegramMagicNumber);
        _actionLog.Write("mt5_order_request_started", source, manual, new
        {
            order.Id,
            order.TakeProfitIndex,
            endpoint = "order",
            request.Symbol,
            request.Type,
            request.Volume,
            request.Sl,
            request.Tp,
            request.Comment,
            request.Magic
        });
        try
        {
            using var response = await _httpClientFactory.CreateClient("TelegramAutoTrade").PostAsJsonAsync("order", request);
            if (!response.IsSuccessStatusCode)
            {
                var error = ReadErrorDetail(await response.Content.ReadAsStringAsync());
                var detail = (int)response.StatusCode == 409 && error.StartsWith("NO_MONEY:", StringComparison.Ordinal)
                    ? error : $"HTTP {(int)response.StatusCode}: {error}";
                _actionLog.Write("mt5_order_request_rejected", source, manual, new
                {
                    order.Id,
                    order.TakeProfitIndex,
                    httpStatus = (int)response.StatusCode,
                    detail
                });
                return (order with { Status = "rejected", Detail = detail }, detail);
            }
            var receipt = await response.Content.ReadFromJsonAsync<MarketOrderReceipt>();
            if (receipt is null || receipt.Ticket <= 0 || !string.Equals(receipt.Status, "ok", StringComparison.OrdinalIgnoreCase))
            {
                _actionLog.Write("mt5_order_request_unconfirmed", source, manual, new
                {
                    order.Id,
                    order.TakeProfitIndex,
                    httpStatus = (int)response.StatusCode,
                    receiptStatus = receipt?.Status,
                    ticket = receipt?.Ticket
                });
                return (order with { Status = "unknown" }, "Invalid MT5 receipt.");
            }
            _actionLog.Write("mt5_order_request_accepted", source, manual, new
            {
                order.Id,
                order.TakeProfitIndex,
                httpStatus = (int)response.StatusCode,
                ticket = receipt.Ticket
            });
            return (order with { Status = "accepted", Ticket = receipt.Ticket }, "");
        }
        catch (Exception exception)
        {
            _actionLog.Write("mt5_order_request_unconfirmed", source, manual, new
            {
                order.Id,
                order.TakeProfitIndex,
                exceptionType = exception.GetType().FullName,
                exception.Message
            });
            _logger.LogError(exception, "Unconfirmed MT5 order TP{Index} for {Source}.", order.TakeProfitIndex, source.Key);
            return (order with { Status = "unknown" }, "No confirmed response.");
        }
    }

    private void SetStatus(TelegramChannelPost post, bool manual, string status, string reason)
    {
        _statuses.Set(post.Key, status, reason);
        _actionLog.Write("status_changed", post, manual, new { status, reason });
    }

    internal static bool TrySplitVolume(decimal total, int count, decimal? minimum, decimal? step,
        out decimal[] volumes, out string reason)
    {
        volumes = [];
        reason = string.Empty;
        if (count == 1) { volumes = [total]; return true; }
        if (minimum is null or <= 0m || step is null or <= 0m)
        {
            reason = "MT5 не върна минимален лот и стъпка за разделяне на обема.";
            return false;
        }
        var steps = decimal.Floor(total / step.Value);
        var minimumSteps = decimal.Ceiling(minimum.Value / step.Value);
        if (steps < minimumSteps * count)
        {
            reason = $"Общият обем {total} е недостатъчен за {count} позиции с минимален лот {minimum}.";
            return false;
        }
        var baseSteps = decimal.Floor(steps / count);
        var remainder = steps - baseSteps * count;
        volumes = Enumerable.Range(0, count)
            .Select(index => (baseSteps + (index >= count - remainder ? 1 : 0)) * step.Value).ToArray();
        return true;
    }

    internal static bool TryReadOrderLevels(string text, out string side, out decimal stopLoss, out decimal takeProfit, out string reason)
    {
        var valid = TryReadTargets(text, out side, out stopLoss, out var targets, out reason);
        takeProfit = valid ? targets[0].Price : 0;
        return valid;
    }

    internal readonly record struct TakeProfitTarget(int Index, decimal Price);

    internal static bool TryReadTargets(string text, out string side, out decimal stopLoss,
        out List<TakeProfitTarget> targets, out string reason)
    {
        text = TelegramSignalText.Normalize(text);
        side = string.Empty;
        stopLoss = 0;
        targets = [];
        reason = string.Empty;
        var directions = DirectionPattern.Matches(text).Select(match => match.Groups["side"].Value.ToUpperInvariant())
            .Distinct(StringComparer.Ordinal).ToArray();
        if (directions.Length != 1)
        {
            reason = directions.Length == 0 ? "Липсва посока BUY или SELL." : "Публикацията съдържа и BUY, и SELL.";
            return false;
        }
        side = directions[0];
        if (!TryReadPrice(StopLossPattern.Match(text), out stopLoss))
        {
            reason = "Липсва валидна цена за SL.";
            return false;
        }
        var indexed = new SortedDictionary<int, decimal>();
        if (TakeProfitLabelPattern.Matches(text).Count != TakeProfitPattern.Matches(text).Count)
        {
            reason = "Има TP без валидна цена.";
            return false;
        }
        foreach (Match match in TakeProfitPattern.Matches(text))
        {
            if (!int.TryParse(match.Groups["index"].Value, out var index) || !TryReadPrice(match, out var price) ||
                (indexed.TryGetValue(index, out var existing) && existing != price))
            {
                reason = "Има невалидни или противоречиви TP нива.";
                return false;
            }
            indexed[index] = price;
        }
        if (indexed.Count == 0 || indexed.Keys.Where((index, position) => index != position + 1).Any())
        {
            reason = "Необходими са последователни TP нива, започващи от TP1.";
            return false;
        }
        foreach (var (index, price) in indexed)
        {
            if (targets.Count > 0 && (side == "BUY" ? price <= targets[^1].Price : price >= targets[^1].Price))
                continue;
            targets.Add(new TakeProfitTarget(index, price));
        }
        return true;
    }

    private static bool TryReadPrice(Match match, out decimal price)
    {
        price = 0;
        return match.Success && decimal.TryParse(match.Groups["price"].Value.Replace(',', '.'),
            NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out price) && price > 0;
    }

    private static string ReadErrorDetail(string body)
    {
        try
        {
            using var json = JsonDocument.Parse(body);
            return json.RootElement.ValueKind == JsonValueKind.Object && json.RootElement.TryGetProperty("detail", out var detail)
                && detail.ValueKind == JsonValueKind.String ? detail.GetString() ?? "" : "";
        }
        catch (JsonException) { return ""; }
    }

    private static Regex CreatePattern(string pattern) => new(pattern,
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled, TimeSpan.FromMilliseconds(100));

    private sealed record MarketOrderRequest(string Symbol, string Type, decimal Volume, decimal Sl, decimal Tp, string Comment, int Magic);
    private sealed record MarketOrderReceipt(string Status, long Ticket);
}
