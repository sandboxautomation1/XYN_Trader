using System.Globalization;
using XYN_Trader.Models;

namespace XYN_Trader.Services;

/// <summary>
/// Evaluates the closed-candle XAUUSD trend strategies shown on the dashboard.
/// </summary>
public sealed class TrendFollowingSignalService
{
    private const int MinimumCandleCount = 220;
    private const int SwingSideBars = 2;

    public TrendFollowingSignal Generate(
        MarketSnapshot market,
        IReadOnlyList<Candle> dailyCandles,
        string timeframe,
        DateTimeOffset generatedAtUtc,
        bool useChandelierExit = false)
    {
        ArgumentNullException.ThrowIfNull(market);
        ArgumentNullException.ThrowIfNull(dailyCandles);

        var normalizedTimeframe = TimeframePreferenceService.Normalize(timeframe);
        var duration = CandleDuration(normalizedTimeframe);
        var candles = market.Candles
            .Where(IsValidCandle)
            .OrderBy(candle => candle.TimeUtc)
            .Where(candle => candle.TimeUtc + duration <= generatedAtUtc)
            .ToArray();
        var riskPercent = normalizedTimeframe switch
        {
            "M1" or "M5" or "M15" or "M30" => 0.25m,
            "H1" or "D1" => 0.5m,
            _ => 0.75m
        };

        if (candles.Length < MinimumCandleCount)
        {
            return EmptyResult(
                market,
                normalizedTimeframe,
                generatedAtUtc,
                candles.Length,
                riskPercent,
                $"Нужни са поне {MinimumCandleCount} затворени свещи за EMA200; налични са {candles.Length}.");
        }

        var closes = candles.Select(candle => candle.Close).ToArray();
        var ema21 = CalculateEmaSeries(closes, 21);
        var ema50 = CalculateEmaSeries(closes, 50);
        var ema200 = CalculateEmaSeries(closes, 200);
        var adx = CalculateAdx(candles, 14);
        var atr14 = CalculateAtr(candles, 14);
        var atr22 = CalculateAtr(candles, 22);
        var latest = candles[^1];
        var prior20 = candles.Skip(Math.Max(0, candles.Length - 21)).Take(20).ToArray();
        var prior55 = candles.Skip(Math.Max(0, candles.Length - 56)).Take(55).ToArray();

        var buyTrend = latest.Close > ema200[^1] && ema50[^1] > ema200[^1];
        var sellTrend = latest.Close < ema200[^1] && ema50[^1] < ema200[^1];
        var trendBias = buyTrend ? "BUY" : sellTrend ? "SELL" : "WAIT";
        var adxPasses = adx.Value > 20m;
        var buyDi = adx.PlusDi > adx.MinusDi;
        var sellDi = adx.MinusDi > adx.PlusDi;
        var pullbackBuy = candles.Length >= 2 && candles[^2].Low <= ema21[^1] && latest.Close > ema21[^1] && latest.Close > latest.Open;
        var pullbackSell = candles.Length >= 2 && candles[^2].High >= ema21[^1] && latest.Close < ema21[^1] && latest.Close < latest.Open;
        var breakoutBuy = normalizedTimeframe == "D1"
            ? prior55.Length == 55 && latest.Close > prior55.Max(candle => candle.High)
            : prior20.Length == 20 && latest.Close > prior20.Max(candle => candle.High);
        var breakoutSell = normalizedTimeframe == "D1"
            ? prior55.Length == 55 && latest.Close < prior55.Min(candle => candle.Low)
            : prior20.Length == 20 && latest.Close < prior20.Min(candle => candle.Low);

        var buySetup = buyTrend && adxPasses && buyDi && (normalizedTimeframe == "D1" ? breakoutBuy : pullbackBuy || breakoutBuy);
        var sellSetup = sellTrend && adxPasses && sellDi && (normalizedTimeframe == "D1" ? breakoutSell : pullbackSell || breakoutSell);
        var direction = buySetup ? "BUY" : sellSetup ? "SELL" : "WAIT";
        var setupType = direction switch
        {
            "BUY" when normalizedTimeframe == "D1" => "Donchian(55) пробив",
            "SELL" when normalizedTimeframe == "D1" => "Donchian(55) пробив",
            "BUY" when pullbackBuy => "Pullback EMA21",
            "SELL" when pullbackSell => "Pullback EMA21",
            "BUY" or "SELL" => "Пробив на затваряне",
            _ => "няма входен setup"
        };

        var checks = BuildChecks(
            normalizedTimeframe,
            latest,
            ema21[^1],
            ema50[^1],
            ema200[^1],
            adx,
            buyTrend,
            sellTrend,
            adxPasses,
            buyDi,
            sellDi,
            pullbackBuy,
            pullbackSell,
            breakoutBuy,
            breakoutSell,
            trendBias);

        var tickSize = market.TickSize.GetValueOrDefault();
        decimal? stopLoss = direction == "WAIT" ? null : CalculateStopLoss(candles, direction, latest.Close, atr14, normalizedTimeframe);
        if (stopLoss is { } rawStopLoss && tickSize > 0m)
            stopLoss = AlignToTick(rawStopLoss, tickSize, direction);
        decimal? riskDistance = stopLoss is { } stop ? Math.Abs(latest.Close - stop) : null;
        decimal? takeProfit = normalizedTimeframe != "D1" && !useChandelierExit && direction != "WAIT" && riskDistance is { } risk
            ? direction == "BUY" ? latest.Close + 2m * risk : latest.Close - 2m * risk
            : null;
        if (takeProfit is { } rawTakeProfit && tickSize > 0m)
            takeProfit = AlignToTick(rawTakeProfit, tickSize, direction);
        var chandelierAtr = normalizedTimeframe == "D1" ? atr14 : atr22;
        decimal? currentChandelier = direction == "WAIT" || chandelierAtr <= 0m || normalizedTimeframe != "D1" && !useChandelierExit
            ? null
            : CalculateChandelierReference(candles, direction, chandelierAtr);
        if (currentChandelier is { } rawChandelier && tickSize > 0m)
            currentChandelier = AlignToTick(rawChandelier, tickSize, direction);
        var closedDailyCandles = dailyCandles
            .Where(IsValidCandle)
            .Where(candle => candle.TimeUtc + TimeSpan.FromDays(1) <= generatedAtUtc)
            .ToArray();
        var projectionLevels = direction == "WAIT"
            ? []
            : BuildProjectionLevels(direction, latest.Close, atr14, candles, closedDailyCandles, normalizedTimeframe, generatedAtUtc);
        if (tickSize > 0m)
            projectionLevels = projectionLevels
                .Select(level => level with { Price = AlignToTick(level.Price, tickSize, direction) })
                .ToArray();
        var trendZone = direction == "WAIT"
            ? ((decimal? Low, decimal? High))(null, null)
            : BuildTrendZone(direction, latest.Close, atr14, projectionLevels);

        var modeLabel = normalizedTimeframe == "D1"
            ? "D1 консервативен · без фиксиран TP · Chandelier 3×ATR"
            : useChandelierExit ? $"{normalizedTimeframe} · trailing Chandelier 3×ATR22" : $"{normalizedTimeframe} · TP 2R и безубезност при +1R";
        var message = direction == "WAIT"
            ? $"Няма потвърден вход по затворената свещ. Трендова посока: {trendBias}. {modeLabel}."
            : $"{direction} {market.Symbol} {normalizedTimeframe} · {setupType}. Входът е цената на последната затворена свещ. {modeLabel}.";

        return new TrendFollowingSignal(
            market.Symbol,
            normalizedTimeframe,
            generatedAtUtc,
            latest.TimeUtc + duration,
            direction,
            trendBias,
            direction is "BUY" or "SELL",
            setupType,
            direction == "WAIT" ? null : latest.Close,
            stopLoss,
            takeProfit,
            riskDistance,
            atr14,
            atr22,
            adx.Value,
            adx.PlusDi,
            adx.MinusDi,
            riskPercent,
            2,
            trendZone.Low,
            trendZone.High,
            currentChandelier,
            projectionLevels,
            checks,
            direction is "BUY" or "SELL",
            [],
            message);
    }

