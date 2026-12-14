using System.Globalization;
using XYN_Trader.Models;

namespace XYN_Trader.Services;

/// <summary>
/// Combines technical votes with the live swing structure and price-action checks shown on Setup Checks.
/// </summary>
public sealed class TechnicalTradeSignalService
{
    public const int MinimumCandleCount = 26;

    public GeneratedTechnicalSignal Generate(
        MarketSnapshot market,
        DateTimeOffset generatedAtUtc,
        SetupCheckReport? setupReport = null)
    {
        ArgumentNullException.ThrowIfNull(market);

        var candles = market.Candles
            .Where(IsValidCandle)
            .OrderBy(candle => candle.TimeUtc)
            .ToArray();
        var entry = market.Price;

        if (candles.Length < MinimumCandleCount)
        {
            return new GeneratedTechnicalSignal(
                "WAIT",
                entry,
                null,
                null,
                generatedAtUtc,
                candles.Length,
                0,
                0,
                $"Изчакване: нужни са поне {MinimumCandleCount} валидни свещи, налични са {candles.Length}. Сигналът не е изчислен.",
                "UNAVAILABLE",
                "Структурата не е оценена, защото няма достатъчно валидни свещи.");
        }

        var closes = candles.Select(candle => candle.Close).ToArray();
        var sma20 = closes.TakeLast(20).Average();
        var rsi14 = CalculateRsi14(closes);
        var (macd, macdSignal) = CalculateMacd(closes);
        var atr14 = CalculateAtr14(candles);

        var priceVote = entry > sma20 ? 1 : entry < sma20 ? -1 : 0;
        var macdVote = macd > macdSignal ? 1 : macd < macdSignal ? -1 : 0;
        var rsiVote = rsi14 > 50m && rsi14 <= 70m ? 1
            : rsi14 >= 30m && rsi14 < 50m ? -1
            : 0;
        var indicatorBullishVotes = new[] { priceVote, macdVote, rsiVote }.Count(vote => vote > 0);
        var indicatorBearishVotes = new[] { priceVote, macdVote, rsiVote }.Count(vote => vote < 0);
        var structure = AnalyzeMarketStructure(setupReport, entry);

        var indicatorDirection = indicatorBullishVotes >= 2 && indicatorBullishVotes > indicatorBearishVotes ? "BUY"
            : indicatorBearishVotes >= 2 && indicatorBearishVotes > indicatorBullishVotes ? "SELL"
            : "WAIT";
        if ((indicatorDirection is "BUY" or "SELL") &&
            (structure.Direction is "BUY" or "SELL") &&
            structure.Direction != indicatorDirection)
        {
            structure = structure with
            {
                Status = "CONFLICT",
                Explanation = $"Индикаторите сочат {indicatorDirection}, а структурата потвърждава {structure.Direction}. {structure.Explanation}"
            };
        }

        var direction = indicatorDirection;
        var indicatorSummary = string.Join("; ",
        [
            DescribeVote("Цена/SMA20", priceVote, $"{Format(entry)} спрямо {Format(sma20)}"),
            DescribeVote("MACD", macdVote, $"{Format(macd, 3)} спрямо сигнал {Format(macdSignal, 3)}"),
            DescribeVote("RSI14", rsiVote, $"{Format(rsi14, 1)}")
        ]);

        if (direction == "WAIT")
        {
            var waitReason = $"няма мнозинство от поне 2 от 3 технически гласа (бичи {indicatorBullishVotes}, мечи {indicatorBearishVotes})";
            return new GeneratedTechnicalSignal(
                direction,
                entry,
                null,
                null,
                generatedAtUtc,
                candles.Length,
                indicatorBullishVotes,
                indicatorBearishVotes,
                $"Изчакване: {waitReason}. {indicatorSummary}. Статус на структурата: {structure.Explanation}",
                structure.Status,
                structure.Explanation);
        }

        var riskDistance = Math.Max(atr14 * 1.5m, entry * 0.001m);
        var stopLoss = direction == "BUY" ? entry - riskDistance : entry + riskDistance;
        var takeProfit = direction == "BUY" ? entry + riskDistance * 2m : entry - riskDistance * 2m;
        var explanation = direction == "BUY"
            ? $"BUY: техническите индикатори дават мнозинство ({indicatorBullishVotes} бичи срещу {indicatorBearishVotes} мечи гласа). {indicatorSummary}. Статус на структурата: {structure.Explanation}. Stop loss е на 1.5 × ATR14 (минимум 0,1% от входа), take profit е 2R."
            : $"SELL: техническите индикатори дават мнозинство ({indicatorBearishVotes} мечи срещу {indicatorBullishVotes} бичи гласа). {indicatorSummary}. Статус на структурата: {structure.Explanation}. Stop loss е на 1.5 × ATR14 (минимум 0,1% от входа), take profit е 2R.";

        return new GeneratedTechnicalSignal(
            direction,
            entry,
            stopLoss,
            takeProfit,
            generatedAtUtc,
            candles.Length,
            indicatorBullishVotes,
            indicatorBearishVotes,
            explanation,
            structure.Status,
            structure.Explanation);
    }

