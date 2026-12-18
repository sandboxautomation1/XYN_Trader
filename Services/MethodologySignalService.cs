using System.Globalization;
using XYN_Trader.Models;

namespace XYN_Trader.Services;

/// <summary>
/// Generates closed-candle signals from trend structure, pullbacks into price zones,
/// price-action confirmation, a structural stop, and staged swing/price-level targets.
/// </summary>
public sealed class MethodologySignalService
{
    private const int MinimumCandleCount = 40;
    private const int SwingSideBars = 2;
    private const int StructureLookback = 120;
    private const int ZoneLookback = 60;

    public MethodologySignal Generate(
        MarketSnapshot market,
        string timeframe,
        DateTimeOffset generatedAtUtc)
    {
        ArgumentNullException.ThrowIfNull(market);

        var normalizedTimeframe = TimeframePreferenceService.Normalize(timeframe);
        var duration = TimeframePreferenceService.CandleDuration(normalizedTimeframe);
        var candles = market.Candles
            .Where(IsValidCandle)
            .OrderBy(candle => candle.TimeUtc)
            .Where(candle => candle.TimeUtc + duration <= generatedAtUtc)
            .ToArray();

        if (candles.Length < MinimumCandleCount)
        {
            return EmptyResult(
                market,
                normalizedTimeframe,
                generatedAtUtc,
                candles.LastOrDefault() is { } last ? last.TimeUtc + duration : null,
                "WAIT",
                $"Нужни са поне {MinimumCandleCount} затворени свещи; налични са {candles.Length}.");
        }

        var tickSize = market.TickSize is > 0m ? market.TickSize.Value : 0.01m;
        var latest = candles[^1];
        var previous = candles[^2];
        var closedAt = latest.TimeUtc + duration;
        var candleAge = generatedAtUtc - closedAt;
        var isRecent = candleAge >= TimeSpan.Zero && candleAge <= TimeSpan.FromTicks(duration.Ticks * 2);

        var structureCandles = candles.TakeLast(StructureLookback).ToArray();
        var pivots = FindPivots(structureCandles);
        var (trendBias, trendDetail) = DetermineTrend(pivots);
        var atr = CalculateAtr(candles.TakeLast(Math.Min(candles.Length, 22)).ToArray());
        if (atr <= 0m)
            atr = Math.Max(latest.High - latest.Low, tickSize * 4m);

        var zones = BuildZones(
            market.Symbol,
            candles.TakeLast(ZoneLookback).ToArray(),
            Math.Max(0, structureCandles.Length - ZoneLookback),
            pivots,
            trendBias,
            atr,
            tickSize);
        var zoneChecks = zones
            .Select(zone => EvaluateZone(zone, previous, latest, tickSize, trendBias == "BUY"))
            .OrderByDescending(item => item.Pattern is not null)
            .ThenByDescending(item => item.Touched)
            .ThenBy(item => DistanceToZone(latest.Close, item.Zone))
            .ToArray();
        var selected = zoneChecks.FirstOrDefault();
        var zoneTouched = selected?.Touched == true;
        var pattern = selected?.Pattern;
        var structurePasses = trendBias is "BUY" or "SELL";
        var setupPasses = structurePasses && isRecent && zoneTouched && pattern is not null;

        var checks = new List<MethodologySignalCheck>
        {
            new("Трендова структура от swing върхове и дъна", structurePasses, trendDetail),
            new(
                "Pullback към подкрепа/съпротива или психологическо ниво",
                zoneTouched,
                selected is null
                    ? "Не е намерена зона около последните свещи."
                    : $"Зона {F(selected.Zone.Low)}–{F(selected.Zone.High)} · {selected.Zone.Source}{(zoneTouched ? " · достигната" : " · очаква се реакция")}."),
            new(
                "Price Action потвърждение",
                pattern is not null,
                pattern is null ? "Няма rejection, pin bar, engulfing или false breakout в зоната." : pattern),
            new(
                "Свежест на последната затворена свещ",
                isRecent,
                isRecent
                    ? $"Затворена {closedAt.ToString("dd.MM.yyyy HH:mm 'UTC'", CultureInfo.InvariantCulture)}."
                    : $"Последната свещ е затворена {closedAt.ToString("dd.MM.yyyy HH:mm 'UTC'", CultureInfo.InvariantCulture)}; изчакайте нови данни за {normalizedTimeframe}.")
        };

        if (!setupPasses || selected is null || pattern is null)
        {
            var waitMessage = !structurePasses
                ? "Няма потвърдена посока от последователността на swing върховете и дъната."
                : !isRecent
                    ? "Няма актуална затворена свещ за потвърждение на pullback."
                    : !zoneTouched
                        ? "Трендът е определен; очаква се pullback до близка ценова зона."
                        : "Ценовата зона е достигната, но няма потвърждение от Price Action.";
            return EmptyResult(market, normalizedTimeframe, generatedAtUtc, closedAt, trendBias, waitMessage, checks);
        }

        var isBuy = trendBias == "BUY";
        var zone = selected.Zone;
        var unit = GetStrategyUnit(market.Symbol, atr, tickSize);
        var currentPrice = market.Price > 0m ? market.Price : latest.Close;
        var entryLow = isBuy
            ? FloorToTick(currentPrice - unit * 10m, tickSize)
            : FloorToTick(currentPrice + unit * 3m, tickSize);
        var entryHigh = isBuy
            ? CeilingToTick(currentPrice - unit * 3m, tickSize)
            : CeilingToTick(currentPrice + unit * 10m, tickSize);
        var stopLoss = isBuy
            ? FloorToTick(entryLow - unit * 15m, tickSize)
            : CeilingToTick(entryHigh + unit * 15m, tickSize);
        var entry = (entryLow + entryHigh) / 2m;
        var risk = Math.Abs(entry - stopLoss);
        if (risk <= 0m)
        {
            return EmptyResult(
                market,
                normalizedTimeframe,
                generatedAtUtc,
                closedAt,
                trendBias,
                "Не може да се построи валидна дистанция между входната зона и Stop Loss.",
                checks);
        }

        var targets = BuildTargets(market.Symbol, pivots, isBuy, entryLow, entryHigh, risk, unit, tickSize);
        if (targets.Count != 6 || targets.Where((target, index) => index > 0 &&
                (target.Price - targets[index - 1].Price) * (isBuy ? 1m : -1m) <= 0m)
            .Any() || targets.Any(target => isBuy ? target.Price <= entryHigh : target.Price >= entryLow))
        {
            return EmptyResult(
                market,
                normalizedTimeframe,
                generatedAtUtc,
                closedAt,
                trendBias,
                "Целите не преминаха проверката за посока и последователност спрямо входната зона.",
                checks);
        }

        var setupType = $"Pullback към зона · {pattern}";
        var message = $"{trendBias} {market.Symbol} {normalizedTimeframe}: затворена свещ потвърди {pattern.ToLowerInvariant()} при {zone.Source}. Entry е на 3–10 ценови единици срещу позицията; целите са проверени спрямо цялата зона. Не се изпраща поръчка.";

        return new MethodologySignal(
            market.Symbol,
            normalizedTimeframe,
            generatedAtUtc,
            closedAt,
            trendBias,
            trendBias,
            true,
            setupType,
            entryLow,
            entryHigh,
            stopLoss,
            targets,
            checks,
            message);
    }