    private static TrendFollowingSignal EmptyResult(
        MarketSnapshot market,
        string timeframe,
        DateTimeOffset generatedAtUtc,
        int candleCount,
        decimal riskPercent,
        string message) => new(
            market.Symbol,
            timeframe,
            generatedAtUtc,
            null,
            "WAIT",
            "WAIT",
            false,
            "няма достатъчно данни",
            null,
            null,
            null,
            null,
            null,
            null,
            null,
            null,
            null,
            riskPercent,
            2,
            null,
            null,
            null,
            [],
            [new TrendSignalCheck("Затворени свещи", false, message)],
            false,
            [],
            message);

    private static IReadOnlyList<TrendSignalCheck> BuildChecks(
        string timeframe,
        Candle latest,
        decimal ema21,
        decimal ema50,
        decimal ema200,
        AdxReading adx,
        bool buyTrend,
        bool sellTrend,
        bool adxPasses,
        bool buyDi,
        bool sellDi,
        bool pullbackBuy,
        bool pullbackSell,
        bool breakoutBuy,
        bool breakoutSell,
        string bias)
    {
        var directionIsBuy = bias == "BUY";
        var directionIsSell = bias == "SELL";
        var trendPasses = buyTrend || sellTrend;
        var diPasses = directionIsBuy ? buyDi : directionIsSell && sellDi;
        var entryPasses = directionIsBuy
            ? timeframe == "D1" ? breakoutBuy : pullbackBuy || breakoutBuy
            : directionIsSell && (timeframe == "D1" ? breakoutSell : pullbackSell || breakoutSell);
        var trendDetail = buyTrend
            ? $"Close {F(latest.Close)} > EMA200 {F(ema200)} и EMA50 {F(ema50)} > EMA200."
            : sellTrend
                ? $"Close {F(latest.Close)} < EMA200 {F(ema200)} и EMA50 {F(ema50)} < EMA200."
                : $"Close {F(latest.Close)}, EMA50 {F(ema50)}, EMA200 {F(ema200)} не потвърждават обща посока.";
        var entryDetail = timeframe == "D1"
            ? $"Donchian(55): BUY {YesNo(breakoutBuy)}, SELL {YesNo(breakoutSell)}. Close {F(latest.Close)} спрямо EMA21 {F(ema21)}."
            : $"Pullback EMA21: BUY {YesNo(pullbackBuy)}, SELL {YesNo(pullbackSell)}; пробив(20): BUY {YesNo(breakoutBuy)}, SELL {YesNo(breakoutSell)}.";

        return
        [
            new TrendSignalCheck("Тренд EMA50 / EMA200 и цена / EMA200", trendPasses, trendDetail),
            new TrendSignalCheck("ADX(14) > 20", adxPasses, $"ADX {F(adx.Value)}."),
            new TrendSignalCheck("Посока на DI", diPasses, $"+DI {F(adx.PlusDi)} · −DI {F(adx.MinusDi)} · посока {bias}."),
            new TrendSignalCheck(timeframe == "D1" ? "Donchian(55) пробив" : "Pullback EMA21 или пробив(20)", entryPasses, entryDetail)
        ];
    }