    private static StructureAssessment AnalyzeMarketStructure(SetupCheckReport? report, decimal entry)
    {
        if (report is null || !report.IsMarketAvailable || report.Freshness != "АКТУАЛНИ" || report.Candles.Count < 20)
            return StructureAssessment.Wait("Няма достатъчно актуални данни от Setup проверки за избраната рамка и контекста H4/D1.");

        var direction = report.H4Trend.Direction == "UP" && report.D1Trend.Direction == "UP"
            ? "BUY"
            : report.H4Trend.Direction == "DOWN" && report.D1Trend.Direction == "DOWN"
                ? "SELL"
                : null;
        if (direction is null)
        {
            var opposingTrends = (report.H4Trend.Direction is "UP" or "DOWN") &&
                (report.D1Trend.Direction is "UP" or "DOWN");
            var summary = $"H4/D1 swing посоките не са подравнени (H4 {report.H4Trend.Direction}, D1 {report.D1Trend.Direction}).";
            return opposingTrends
                ? StructureAssessment.Conflict(summary)
                : StructureAssessment.Wait(summary);
        }

        var candles = report.Candles;
        var candleDuration = GetCandleDuration(report.Timeframe);
        var lastClosedCandle = candles[^1].TimeUtc + candleDuration;
        var recentPattern = report.Patterns
            .Where(pattern => pattern.Status == "ПОТВЪРДЕНА" && (pattern.Direction is "BUY" or "SELL"))
            .Where(pattern => pattern.SignalUtc <= lastClosedCandle && lastClosedCandle - pattern.SignalUtc <= TimeSpan.FromTicks(candleDuration.Ticks * 4))
            .OrderByDescending(pattern => pattern.SignalUtc)
            .FirstOrDefault();
        if (recentPattern is null)
            return StructureAssessment.Wait($"Няма скорошна потвърдена {report.Timeframe} формация по посоката {direction}.");
        if (recentPattern.Direction != direction)
            return StructureAssessment.Conflict($"H4/D1 сочат {direction}, но последната потвърдена {report.Timeframe} формация „{recentPattern.Name}“ сочи {recentPattern.Direction}: {recentPattern.Summary}");

        var atr = CalculateStructureAtr(candles);
        if (atr <= 0m)
            return StructureAssessment.Wait("ATR за структурните нива не може да се изчисли.");

        var currentPrice = report.CurrentPrice ?? entry;
        var confluence = report.Levels
            .Where(level =>
                (recentPattern.BoundaryPrice is { } boundary && Math.Abs(level.Price - boundary) <= atr * 0.45m) ||
                Math.Abs(level.Price - currentPrice) <= atr * 0.45m)
            .OrderBy(level => Math.Min(
                recentPattern.BoundaryPrice is { } boundary ? Math.Abs(level.Price - boundary) : decimal.MaxValue,
                Math.Abs(level.Price - currentPrice)))
            .FirstOrDefault();
        if (confluence is null)
            return StructureAssessment.Wait($"Формацията „{recentPattern.Name}“ няма съвпадение с близко дневно, swing или психологическо ниво.");

        return new StructureAssessment(
            direction,
            "CONFIRMED",
            $"H4 и D1 swing структурата е {(direction == "BUY" ? "възходяща" : "низходяща")}; {report.Timeframe} формация „{recentPattern.Name}“: {recentPattern.Summary} Съвпадение с {confluence.Name} на {Format(confluence.Price)}.");
    }