    private static MethodologySignal EmptyResult(
        MarketSnapshot market,
        string timeframe,
        DateTimeOffset generatedAtUtc,
        DateTimeOffset? closedAt,
        string trendBias,
        string message,
        IReadOnlyList<MethodologySignalCheck>? checks = null) => new(
            market.Symbol,
            timeframe,
            generatedAtUtc,
            closedAt,
            "WAIT",
            trendBias,
            false,
            "няма потвърден вход",
            null,
            null,
            null,
            [],
            checks ?? [new MethodologySignalCheck("Затворени свещи", false, message)],
            message);

    private static (string Bias, string Detail) DetermineTrend(IReadOnlyList<Pivot> pivots)
    {
        var highs = pivots.Where(pivot => pivot.IsHigh).TakeLast(2).ToArray();
        var lows = pivots.Where(pivot => !pivot.IsHigh).TakeLast(2).ToArray();
        if (highs.Length < 2 || lows.Length < 2)
            return ("WAIT", "Няма две потвърдени swing върхове и дъна за структурно сравнение.");

        var higherHighs = highs[1].Price > highs[0].Price;
        var higherLows = lows[1].Price > lows[0].Price;
        var lowerHighs = highs[1].Price < highs[0].Price;
        var lowerLows = lows[1].Price < lows[0].Price;
        if (higherHighs && higherLows)
            return ("BUY", $"Higher High {F(highs[0].Price)} → {F(highs[1].Price)} и Higher Low {F(lows[0].Price)} → {F(lows[1].Price)}.");
        if (lowerHighs && lowerLows)
            return ("SELL", $"Lower High {F(highs[0].Price)} → {F(highs[1].Price)} и Lower Low {F(lows[0].Price)} → {F(lows[1].Price)}.");
        return ("WAIT", "Swing върховете и дъната не потвърждават едновременно higher-high/higher-low или lower-high/lower-low структура.");
    }