    private static decimal CalculateStopLoss(
        IReadOnlyList<Candle> candles,
        string direction,
        decimal entry,
        decimal atr14,
        string timeframe)
    {
        var multiplier = timeframe == "D1" ? 2m : 1.5m;
        var capMultiplier = timeframe == "D1" ? 2m : 2.5m;
        var swing = direction == "BUY" ? FindLastSwingLow(candles) : FindLastSwingHigh(candles);
        if (direction == "BUY")
        {
            var candidate = Math.Min(swing ?? entry - multiplier * atr14, entry - multiplier * atr14);
            return Math.Max(candidate, entry - capMultiplier * atr14);
        }

        var sellCandidate = Math.Max(swing ?? entry + multiplier * atr14, entry + multiplier * atr14);
        return Math.Min(sellCandidate, entry + capMultiplier * atr14);
    }

    private static IReadOnlyList<TrendSignalLevel> BuildProjectionLevels(
        string direction,
        decimal entry,
        decimal atr14,
        IReadOnlyList<Candle> candles,
        IReadOnlyList<Candle> dailyCandles,
        string timeframe,
        DateTimeOffset generatedAtUtc)
    {
        var sign = direction == "BUY" ? 1m : -1m;
        var levels = new List<TrendSignalLevel>
        {
            new("ATR 2×", entry + sign * atr14 * 2m, "ATR(14)"),
            new("ATR 3.5×", entry + sign * atr14 * 3.5m, "ATR(14)")
        };

        var impulse = GetLastImpulse(candles, direction);
        if (impulse is > 0m)
        {
            levels.Add(new TrendSignalLevel("Measured move 1.0×", entry + sign * impulse.Value, "последен swing импулс"));
            levels.Add(new TrendSignalLevel("Measured move 1.618×", entry + sign * impulse.Value * 1.618m, "Fib extension 1.618"));
        }

        var keyLevels = FindHigherTimeframeLevels(dailyCandles, direction, generatedAtUtc);
        levels.AddRange(keyLevels
            .Where(level => direction == "BUY" ? level.Price > entry : level.Price < entry)
            .Where(level => Math.Abs(level.Price - entry) <= atr14 * 7m));

        foreach (var roundSize in new[] { 50m, 100m })
        {
            var nextRound = direction == "BUY"
                ? Math.Ceiling(entry / roundSize) * roundSize
                : Math.Floor(entry / roundSize) * roundSize;
            if (Math.Abs(nextRound - entry) < 0.001m)
                nextRound += sign * roundSize;
            if (Math.Abs(nextRound - entry) <= atr14 * 7m)
                levels.Add(new TrendSignalLevel("Кръгло ниво", nextRound, $"ниво през ${roundSize:0}"));
        }

        var unique = new List<TrendSignalLevel>();
        foreach (var level in levels.OrderBy(level => Math.Abs(level.Price - entry)))
        {
            var existing = unique.FindIndex(item => Math.Abs(item.Price - level.Price) <= Math.Max(0.01m, atr14 * 0.12m));
            if (existing < 0)
            {
                unique.Add(level);
                continue;
            }
            var previous = unique[existing];
            unique[existing] = previous with
            {
                Label = $"{previous.Label} · {level.Label}",
                Source = $"{previous.Source} + {level.Source}",
                InConfluence = true
            };
        }
        return unique.OrderBy(level => direction == "BUY" ? level.Price : -level.Price).ToArray();
    }

