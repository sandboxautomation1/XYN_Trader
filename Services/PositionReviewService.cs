using XYN_Trader.Models;

namespace XYN_Trader.Services;

/// <summary>
/// Builds transparent, indicator-based reviews for live MT5 positions.
/// Recommendations are advisory and are never sent to MT5 without an explicit user action.
/// </summary>
public sealed class PositionReviewService(
    Mt5MarketDataProvider marketProvider,
    TechnicalAnalysisService technicalAnalysis)
{
    private const int MinimumCandles = 60;
    private const decimal StopTrailAtrMultiple = 1.5m;
    private const decimal ProfitBeforeTrailingAtrMultiple = 1.25m;

    public async Task<PositionReviewsResult> GetReviewsAsync(
        CancellationToken cancellationToken = default,
        string timeframe = "H1")
    {
        timeframe = TimeframePreferenceService.Normalize(timeframe);
        var positionsResult = await marketProvider.GetOpenPositionsAsync(cancellationToken);
        if (!positionsResult.Available)
            return PositionReviewsResult.Unavailable(positionsResult.Message ?? "MT5 не върна отворените позиции.");

        if (positionsResult.Positions.Count == 0)
        {
            return new PositionReviewsResult(
                true,
                [],
                positionsResult.AccountCurrency,
                positionsResult.RetrievedAtUtc,
                null);
        }

        var symbols = positionsResult.Positions
            .Select(position => position.Symbol)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();
        var marketTasks = symbols.Select(async symbol =>
        {
            var result = await marketProvider.GetSymbolSnapshotAsync(symbol, timeframe, cancellationToken);
            return (Symbol: symbol, Result: result);
        });
        var marketResults = await Task.WhenAll(marketTasks);
        var marketsBySymbol = marketResults.ToDictionary(
            item => item.Symbol,
            item => item.Result,
            StringComparer.OrdinalIgnoreCase);

        var reviews = new List<OpenPositionReview>(positionsResult.Positions.Count);
        foreach (var position in positionsResult.Positions)
        {
            var market = marketsBySymbol[position.Symbol];
            if (market.Snapshot is not { } snapshot)
            {
                reviews.Add(new OpenPositionReview(
                    position,
                    null,
                    MarketFreshness.Unavailable,
                    null,
                    null,
                    UnavailableAdvice(market.Message ?? "Няма пазарни данни за този символ."),
                    market.Message));
                continue;
            }

            var freshness = Mt5MarketDataProvider.GetFreshness(snapshot.UpdatedAtUtc, DateTimeOffset.UtcNow);
            var analysis = technicalAnalysis.Analyze(snapshot, timeframe);
            var atr = CalculateAtr(snapshot.Candles);
            var advice = BuildAdvice(position, analysis, atr, snapshot, freshness, timeframe);
            reviews.Add(new OpenPositionReview(
                position,
                analysis,
                freshness,
                snapshot.UpdatedAtUtc,
                atr,
                advice,
                freshness == MarketFreshness.Stale
                    ? "Последната котировка за този символ е остаряла. Препоръките са спрени до свежи данни."
                    : null));
        }

        return new PositionReviewsResult(
            true,
            reviews,
            positionsResult.AccountCurrency,
            positionsResult.RetrievedAtUtc,
            null);
    }

    public async Task<PositionActionResult> ApplySuggestedStopLossAsync(
        long ticket,
        decimal previouslySuggestedStopLoss,
        CancellationToken cancellationToken = default,
        string timeframe = "H1")
    {
        var latest = await GetReviewsAsync(cancellationToken, timeframe);
        if (!latest.Available)
            return new PositionActionResult(false, latest.Message ?? "Не успях да обновя позициите от MT5.");

        var review = latest.Reviews.FirstOrDefault(item => item.Position.Ticket == ticket);
        if (review is null)
            return new PositionActionResult(false, "Позицията вече не е отворена. Обнови таблото.");
        if (review.Advice.Kind != PositionAdviceKind.TightenStop ||
            review.Advice.SuggestedStopLoss != previouslySuggestedStopLoss)
        {
            return new PositionActionResult(
                false,
                "Пазарът или позицията се промени. Обнови анализа и потвърди актуалното предложение.");
        }

        return await marketProvider.ModifyPositionStopLossAsync(
            ticket,
            previouslySuggestedStopLoss,
            cancellationToken);
    }

    public async Task<PositionActionResult> ModifyPositionProtectionAsync(
        long ticket,
        decimal? stopLoss,
        decimal? takeProfit,
        CancellationToken cancellationToken = default)
    {
        var positions = await marketProvider.GetOpenPositionsAsync(cancellationToken);
        if (!positions.Available)
            return new PositionActionResult(false, positions.Message ?? "Не успях да обновя позициите от MT5.");

        var position = positions.Positions.FirstOrDefault(item => item.Ticket == ticket);
        if (position is null)
            return new PositionActionResult(false, "Позицията вече не е отворена. Обнови таблото.");
        if (!position.HasSymbolPrecisionMetadata)
            return new PositionActionResult(false, "MT5 bridge не върна точността и минималното разстояние за символа. Обнови mt5-bridge и рестартирай го.");
        if (position.Type is not ("BUY" or "SELL"))
            return new PositionActionResult(false, "Посоката на позицията не е разпозната.");
        if (stopLoss is <= 0m || takeProfit is <= 0m)
            return new PositionActionResult(false, "Ценовите нива трябва да са положителни. Използвай празно поле или 0, за да премахнеш ниво.");

        if ((stopLoss is { } sl && decimal.Round(sl, position.Digits, MidpointRounding.AwayFromZero) != sl) ||
            (takeProfit is { } tp && decimal.Round(tp, position.Digits, MidpointRounding.AwayFromZero) != tp))
        {
            return new PositionActionResult(
                false,
                $"Цената за {position.Symbol} поддържа до {position.Digits} знака след десетичната точка.");
        }

        var quote = await marketProvider.GetLatestTickAsync(position.Symbol, cancellationToken);
        if (!quote.Available || quote.Tick is not { } tick || quote.Freshness != MarketFreshness.Fresh)
            return new PositionActionResult(false, quote.Message ?? "Няма актуална MT5 котировка; нивата не са променени.");

        var executablePrice = position.Type == "BUY" ? tick.Bid : tick.Ask;
        if (executablePrice <= 0m)
            return new PositionActionResult(false, "MT5 не върна bid/ask цена за проверка на нивата.");

        var minimumDistance = position.Point * position.StopsLevelPoints;
        var levelsAreValid = position.Type == "BUY"
            ? (stopLoss is null || (stopLoss < executablePrice && executablePrice - stopLoss >= minimumDistance)) &&
              (takeProfit is null || (takeProfit > executablePrice && takeProfit - executablePrice >= minimumDistance))
            : (stopLoss is null || (stopLoss > executablePrice && stopLoss - executablePrice >= minimumDistance)) &&
              (takeProfit is null || (takeProfit < executablePrice && executablePrice - takeProfit >= minimumDistance));

        if (!levelsAreValid)
        {
            return new PositionActionResult(
                false,
                $"За {position.Type} позиция SL и TP трябва да са от правилната страна на текущата цена и поне {FormatPrice(minimumDistance, position.Digits)} разстояние от нея.");
        }

        return await marketProvider.ModifyPositionProtectionAsync(ticket, stopLoss, takeProfit, cancellationToken);
    }

    public async Task<PositionActionResult> ModifyPositionProtectionByProfitAsync(
        long ticket,
        decimal? stopLossAmount,
        decimal? takeProfitAmount,
        CancellationToken cancellationToken = default)
    {
        if (stopLossAmount is <= 0m || takeProfitAmount is <= 0m)
            return new PositionActionResult(false, "Сумите трябва да са положителни. Използвай празно поле или 0, за да премахнеш нивото.");
        if (stopLossAmount is null && takeProfitAmount is null)
            return new PositionActionResult(false, "Въведи поне една сума. Празно поле или 0 оставя текущото ниво без промяна.");

        var positions = await marketProvider.GetOpenPositionsAsync(cancellationToken);
        if (!positions.Available)
            return new PositionActionResult(false, positions.Message ?? "Не успях да обновя позициите от MT5.");

        var position = positions.Positions.FirstOrDefault(item => item.Ticket == ticket);
        if (position is null)
            return new PositionActionResult(false, "Позицията вече не е отворена. Обнови таблото.");
        if (!position.HasSymbolPrecisionMetadata)
            return new PositionActionResult(false, "MT5 bridge не върна точността и минималното разстояние за символа. Обнови mt5-bridge и рестартирай го.");
        if (position.Type is not ("BUY" or "SELL"))
            return new PositionActionResult(false, "Посоката на позицията не е разпозната.");

        var quote = await marketProvider.GetLatestTickAsync(position.Symbol, cancellationToken);
        if (!quote.Available || quote.Tick is null || quote.Freshness != MarketFreshness.Fresh)
            return new PositionActionResult(false, quote.Message ?? "Няма актуална MT5 котировка; нивата не са променени.");

        var result = await marketProvider.ModifyPositionProtectionByProfitAsync(
            ticket,
            stopLossAmount,
            takeProfitAmount,
            cancellationToken);
        if (!result.Succeeded)
            return new PositionActionResult(false, result.Message);

        var stopText = result.StopLossPrice is { } stopLoss
            ? FormatPrice(stopLoss, position.Digits)
            : "премахнат";
        var targetText = result.TakeProfitPrice is { } takeProfit
            ? FormatPrice(takeProfit, position.Digits)
            : "премахнат";
        return new PositionActionResult(
            true,
            $"MT5 зададе ценовите нива на {position.Symbol}, позиция #{ticket}: SL {stopText}; TP {targetText}.");
    }

    public async Task<PositionActionResult> CloseOpenPositionAsync(
        long ticket,
        CancellationToken cancellationToken = default,
        string timeframe = "H1")
    {
        var latest = await GetReviewsAsync(cancellationToken, timeframe);
        if (!latest.Available)
            return new PositionActionResult(false, latest.Message ?? "Не успях да обновя позициите от MT5.");

        var review = latest.Reviews.FirstOrDefault(item => item.Position.Ticket == ticket);
        if (review is null)
            return new PositionActionResult(false, "Позицията вече не е отворена.");

        return await marketProvider.ClosePositionAsync(ticket, cancellationToken);
    }

    private static PositionAdvice BuildAdvice(
        Mt5OpenPosition position,
        AnalysisSnapshot analysis,
        decimal? atr,
        MarketSnapshot market,
        MarketFreshness freshness,
        string timeframe)
    {
        if (freshness != MarketFreshness.Fresh)
            return UnavailableAdvice("Котировката е остаряла или недостъпна; изчакай актуални MT5 данни.");
        if (market.Candles.Count < MinimumCandles || atr is null or <= 0m)
            return UnavailableAdvice($"Няма достатъчно {timeframe} история за надежден анализ и Stop Loss предложение.");
        if (position.Type is not ("BUY" or "SELL"))
            return UnavailableAdvice("Типът на позицията не е разпознат.");

        var isBuy = position.Type == "BUY";
        var strongOpposingSignal = isBuy
            ? analysis.TechnicalScore <= 35
            : analysis.TechnicalScore >= 65;
        if (strongOpposingSignal)
        {
            var technicalDirection = isBuy ? "низходящ" : "възходящ";
            return new PositionAdvice(
                PositionAdviceKind.ConsiderClose,
                "Силен сигнал срещу позицията",
                $"{timeframe} техническият баланс е {analysis.TechnicalScore}/100 с {technicalDirection} импулс ({analysis.Regime}). Прегледай риска и структурата преди решение.",
                null);
        }

        var currentPrice = position.PriceCurrent > 0m ? position.PriceCurrent : market.Price;
        var favorableMove = isBuy
            ? currentPrice - position.PriceOpen
            : position.PriceOpen - currentPrice;
        if (favorableMove >= atr.Value * ProfitBeforeTrailingAtrMultiple)
        {
            if (!position.HasSymbolPrecisionMetadata)
            {
                return new PositionAdvice(
                    PositionAdviceKind.Hold,
                    "Изчакайте точността от MT5",
                    "Bridge-ът не върна точността и минималната стъпка на цената за този символ; затвори и стартирай отново mt5-bridge, преди да задаваш SL от таблото.",
                    null);
            }

            var candidate = isBuy
                ? Math.Max(position.PriceOpen + atr.Value * 0.1m, currentPrice - atr.Value * StopTrailAtrMultiple)
                : Math.Min(position.PriceOpen - atr.Value * 0.1m, currentPrice + atr.Value * StopTrailAtrMultiple);
            candidate = Math.Round(candidate, position.Digits, MidpointRounding.AwayFromZero);

            var minimumDistance = position.Point * Math.Max(2L, (long)position.StopsLevelPoints + 2L);
            var isValidSideOfMarket = isBuy
                ? candidate > 0m && currentPrice - candidate >= minimumDistance
                : candidate > currentPrice && candidate - currentPrice >= minimumDistance;
            var improvesExistingStop = position.StopLoss <= 0m || (isBuy
                ? candidate > position.StopLoss + position.Point
                : candidate < position.StopLoss - position.Point);

            if (isValidSideOfMarket && improvesExistingStop)
            {
                return new PositionAdvice(
                    PositionAdviceKind.TightenStop,
                    "Предложение за по-защитен Stop Loss",
                    $"Позицията се движи поне {ProfitBeforeTrailingAtrMultiple:0.##} ATR в твоя полза. Предложеното ниво следва {timeframe} волатилността и само затяга текущия риск.",
                    candidate);
            }
        }

        if ((isBuy && analysis.TechnicalScore < 45) || (!isBuy && analysis.TechnicalScore > 55))
        {
            return new PositionAdvice(
                PositionAdviceKind.Hold,
                "Наблюдавай посоката",
                $"Има технически натиск срещу позицията ({analysis.TechnicalScore}/100), но той не достига прага за силен сигнал за затваряне. Провери отново при следващите {timeframe} данни.",
                null);
        }

        var alignment = (isBuy && analysis.TechnicalScore >= 55) || (!isBuy && analysis.TechnicalScore <= 45)
            ? $"{timeframe} техническата картина подкрепя посоката на позицията"
            : $"{timeframe} техническата картина е смесена";
        return new PositionAdvice(
            PositionAdviceKind.Hold,
            "Задръж и наблюдавай",
            $"{alignment} ({analysis.TechnicalScore}/100; {analysis.Regime}). Текущият Stop Loss не се променя автоматично.",
            null);
    }

    private static PositionAdvice UnavailableAdvice(string reason) =>
        new(PositionAdviceKind.Unavailable, "Няма надеждна препоръка", reason, null);

    private static string FormatPrice(decimal price, int digits) =>
        price.ToString($"N{Math.Clamp(digits, 0, 8)}");

    private static decimal? CalculateAtr(IReadOnlyList<Candle> candles)
    {
        const int period = 14;
        var ordered = candles.OrderBy(candle => candle.TimeUtc).ToArray();
        if (ordered.Length < period)
            return null;

        var ranges = new decimal[ordered.Length];
        for (var index = 0; index < ordered.Length; index++)
        {
            if (index == 0)
            {
                ranges[index] = ordered[index].High - ordered[index].Low;
                continue;
            }

            var previousClose = ordered[index - 1].Close;
            ranges[index] = Math.Max(
                ordered[index].High - ordered[index].Low,
                Math.Max(Math.Abs(ordered[index].High - previousClose), Math.Abs(ordered[index].Low - previousClose)));
        }

        var atr = ranges.Take(period).Average();
        for (var index = period; index < ranges.Length; index++)
            atr = (atr * (period - 1) + ranges[index]) / period;
        return atr;
    }
}