    private static IReadOnlyList<Pivot> FindPivots(IReadOnlyList<Candle> candles)
    {
        var pivots = new List<Pivot>();
        for (var index = SwingSideBars; index < candles.Count - SwingSideBars; index++)
        {
            var current = candles[index];
            var previous = candles.Skip(index - SwingSideBars).Take(SwingSideBars);
            var following = candles.Skip(index + 1).Take(SwingSideBars);
            if (previous.All(candle => candle.High < current.High) && following.All(candle => candle.High <= current.High))
                pivots.Add(new Pivot(index, current.High, true));
            if (previous.All(candle => candle.Low > current.Low) && following.All(candle => candle.Low >= current.Low))
                pivots.Add(new Pivot(index, current.Low, false));
        }
        return pivots.OrderBy(pivot => pivot.Index).ToArray();
    }

    private static IReadOnlyList<PriceZone> BuildZones(
        string symbol,
        IReadOnlyList<Candle> recentCandles,
        int firstRecentPivotIndex,
        IReadOnlyList<Pivot> pivots,
        string trendBias,
        decimal atr,
        decimal tickSize)
    {
        if (trendBias is not ("BUY" or "SELL"))
            return [];

        var isBuy = trendBias == "BUY";
        var levels = pivots
            .Where(pivot => pivot.IsHigh != isBuy && pivot.Index >= firstRecentPivotIndex)
            .Select(pivot => new PriceLevel(pivot.Price, isBuy ? "swing support" : "swing resistance"))
            .ToList();

        var lower = recentCandles.Min(candle => candle.Low) - atr * 0.5m;
        var upper = recentCandles.Max(candle => candle.High) + atr * 0.5m;
        levels.AddRange(GetPsychologicalLevels(symbol, lower, upper));
        if (levels.Count == 0)
            return [];

        var padding = Math.Max(atr * 0.1m, tickSize * 2m);
        var mergeDistance = Math.Max(atr * 0.2m, tickSize * 4m);
        var zones = new List<PriceZone>();
        foreach (var group in ClusterLevels(levels, mergeDistance))
        {
            var low = group.Min(level => level.Price) - padding;
            var high = group.Max(level => level.Price) + padding;
            if (high - low > atr * 0.8m)
                continue;

            var sources = group.Select(level => level.Source).Distinct(StringComparer.Ordinal).ToArray();
            zones.Add(new PriceZone(
                FloorToTick(low, tickSize),
                CeilingToTick(high, tickSize),
                string.Join(" + ", sources)));
        }
        return zones;
    }