    private static (decimal? Low, decimal? High) BuildTrendZone(
        string direction,
        decimal entry,
        decimal atr14,
        IReadOnlyList<TrendSignalLevel> levels)
    {
        var atrTargets = levels.Where(level => level.Label.StartsWith("ATR ", StringComparison.Ordinal)).ToArray();
        var potential = levels
            .Where(level => level.Label.Contains("ATR", StringComparison.Ordinal) || level.Label.Contains("Measured", StringComparison.Ordinal) || level.Source.Contains("swing", StringComparison.OrdinalIgnoreCase) || level.Source.Contains("pivot", StringComparison.OrdinalIgnoreCase) || level.Source.Contains("weekly", StringComparison.OrdinalIgnoreCase) || level.Source.Contains("daily", StringComparison.OrdinalIgnoreCase) || level.Source.Contains("$50", StringComparison.Ordinal))
            .ToArray();
        var confluence = potential.Where(level => level.InConfluence).ToArray();
        if (confluence.Length > 0)
        {
            var closest = confluence.OrderBy(level => Math.Abs(level.Price - entry)).First();
            var nearby = potential.Where(level => Math.Abs(level.Price - closest.Price) <= atr14 * 0.5m).ToArray();
            if (nearby.Any(level => level.InConfluence && !level.Source.Equals("ATR(14)", StringComparison.Ordinal)))
            {
                var halfZone = atr14 * 0.15m;
                return (nearby.Min(level => level.Price) - halfZone, nearby.Max(level => level.Price) + halfZone);
            }
        }

        if (atrTargets.Length >= 2)
            return (atrTargets.Min(level => level.Price), atrTargets.Max(level => level.Price));
        return direction == "BUY"
            ? (entry + 2m * atr14, entry + 3.5m * atr14)
            : (entry - 3.5m * atr14, entry - 2m * atr14);
    }