    private static decimal CalculateStructureAtr(IReadOnlyList<Candle> candles)
    {
        if (candles.Count < 2)
            return 0m;

        var start = Math.Max(1, candles.Count - 14);
        decimal total = 0m;
        var count = 0;
        for (var index = start; index < candles.Count; index++)
        {
            var candle = candles[index];
            var previousClose = candles[index - 1].Close;
            total += Math.Max(candle.High - candle.Low,
                Math.Max(Math.Abs(candle.High - previousClose), Math.Abs(candle.Low - previousClose)));
            count++;
        }

        return count == 0 ? 0m : total / count;
    }

    private static TimeSpan GetCandleDuration(string timeframe) => timeframe switch
    {
        "M1" => TimeSpan.FromMinutes(1),
        "M5" => TimeSpan.FromMinutes(5),
        "M15" => TimeSpan.FromMinutes(15),
        "M30" => TimeSpan.FromMinutes(30),
        "H4" => TimeSpan.FromHours(4),
        "D1" => TimeSpan.FromDays(1),
        _ => TimeSpan.FromHours(1)
    };

    private sealed record StructureAssessment(string Direction, string Status, string Explanation)
    {
        public static StructureAssessment Wait(string explanation) => new("WAIT", "UNAVAILABLE", explanation);
        public static StructureAssessment Conflict(string explanation) => new("WAIT", "CONFLICT", explanation);
    }

    private static bool IsValidCandle(Candle candle) =>
        candle.Open > 0m && candle.High > 0m && candle.Low > 0m && candle.Close > 0m &&
        candle.High >= Math.Max(candle.Open, candle.Close) &&
        candle.Low <= Math.Min(candle.Open, candle.Close) &&
        candle.High >= candle.Low;

    private static decimal CalculateRsi14(IReadOnlyList<decimal> closes)
    {
        var gains = 0m;
        var losses = 0m;
        for (var index = 1; index <= 14; index++)
        {
            var change = closes[index] - closes[index - 1];
            gains += Math.Max(change, 0m);
            losses += Math.Max(-change, 0m);
        }

        var averageGain = gains / 14m;
        var averageLoss = losses / 14m;
        for (var index = 15; index < closes.Count; index++)
        {
            var change = closes[index] - closes[index - 1];
            averageGain = (averageGain * 13m + Math.Max(change, 0m)) / 14m;
            averageLoss = (averageLoss * 13m + Math.Max(-change, 0m)) / 14m;
        }

        if (averageLoss == 0m)
            return averageGain == 0m ? 50m : 100m;

        return 100m - 100m / (1m + averageGain / averageLoss);
    }

    private static (decimal Macd, decimal Signal) CalculateMacd(IReadOnlyList<decimal> closes)
    {
        var fast = CalculateEmaSeries(closes, 12);
        var slow = CalculateEmaSeries(closes, 26);
        var macdSeries = Enumerable.Range(0, closes.Count)
            .Where(index => index >= 25)
            .Select(index => fast[index] - slow[index])
            .ToArray();
        var signalSeries = CalculateEmaSeries(macdSeries, 9);
        return (macdSeries[^1], signalSeries[^1]);
    }

    private static decimal[] CalculateEmaSeries(IReadOnlyList<decimal> values, int period)
    {
        if (values.Count == 0)
            return [];

        var result = new decimal[values.Count];
        var multiplier = 2m / (period + 1m);
        result[0] = values[0];
        for (var index = 1; index < values.Count; index++)
            result[index] = (values[index] - result[index - 1]) * multiplier + result[index - 1];
        return result;
    }

    private static decimal CalculateAtr14(IReadOnlyList<Candle> candles)
    {
        var trueRanges = new decimal[candles.Count];
        for (var index = 0; index < candles.Count; index++)
        {
            var candle = candles[index];
            trueRanges[index] = index == 0
                ? candle.High - candle.Low
                : Math.Max(
                    candle.High - candle.Low,
                    Math.Max(
                        Math.Abs(candle.High - candles[index - 1].Close),
                        Math.Abs(candle.Low - candles[index - 1].Close)));
        }

        var atr = trueRanges.Take(14).Average();
        for (var index = 14; index < trueRanges.Length; index++)
            atr = (atr * 13m + trueRanges[index]) / 14m;
        return atr;
    }

    private static string DescribeVote(string label, int vote, string value)
    {
        var side = vote > 0 ? "бичи" : vote < 0 ? "мечи" : "неутрален";
        return $"{label} {value} · {side} глас";
    }

    private static string Format(decimal value, int decimals = 2) =>
        value.ToString(decimals == 3 ? "N3" : decimals == 1 ? "N1" : "N2", CultureInfo.CurrentCulture);
}