    private static IEnumerable<IReadOnlyList<PriceLevel>> ClusterLevels(
        IReadOnlyList<PriceLevel> levels,
        decimal mergeDistance)
    {
        var ordered = levels.OrderBy(level => level.Price).ToArray();
        var groups = new List<IReadOnlyList<PriceLevel>>();
        var current = new List<PriceLevel>();
        foreach (var level in ordered)
        {
            if (current.Count > 0 && level.Price - current[0].Price > mergeDistance)
            {
                groups.Add(current.ToArray());
                current.Clear();
            }
            current.Add(level);
        }
        if (current.Count > 0)
            groups.Add(current.ToArray());
        return groups;
    }

    private static ZoneEvaluation EvaluateZone(PriceZone zone, Candle previous, Candle latest, decimal tickSize, bool isBuy)
    {
        var touched = Intersects(zone, latest) || Intersects(zone, previous);
        var middle = (zone.Low + zone.High) / 2m;
        var body = Math.Max(Math.Abs(latest.Close - latest.Open), tickSize);
        var upperWick = latest.High - Math.Max(latest.Open, latest.Close);
        var lowerWick = Math.Min(latest.Open, latest.Close) - latest.Low;
        var isBearish = latest.Close < latest.Open && latest.Close < middle;
        var isBullish = latest.Close > latest.Open && latest.Close > middle;

        var bearishPin = isBearish && upperWick >= body * 1.5m && upperWick > lowerWick;
        var bullishPin = isBullish && lowerWick >= body * 1.5m && lowerWick > upperWick;
        var bearishEngulfing = latest.Close < latest.Open && previous.Close > previous.Open &&
            latest.Open >= previous.Close && latest.Close <= previous.Open;
        var bullishEngulfing = latest.Close > latest.Open && previous.Close < previous.Open &&
            latest.Open <= previous.Close && latest.Close >= previous.Open;
        var bearishFalseBreakout = latest.High > zone.High && latest.Close < zone.Low;
        var bullishFalseBreakout = latest.Low < zone.Low && latest.Close > zone.High;

        string? pattern = null;
        if (!isBuy && touched && bearishFalseBreakout)
            pattern = "false breakout над съпротива";
        else if (isBuy && touched && bullishFalseBreakout)
            pattern = "false breakout под подкрепа";
        else if (!isBuy && touched && bearishPin)
            pattern = "меча rejection / pin bar";
        else if (isBuy && touched && bullishPin)
            pattern = "бича rejection / pin bar";
        else if (!isBuy && touched && bearishEngulfing)
            pattern = "мечи engulfing";
        else if (isBuy && touched && bullishEngulfing)
            pattern = "бичи engulfing";

        return new ZoneEvaluation(zone, touched, pattern);
    }

    private static decimal GetStrategyUnit(string symbol, decimal atr, decimal tickSize) =>
        symbol.Contains("XAU", StringComparison.OrdinalIgnoreCase) ||
        symbol.Contains("GOLD", StringComparison.OrdinalIgnoreCase)
            ? 1m
            : Math.Max(tickSize, atr * 0.1m);