    private static IReadOnlyList<TrendSignalLevel> FindHigherTimeframeLevels(
        IReadOnlyList<Candle> source,
        string direction,
        DateTimeOffset generatedAtUtc)
    {
        var daily = source.Where(IsValidCandle).OrderBy(candle => candle.TimeUtc).ToArray();
        if (daily.Length < 10)
            return [];

        var levels = new List<TrendSignalLevel>();
        var isBuy = direction == "BUY";
        for (var index = daily.Length - 3; index >= 2; index--)
        {
            var pivot = daily[index];
            var previous = daily.Skip(index - 2).Take(2).ToArray();
            var next = daily.Skip(index + 1).Take(2).ToArray();
            var isPivot = isBuy
                ? previous.All(candle => candle.High < pivot.High) && next.All(candle => candle.High <= pivot.High)
                : previous.All(candle => candle.Low > pivot.Low) && next.All(candle => candle.Low >= pivot.Low);
            var price = isBuy ? pivot.High : pivot.Low;
            if (isPivot)
            {
                levels.Add(new TrendSignalLevel(isBuy ? "Swing high D1" : "Swing low D1", price, "daily swing"));
                if (levels.Count >= 3)
                    break;
            }
        }

        var currentWeekKey = (ISOWeek.GetYear(generatedAtUtc.UtcDateTime), ISOWeek.GetWeekOfYear(generatedAtUtc.UtcDateTime));
        var completedWeeks = daily
            .GroupBy(candle => (ISOWeek.GetYear(candle.TimeUtc.UtcDateTime), ISOWeek.GetWeekOfYear(candle.TimeUtc.UtcDateTime)))
            .Where(group => group.Key != currentWeekKey)
            .OrderBy(group => group.Key.Item1).ThenBy(group => group.Key.Item2)
            .TakeLast(13)
            .ToArray();
        foreach (var week in completedWeeks.TakeLast(4))
        {
            var price = isBuy ? week.Max(candle => candle.High) : week.Min(candle => candle.Low);
            levels.Add(new TrendSignalLevel(isBuy ? "Седмичен връх" : "Седмично дъно", price, "weekly swing"));
        }

        var currentMonthKey = (generatedAtUtc.UtcDateTime.Year, generatedAtUtc.UtcDateTime.Month);
        var previousMonth = daily
            .GroupBy(candle => (candle.TimeUtc.Year, candle.TimeUtc.Month))
            .Where(group => group.Key != currentMonthKey)
            .OrderBy(group => group.Key.Year).ThenBy(group => group.Key.Month)
            .LastOrDefault();
        if (previousMonth is not null)
        {
            var high = previousMonth.Max(candle => candle.High);
            var low = previousMonth.Min(candle => candle.Low);
            var close = previousMonth.Last().Close;
            var pivot = (high + low + close) / 3m;
            levels.Add(new TrendSignalLevel(isBuy ? "Месечен pivot R1" : "Месечен pivot S1", isBuy ? 2m * pivot - low : 2m * pivot - high, "monthly pivot"));
            levels.Add(new TrendSignalLevel(isBuy ? "Месечен pivot R2" : "Месечен pivot S2", isBuy ? pivot + high - low : pivot - high + low, "monthly pivot"));
        }

        var previousWeek = completedWeeks.Length > 0 ? completedWeeks[^1].ToArray() : [];
        if (previousWeek.Length > 0)
        {
            var high = previousWeek.Max(candle => candle.High);
            var low = previousWeek.Min(candle => candle.Low);
            var close = previousWeek[^1].Close;
            var pivot = (high + low + close) / 3m;
            levels.Add(new TrendSignalLevel(isBuy ? "Седмичен pivot R1" : "Седмичен pivot S1", isBuy ? 2m * pivot - low : 2m * pivot - high, "weekly pivot"));
        }

        return levels;
    }

    private static decimal? GetLastImpulse(IReadOnlyList<Candle> candles, string direction)
    {
        if (direction == "BUY")
        {
            var highIndex = FindLastSwingIndex(candles, isHigh: true);
            if (highIndex < 0)
                return null;
            var lowIndex = FindLastSwingIndex(candles, isHigh: false, beforeIndex: highIndex);
            return lowIndex < 0 ? null : Math.Max(0m, candles[highIndex].High - candles[lowIndex].Low);
        }

        var low = FindLastSwingIndex(candles, isHigh: false);
        if (low < 0)
            return null;
        var high = FindLastSwingIndex(candles, isHigh: true, beforeIndex: low);
        return high < 0 ? null : Math.Max(0m, candles[high].High - candles[low].Low);
    }

    private static decimal? FindLastSwingLow(IReadOnlyList<Candle> candles)
    {
        var index = FindLastSwingIndex(candles, isHigh: false);
        return index < 0 ? null : candles[index].Low;
    }

    private static decimal? FindLastSwingHigh(IReadOnlyList<Candle> candles)
    {
        var index = FindLastSwingIndex(candles, isHigh: true);
        return index < 0 ? null : candles[index].High;
    }

    private static int FindLastSwingIndex(IReadOnlyList<Candle> candles, bool isHigh, int beforeIndex = int.MaxValue)
    {
        var lastCandidate = Math.Min(candles.Count - SwingSideBars - 1, beforeIndex - 1);
        for (var index = lastCandidate; index >= SwingSideBars; index--)
        {
            var value = isHigh ? candles[index].High : candles[index].Low;
            var left = candles.Skip(index - SwingSideBars).Take(SwingSideBars);
            var right = candles.Skip(index + 1).Take(SwingSideBars);
            var swing = isHigh
                ? left.All(candle => candle.High < value) && right.All(candle => candle.High <= value)
                : left.All(candle => candle.Low > value) && right.All(candle => candle.Low >= value);
            if (swing)
                return index;
        }
        return -1;
    }

    private static decimal? CalculateChandelierReference(IReadOnlyList<Candle> candles, string direction, decimal atr22)
    {
        var window = candles.TakeLast(22).ToArray();
        return direction == "BUY"
            ? window.Max(candle => candle.High) - 3m * atr22
            : window.Min(candle => candle.Low) + 3m * atr22;
    }

    private static decimal AlignToTick(decimal price, decimal tickSize, string direction) =>
        direction == "BUY"
            ? Math.Ceiling(price / tickSize) * tickSize
            : Math.Floor(price / tickSize) * tickSize;

    private static decimal[] CalculateEmaSeries(IReadOnlyList<decimal> values, int period)
    {
        var result = new decimal[values.Count];
        if (values.Count < period)
            return result;

        var ema = values.Take(period).Average();
        for (var index = period - 1; index < values.Count; index++)
        {
            if (index > period - 1)
                ema = (values[index] - ema) * 2m / (period + 1m) + ema;
            result[index] = ema;
        }
        return result;
    }