    private static IReadOnlyList<MethodologySignalTarget> BuildTargets(
        string symbol,
        IReadOnlyList<Pivot> pivots,
        bool isBuy,
        decimal entryLow,
        decimal entryHigh,
        decimal risk,
        decimal unit,
        decimal tickSize)
    {
        var direction = isBuy ? 1m : -1m;
        var targets = new List<MethodologySignalTarget>();
        var favorableEdge = isBuy ? entryHigh : entryLow;

        for (var index = 1; index <= 5; index++)
        {
            var rawPrice = favorableEdge + direction * unit * 3m * index;
            var price = direction > 0m ? CeilingToTick(rawPrice, tickSize) : FloorToTick(rawPrice, tickSize);
            targets.Add(new MethodologySignalTarget($"TP{index}", price, $"близка цел · +{3 * index} ценови единици"));
        }

        var lastNearTarget = targets[targets.Count - 1].Price;
        var maxStructuralDistance = risk * 6m;
        var structuralLevels = pivots
            .Where(pivot => pivot.IsHigh == isBuy)
            .Select(pivot => new PriceLevel(pivot.Price, isBuy ? "предишен swing връх" : "предишно swing дъно"))
            .Concat(GetPsychologicalLevels(
                symbol,
                Math.Min(favorableEdge, favorableEdge + direction * maxStructuralDistance),
                Math.Max(favorableEdge, favorableEdge + direction * maxStructuralDistance)))
            .Select(level => new PriceLevelTarget(
                isBuy ? CeilingToTick(level.Price, tickSize) : FloorToTick(level.Price, tickSize),
                level.Source))
            .Where(level => (level.Price - lastNearTarget) * direction >= unit * 3m)
            .Where(level => (level.Price - (entryLow + entryHigh) / 2m) * direction > 0m)
            .Where(level => Math.Abs(level.Price - (entryLow + entryHigh) / 2m) <= maxStructuralDistance)
            .OrderBy(level => Math.Abs(level.Price - lastNearTarget))
            .ToArray();

        if (structuralLevels.Length > 0)
        {
            targets.Add(new MethodologySignalTarget("TP6", structuralLevels[0].Price, structuralLevels[0].Source));
        }
        else
        {
            var fallbackPrice = favorableEdge + direction * unit * 24m;
            var price = direction > 0m ? CeilingToTick(fallbackPrice, tickSize) : FloorToTick(fallbackPrice, tickSize);
            targets.Add(new MethodologySignalTarget("TP6", price, "далечна резервна цел · 24 ценови единици"));
        }

        return targets;
    }

    private static IEnumerable<PriceLevel> GetPsychologicalLevels(string symbol, decimal lower, decimal upper)
    {
        if (!symbol.Contains("XAU", StringComparison.OrdinalIgnoreCase) &&
            !symbol.Contains("GOLD", StringComparison.OrdinalIgnoreCase))
            return [];

        var levels = new List<PriceLevel>();
        foreach (var step in new[] { 10m, 50m })
        {
            var first = decimal.Ceiling(lower / step) * step;
            for (var price = first; price <= upper; price += step)
                levels.Add(new PriceLevel(price, step == 50m ? "психологическо ниво $50" : "психологическо ниво $10"));
        }
        return levels;
    }

    private static decimal CalculateAtr(IReadOnlyList<Candle> candles)
    {
        if (candles.Count == 0)
            return 0m;

        var ranges = new decimal[candles.Count];
        for (var index = 0; index < candles.Count; index++)
        {
            ranges[index] = index == 0
                ? candles[index].High - candles[index].Low
                : Math.Max(
                    candles[index].High - candles[index].Low,
                    Math.Max(
                        Math.Abs(candles[index].High - candles[index - 1].Close),
                        Math.Abs(candles[index].Low - candles[index - 1].Close)));
        }
        return ranges.Average();
    }

    private static bool Intersects(PriceZone zone, Candle candle) => candle.High >= zone.Low && candle.Low <= zone.High;

    private static decimal DistanceToZone(decimal price, PriceZone zone) =>
        price < zone.Low ? zone.Low - price : price > zone.High ? price - zone.High : 0m;

    private static bool IsValidCandle(Candle candle) =>
        candle.Open > 0m && candle.High >= Math.Max(candle.Open, candle.Close) &&
        candle.Low <= Math.Min(candle.Open, candle.Close) && candle.High >= candle.Low && candle.Close > 0m;

    private static decimal FloorToTick(decimal price, decimal tickSize) => Math.Floor(price / tickSize) * tickSize;

    private static decimal CeilingToTick(decimal price, decimal tickSize) => Math.Ceiling(price / tickSize) * tickSize;

    private static string F(decimal price) => price.ToString("N2", CultureInfo.InvariantCulture);

    private sealed record Pivot(int Index, decimal Price, bool IsHigh);
    private sealed record PriceLevel(decimal Price, string Source);
    private sealed record PriceZone(decimal Low, decimal High, string Source);
    private sealed record ZoneEvaluation(PriceZone Zone, bool Touched, string? Pattern);
    private sealed record PriceLevelTarget(decimal Price, string Source);
}