    private static decimal CalculateAtr(IReadOnlyList<Candle> candles, int period)
    {
        var ranges = CalculateTrueRanges(candles);
        var atr = ranges.Take(period).Average();
        for (var index = period; index < ranges.Length; index++)
            atr = (atr * (period - 1m) + ranges[index]) / period;
        return atr;
    }

    private static AdxReading CalculateAdx(IReadOnlyList<Candle> candles, int period)
    {
        var trueRange = new decimal[candles.Count];
        var plusDm = new decimal[candles.Count];
        var minusDm = new decimal[candles.Count];
        for (var index = 1; index < candles.Count; index++)
        {
            var up = candles[index].High - candles[index - 1].High;
            var down = candles[index - 1].Low - candles[index].Low;
            plusDm[index] = up > down && up > 0m ? up : 0m;
            minusDm[index] = down > up && down > 0m ? down : 0m;
            trueRange[index] = Math.Max(
                candles[index].High - candles[index].Low,
                Math.Max(Math.Abs(candles[index].High - candles[index - 1].Close), Math.Abs(candles[index].Low - candles[index - 1].Close)));
        }

        var smoothedTr = trueRange.Skip(1).Take(period).Sum();
        var smoothedPlus = plusDm.Skip(1).Take(period).Sum();
        var smoothedMinus = minusDm.Skip(1).Take(period).Sum();
        var dxValues = new List<decimal>();
        decimal plusDi = 0m;
        decimal minusDi = 0m;
        for (var index = period; index < candles.Count; index++)
        {
            if (index > period)
            {
                smoothedTr = smoothedTr - smoothedTr / period + trueRange[index];
                smoothedPlus = smoothedPlus - smoothedPlus / period + plusDm[index];
                smoothedMinus = smoothedMinus - smoothedMinus / period + minusDm[index];
            }

            plusDi = smoothedTr <= 0m ? 0m : 100m * smoothedPlus / smoothedTr;
            minusDi = smoothedTr <= 0m ? 0m : 100m * smoothedMinus / smoothedTr;
            var denominator = plusDi + minusDi;
            dxValues.Add(denominator <= 0m ? 0m : 100m * Math.Abs(plusDi - minusDi) / denominator);
        }

        var adx = dxValues.Take(period).Average();
        for (var index = period; index < dxValues.Count; index++)
            adx = (adx * (period - 1m) + dxValues[index]) / period;
        return new AdxReading(adx, plusDi, minusDi);
    }

    private static decimal[] CalculateTrueRanges(IReadOnlyList<Candle> candles)
    {
        var ranges = new decimal[candles.Count];
        for (var index = 0; index < candles.Count; index++)
        {
            ranges[index] = index == 0
                ? candles[index].High - candles[index].Low
                : Math.Max(
                    candles[index].High - candles[index].Low,
                    Math.Max(Math.Abs(candles[index].High - candles[index - 1].Close), Math.Abs(candles[index].Low - candles[index - 1].Close)));
        }
        return ranges;
    }

    private static TimeSpan CandleDuration(string timeframe) => timeframe switch
    {
        "M1" => TimeSpan.FromMinutes(1),
        "M5" => TimeSpan.FromMinutes(5),
        "M15" => TimeSpan.FromMinutes(15),
        "M30" => TimeSpan.FromMinutes(30),
        "H4" => TimeSpan.FromHours(4),
        "D1" => TimeSpan.FromDays(1),
        _ => TimeSpan.FromHours(1)
    };

    private static bool IsValidCandle(Candle candle) =>
        candle.Open > 0m && candle.High >= Math.Max(candle.Open, candle.Close) &&
        candle.Low <= Math.Min(candle.Open, candle.Close) && candle.High >= candle.Low && candle.Close > 0m;

    private static string YesNo(bool value) => value ? "да" : "не";
    private static string F(decimal value) => value.ToString("N2", CultureInfo.CurrentCulture);

    private sealed record AdxReading(decimal Value, decimal PlusDi, decimal MinusDi);
}
