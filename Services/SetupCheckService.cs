using XYN_Trader.Models;

namespace XYN_Trader.Services;

public sealed class SetupCheckService(
    Mt5MarketDataProvider marketProvider,
    FredMarketDataProvider fredProvider,
    EconomicCalendarService calendarService,
    NewsFeedService newsFeedService)
{
    private const int MinimumCandles = 40;
    private const decimal PlannedRiskPercent = 0.5m;

    private static readonly string[] ImportantEventTerms =
    [
        "fomc", "federal reserve rate", "rate decision", "interest rate decision", "cpi", "consumer price",
        "pce", "inflation", "nonfarm", "payroll", "employment situation", "unemployment rate", "jobs report"
    ];

    public async Task<SetupCheckReport> AnalyzeAsync(string timeframe, CancellationToken cancellationToken = default)
    {
        var selectedTimeframe = NormalizeTimeframe(timeframe);
        var chartTask = marketProvider.GetSnapshotAsync(selectedTimeframe, cancellationToken);
        var h4Task = selectedTimeframe == "H4"
            ? chartTask
            : marketProvider.GetSnapshotAsync("H4", cancellationToken);
        var d1Task = selectedTimeframe == "D1"
            ? chartTask
            : marketProvider.GetSnapshotAsync("D1", cancellationToken);
        var macroTask = fredProvider.GetCrossMarketContextAsync(cancellationToken);
        var calendarTask = calendarService.GetLatestAsync(7, cancellationToken: cancellationToken);
        var newsTask = newsFeedService.GetLatestAsync(cancellationToken: cancellationToken);

        await Task.WhenAll(chartTask, h4Task, d1Task, macroTask, calendarTask, newsTask);

        var chartMarket = await chartTask;
        var h4Market = await h4Task;
        var d1Market = await d1Task;
        var macro = await macroTask;
        var calendar = await calendarTask;
        var news = await newsTask;
        var now = DateTimeOffset.UtcNow;

        var chartCandles = chartMarket.Snapshot is null
            ? []
            : ClosedCandles(chartMarket.Snapshot.Candles, selectedTimeframe, now);
        var h4Candles = h4Market.Snapshot is null
            ? []
            : ClosedCandles(h4Market.Snapshot.Candles, "H4", now);
        var d1Candles = d1Market.Snapshot is null
            ? []
            : ClosedCandles(d1Market.Snapshot.Candles, "D1", now);

        var h4Trend = AnalyzeTrend("H4", h4Candles);
        var d1Trend = AnalyzeTrend("D1", d1Candles);
        var alignedDirection = h4Trend.Direction != "NEUTRAL" && h4Trend.Direction == d1Trend.Direction
            ? h4Trend.Direction
            : "NEUTRAL";
        var context = BuildContext(macro, calendar, news, now);

        if (chartMarket.Snapshot is null || chartCandles.Count < MinimumCandles)
        {
            return EmptyReport(
                selectedTimeframe,
                chartMarket,
                h4Trend,
                d1Trend,
                context,
                chartCandles,
                chartMarket.Message ?? $"Нужни са поне {MinimumCandles} затворени свещи за проверката.");
        }

        var atr = CalculateAtr(chartCandles);
        if (atr <= 0m)
            return EmptyReport(selectedTimeframe, chartMarket, h4Trend, d1Trend, context, chartCandles, "ATR не може да се изчисли от наличните свещи.");

        var (momentumDirection, momentumSummary) = AnalyzeMomentum(chartCandles, atr);
        context = context with { MomentumDirection = momentumDirection, MomentumSummary = momentumSummary };
        var levels = BuildLevels(chartCandles, d1Candles, atr, chartMarket.Snapshot.Price);
        var patterns = DetectPatterns(chartCandles, levels, atr);
        var recentConfirmed = patterns
            .Where(pattern => pattern.Status == "ПОТВЪРДЕНА" && pattern.Direction is "BUY" or "SELL")
            .Where(pattern => chartCandles[^1].TimeUtc - pattern.SignalUtc <= CandleDuration(selectedTimeframe) * 4)
            .OrderByDescending(pattern => pattern.SignalUtc)
            .ToArray();
        var alignedPatterns = recentConfirmed.Where(pattern => pattern.Direction == alignedDirection).ToArray();
        var recentPattern = recentConfirmed.FirstOrDefault();
        var candidate = alignedPatterns.FirstOrDefault(pattern => HasLevelConfluence(pattern, levels, atr, chartMarket.Snapshot.Price));
        var levelConfluence = candidate is not null;
        var risk = BuildRiskPlan(candidate, chartCandles, levels, atr, chartMarket.Snapshot.Price);

        var stale = chartMarket.Freshness != MarketFreshness.Fresh ||
            h4Market.Freshness != MarketFreshness.Fresh || d1Market.Freshness != MarketFreshness.Fresh;
        var newsHighRisk = news.Available &&
            (news.RiskScore >= 70 || string.Equals(news.RiskLevel, "Висок", StringComparison.OrdinalIgnoreCase));
        var trendAligned = alignedDirection != "NEUTRAL";
        var calendarClear = context.CalendarAvailable && !context.ImportantEventSoon;
        var macroAvailable = macro.DollarIndex is not null && macro.TreasuryYield is not null;
        var momentumAligned = momentumDirection == "NEUTRAL" || momentumDirection == alignedDirection;
        var macroAligned = context.MacroTone != "НАСРЕЩЕН";
        var contextClear = macroAvailable && macroAligned && calendarClear && !newsHighRisk && momentumAligned;
        var isTradeReady = !stale && trendAligned && candidate is not null && levelConfluence &&
            contextClear && risk.IsValid;

        var reason = BuildDecisionReason(
            stale,
            trendAligned,
            candidate,
            recentPattern,
            levelConfluence,
            momentumAligned,
            context,
            newsHighRisk,
            risk);
        var decision = isTradeReady
            ? $"КАНДИДАТ {candidate!.Direction}"
            : stale || context.ImportantEventSoon || newsHighRisk
                ? "ПРОПУСНИ СДЕЛКАТА"
                : "ИЗЧАКАЙ";

        var checks = new[]
        {
            new SetupCheckItem(
                "Тренд H4 + D1",
                trendAligned ? "ПОТВЪРДЕНО" : "ИЗЧАКАЙ",
                $"H4: {TrendLabel(h4Trend.Direction)} · D1: {TrendLabel(d1Trend.Direction)}"),
            new SetupCheckItem(
                "Ясна формация",
                recentPattern is null ? "НЕ Е НАМЕРЕНА" : recentPattern.Status,
                recentPattern?.Name ?? "Няма скорошна формация с потвърдено затваряне."),
            new SetupCheckItem(
                "Силно ниво",
                levelConfluence ? "ПОТВЪРДЕНО" : "ИЗЧАКАЙ",
                candidate is null ? "Формацията няма потвърдено съвпадение с дневно, swing или психологическо ниво." : FindConfluenceName(candidate, levels, atr, chartMarket.Snapshot.Price)),
            new SetupCheckItem(
                "Затваряне / retest",
                recentPattern is null ? "НЕ Е ПОТВЪРДЕНО" : recentPattern.RetestConfirmed ? "RETEST" : "ЗАТВАРЯНЕ",
                recentPattern is null ? "Няма затворена свещ извън формацията." : recentPattern.Summary),
            new SetupCheckItem(
                "Долар · доходност · новини",
                context.ImportantEventSoon || newsHighRisk ? "РИСК" : !momentumAligned || !macroAligned ? "ИЗЧАКАЙ" : contextClear ? "ПОТВЪРДЕНО" : "НЕПЪЛНО",
                context.MomentumSummary + " " + context.MacroSummary + " " + context.CalendarSummary + (newsHighRisk ? $" Новинарски риск: {news.RiskSummary}" : string.Empty)),
            new SetupCheckItem(
                "Риск и R:R",
                risk.IsValid ? "ПОТВЪРДЕНО" : "ИЗЧАКАЙ",
                risk.Summary)
        };

        return new SetupCheckReport(
            now,
            chartMarket.Snapshot.Symbol,
            selectedTimeframe,
            chartMarket.Source ?? Mt5MarketDataProvider.SourceName,
            stale ? "ОСТАРЕЛИ" : "АКТУАЛНИ",
            true,
            chartCandles.Count,
            chartMarket.Snapshot.Price,
            h4Trend,
            d1Trend,
            chartCandles,
            patterns,
            levels,
            checks,
            context,
            risk,
            isTradeReady,
            decision,
            reason);
    }

    private static SetupCheckReport EmptyReport(
        string timeframe,
        MarketDataResult market,
        SetupCheckTrend h4Trend,
        SetupCheckTrend d1Trend,
        SetupCheckContext context,
        IReadOnlyList<Candle> candles,
        string reason)
    {
        var unavailableRisk = new SetupCheckRiskPlan(
            "NEUTRAL", null, null, null, null, null, PlannedRiskPercent, false,
            "Няма потвърден setup за изчисляване на вход, стоп и цел.");
        var checks = new[]
        {
            new SetupCheckItem("Тренд H4 + D1", "НЕПЪЛНО", $"H4: {TrendLabel(h4Trend.Direction)} · D1: {TrendLabel(d1Trend.Direction)}"),
            new SetupCheckItem("Ясна формация", "НЕ Е НАМЕРЕНА", reason),
            new SetupCheckItem("Силно ниво", "НЕПЪЛНО", "Нужни са актуални свещи за нивата."),
            new SetupCheckItem("Затваряне / retest", "НЕПЪЛНО", "Няма достатъчно свещи за потвърждение."),
            new SetupCheckItem("Долар · доходност · новини", "НЕПЪЛНО", context.MacroSummary + " " + context.CalendarSummary),
            new SetupCheckItem("Риск и R:R", "НЕПЪЛНО", unavailableRisk.Summary)
        };
        return new SetupCheckReport(
            DateTimeOffset.UtcNow,
            market.Snapshot?.Symbol ?? "XAUUSD",
            timeframe,
            market.Source ?? Mt5MarketDataProvider.SourceName,
            "НЕПОТВЪРДЕНИ",
            false,
            candles.Count,
            market.Snapshot?.Price,
            h4Trend,
            d1Trend,
            candles,
            [],
            [],
            checks,
            context,
            unavailableRisk,
            false,
            "ИЗЧАКАЙ",
            reason);
    }

    private static SetupCheckContext BuildContext(
        CrossMarketTrendContext macro,
        EconomicCalendarSnapshot calendar,
        NewsFeedSnapshot news,
        DateTimeOffset now)
    {
        var importantEvent = calendar.Events
            .Where(item => IsImportantEvent(item.Title, item.Category))
            .Select(item => new
            {
                Event = item,
                At = item.ScheduledAtUtc ?? (item.EventDate == DateOnly.FromDateTime(now.UtcDateTime)
                    ? now
                    : (DateTimeOffset?)null)
            })
            .Where(item => item.At is { } time && time >= now && time <= now.AddHours(4))
            .OrderBy(item => item.At)
            .FirstOrDefault();

        var dollar = macro.DollarIndex;
        var yield = macro.TreasuryYield;
        var dollarUp = dollar is not null && dollar.Ema20 > dollar.Ema50;
        var dollarDown = dollar is not null && dollar.Ema20 < dollar.Ema50;
        var yieldUp = yield is not null && yield.Ema20 > yield.Ema50;
        var yieldDown = yield is not null && yield.Ema20 < yield.Ema50;
        var macroTone = dollarDown && yieldDown
            ? "ПОДКРЕПЯЩ"
            : dollarUp && yieldUp
                ? "НАСРЕЩЕН"
                : dollar is null || yield is null ? "НЕДОСТЪПЕН" : "СМЕСЕН";
        var dollarText = dollar is null
            ? "USD индекс: няма FRED данни."
            : $"USD broad ({dollar.SeriesId ?? "FRED"}) {dollar.Price.ToString("N2", System.Globalization.CultureInfo.GetCultureInfo("bg-BG"))} · {(dollarUp ? "възходящ" : dollarDown ? "низходящ" : "неутрален")} тренд.";
        var yieldText = yield is null
            ? "Доходност US10Y: няма FRED данни."
            : $"US10Y {yield.Price.ToString("N2", System.Globalization.CultureInfo.GetCultureInfo("bg-BG"))}% · {(yieldUp ? "възходящ" : yieldDown ? "низходящ" : "неутрален")} тренд.";
        var calendarSummary = !calendar.Available
            ? "Официалният календар не е достъпен; изчакай преди вход."
            : importantEvent is not null
                ? $"Предстои важна новина: {importantEvent.Event.Title}."
                : calendar.IsStale
                    ? "Календарът е със стари данни; изчакай потвърждение."
                    : "Няма важна новина в следващите 4 часа.";
        var newsSummary = news.Available
            ? news.RiskSummary
            : news.Message ?? "Няма потвърдени новинарски заглавия.";
        var available = dollar is not null && yield is not null && calendar.Available && !calendar.IsStale;
        return new SetupCheckContext(
            available,
            calendar.Available,
            calendar.IsStale,
            importantEvent is not null,
            calendarSummary,
            importantEvent?.At,
            importantEvent?.Event.Title,
            dollar,
            yield,
            macroTone,
            dollarText + " " + yieldText,
            "NEUTRAL",
            "Импулс: няма достатъчно затворени свещи за оценка.",
            news.Available ? news.RiskLevel : "НЕИЗВЕСТЕН",
            news.RiskScore,
            newsSummary);
    }

    private static SetupCheckTrend AnalyzeTrend(string timeframe, IReadOnlyList<Candle> candles)
    {
        var swings = FindSwings(candles, 3, 240);
        var highs = swings.Where(swing => swing.IsHigh).TakeLast(2).ToArray();
        var lows = swings.Where(swing => !swing.IsHigh).TakeLast(2).ToArray();
        DateTimeOffset? updatedAt = candles.Count == 0 ? null : candles[^1].TimeUtc;
        if (highs.Length < 2 || lows.Length < 2)
            return new SetupCheckTrend(timeframe, "NEUTRAL", "Няма достатъчно потвърдени върхове и дъна.", highs.Length, lows.Length, updatedAt);

        var tolerance = candles.Count >= 15 ? CalculateAtr(candles) * 0.08m : 0m;
        var higherHigh = highs[1].Price > highs[0].Price + tolerance;
        var higherLow = lows[1].Price > lows[0].Price + tolerance;
        var lowerHigh = highs[1].Price < highs[0].Price - tolerance;
        var lowerLow = lows[1].Price < lows[0].Price - tolerance;
        if (higherHigh && higherLow)
            return new SetupCheckTrend(timeframe, "UP", "Последователност от по-високи върхове и дъна.", highs.Length, lows.Length, updatedAt);
        if (lowerHigh && lowerLow)
            return new SetupCheckTrend(timeframe, "DOWN", "Последователност от по-ниски върхове и дъна.", highs.Length, lows.Length, updatedAt);
        return new SetupCheckTrend(timeframe, "NEUTRAL", "Върховете и дъната не потвърждават обща посока.", highs.Length, lows.Length, updatedAt);
    }

    private static IReadOnlyList<SetupCheckLevel> BuildLevels(
        IReadOnlyList<Candle> candles,
        IReadOnlyList<Candle> dailyCandles,
        decimal atr,
        decimal currentPrice)
    {
        var candidates = new List<(SetupCheckLevel Level, int Priority)>();
        if (dailyCandles.Count > 0)
        {
            var previousDay = dailyCandles[^1];
            candidates.Add((new SetupCheckLevel("Предходен дневен връх", "resistance", previousDay.High, Math.Abs(previousDay.High - currentPrice) <= atr), 4));
            candidates.Add((new SetupCheckLevel("Предходно дневно дъно", "support", previousDay.Low, Math.Abs(previousDay.Low - currentPrice) <= atr), 4));
        }

        var recent = candles.TakeLast(160).ToArray();
        var swings = FindSwings(recent, 2, 160);
        foreach (var swing in swings.TakeLast(14))
        {
            if (Math.Abs(swing.Price - currentPrice) > atr * 4m)
                continue;
            candidates.Add((new SetupCheckLevel(
                swing.IsHigh ? "Swing съпротива" : "Swing подкрепа",
                swing.IsHigh ? "resistance" : "support",
                swing.Price,
                Math.Abs(swing.Price - currentPrice) <= atr), 2));
        }

        if (currentPrice > 0m)
        {
            var nearestHundred = decimal.Round(currentPrice / 100m, 0, MidpointRounding.AwayFromZero) * 100m;
            for (var offset = -2; offset <= 2; offset++)
            {
                var price = nearestHundred + offset * 100m;
                if (Math.Abs(price - currentPrice) > atr * 2.5m)
                    continue;
                candidates.Add((new SetupCheckLevel(
                    $"Психологическо {price.ToString("N0", System.Globalization.CultureInfo.GetCultureInfo("bg-BG"))}",
                    "psychological",
                    price,
                    Math.Abs(price - currentPrice) <= atr), 1));
            }
        }

        var selected = new List<(SetupCheckLevel Level, int Priority)>();
        foreach (var candidate in candidates.OrderByDescending(item => item.Priority))
        {
            if (selected.Any(item => Math.Abs(item.Level.Price - candidate.Level.Price) <= atr * 0.1m))
                continue;
            selected.Add(candidate);
        }
        return selected
            .OrderBy(item => item.Level.Price)
            .Select(item => item.Level)
            .ToArray();
    }

    private static IReadOnlyList<SetupCheckPattern> DetectPatterns(
        IReadOnlyList<Candle> candles,
        IReadOnlyList<SetupCheckLevel> levels,
        decimal atr)
    {
        var patterns = new List<SetupCheckPattern>();
        var swings = FindSwings(candles, 2, 140);
        AddDoublePattern(patterns, candles, swings, atr, isTop: true);
        AddDoublePattern(patterns, candles, swings, atr, isTop: false);
        AddHeadAndShoulders(patterns, candles, swings, atr, isTop: true);
        AddHeadAndShoulders(patterns, candles, swings, atr, isTop: false);
        AddTriangle(patterns, candles, swings, atr);
        AddFlag(patterns, candles, atr);
        AddConsolidationBreakout(patterns, candles, atr);
        AddZoneRejection(patterns, candles, levels, atr);
        return patterns
            .OrderByDescending(pattern => pattern.SignalUtc)
            .ThenBy(pattern => pattern.Status == "ПОТВЪРДЕНА" ? 0 : 1)
            .Take(8)
            .ToArray();
    }

    private static void AddDoublePattern(
        ICollection<SetupCheckPattern> patterns,
        IReadOnlyList<Candle> candles,
        IReadOnlyList<SwingPoint> swings,
        decimal atr,
        bool isTop)
    {
        var points = swings.Where(swing => swing.IsHigh == isTop).TakeLast(10).ToArray();
        if (points.Length < 2)
            return;
        var last = points[^1];
        var previous = points.Take(points.Length - 1).LastOrDefault(point =>
            last.Index - point.Index is >= 5 and <= 80 &&
            candles.Count - last.Index <= 32 &&
            Math.Abs(last.Price - point.Price) <= Math.Max(atr * 0.4m, last.Price * 0.00025m));
        if (previous is null)
            return;

        var gap = last.Index - previous.Index;
        var between = candles.Skip(previous.Index + 1).Take(gap - 1).ToArray();
        if (between.Length == 0)
            return;
        var neckline = isTop ? between.Min(candle => candle.Low) : between.Max(candle => candle.High);
        var latest = candles[^1];
        var breached = isTop ? latest.Close < neckline : latest.Close > neckline;
        var invalidated = isTop ? latest.Close > Math.Max(last.Price, previous.Price) + atr * 0.1m :
            latest.Close < Math.Min(last.Price, previous.Price) - atr * 0.1m;
        var firstBreak = FindBreakIndex(candles, last.Index, neckline, isTop);
        var signalIndex = breached && firstBreak >= 0 ? firstBreak : candles.Count - 1;
        var retest = breached && HasRetest(candles, firstBreak, neckline, isTop, atr);
        var direction = isTop ? "SELL" : "BUY";
        patterns.Add(new SetupCheckPattern(
            isTop ? "double-top" : "double-bottom",
            isTop ? "Двоен връх" : "Двойно дъно",
            invalidated ? "NEUTRAL" : direction,
            invalidated ? "НЕВАЛИДНА" : breached ? "ПОТВЪРДЕНА" : "ИЗЧАКВА",
            invalidated ? "Затваряне отвъд върховете/дъната обезсилва формацията." :
                breached ? retest ? "Затваряне извън neckline и успешно отхвърляне при retest." : "Затворена свещ проби neckline." : "Изчакай затваряне на свещ отвъд neckline.",
            candles[previous.Index].TimeUtc,
            candles[signalIndex].TimeUtc,
            neckline,
            isTop ? Math.Max(last.Price, previous.Price) + atr * 0.1m : Math.Min(last.Price, previous.Price) - atr * 0.1m,
            retest,
            [
                new SetupCheckPoint(candles[previous.Index].TimeUtc, previous.Price, isTop ? "Връх 1" : "Дъно 1", direction),
                new SetupCheckPoint(candles[last.Index].TimeUtc, last.Price, isTop ? "Връх 2" : "Дъно 2", direction, breached)
            ],
            [new SetupCheckLine("Neckline", candles[previous.Index].TimeUtc, neckline, candles[^1].TimeUtc, neckline, isTop ? "#f07d68" : "#84bf59", "dashed")]));
    }

    private static void AddHeadAndShoulders(
        ICollection<SetupCheckPattern> patterns,
        IReadOnlyList<Candle> candles,
        IReadOnlyList<SwingPoint> swings,
        decimal atr,
        bool isTop)
    {
        var points = swings.Where(swing => swing.IsHigh == isTop && candles.Count - swing.Index <= 55).TakeLast(3).ToArray();
        if (points.Length < 3)
            return;
        var left = points[0];
        var head = points[1];
        var right = points[2];
        var shoulderTolerance = Math.Max(atr * 0.7m, head.Price * 0.0004m);
        var shoulderMatch = Math.Abs(left.Price - right.Price) <= shoulderTolerance;
        var headAbove = isTop
            ? head.Price > Math.Max(left.Price, right.Price) + atr * 0.4m
            : head.Price < Math.Min(left.Price, right.Price) - atr * 0.4m;
        if (!shoulderMatch || !headAbove || candles.Count - right.Index > 28)
            return;

        var firstNeck = isTop
            ? candles.Skip(left.Index).Take(head.Index - left.Index + 1).Min(candle => candle.Low)
            : candles.Skip(left.Index).Take(head.Index - left.Index + 1).Max(candle => candle.High);
        var secondNeck = isTop
            ? candles.Skip(head.Index).Take(right.Index - head.Index + 1).Min(candle => candle.Low)
            : candles.Skip(head.Index).Take(right.Index - head.Index + 1).Max(candle => candle.High);
        var neckline = (firstNeck + secondNeck) / 2m;
        var breached = isTop ? candles[^1].Close < neckline : candles[^1].Close > neckline;
        var invalidated = isTop ? candles[^1].Close > head.Price + atr * 0.1m : candles[^1].Close < head.Price - atr * 0.1m;
        var breakIndex = FindBreakIndex(candles, right.Index, neckline, isTop);
        var retest = breached && HasRetest(candles, breakIndex, neckline, isTop, atr);
        var direction = isTop ? "SELL" : "BUY";
        patterns.Add(new SetupCheckPattern(
            isTop ? "head-shoulders" : "inverse-head-shoulders",
            isTop ? "Глава и рамене" : "Обърната глава и рамене",
            invalidated ? "NEUTRAL" : direction,
            invalidated ? "НЕВАЛИДНА" : breached ? "ПОТВЪРДЕНА" : "ИЗЧАКВА",
            invalidated ? "Затваряне отвъд главата обезсилва формацията." :
                breached ? retest ? "Neckline е пробита със затваряне и retest е отхвърлен." : "Затворена свещ е отвъд neckline." : "Изчакай затваряне отвъд neckline.",
            candles[left.Index].TimeUtc,
            candles[breached && breakIndex >= 0 ? breakIndex : candles.Count - 1].TimeUtc,
            neckline,
            isTop ? head.Price + atr * 0.1m : head.Price - atr * 0.1m,
            retest,
            [
                new SetupCheckPoint(candles[left.Index].TimeUtc, left.Price, "Ляво рамо", direction),
                new SetupCheckPoint(candles[head.Index].TimeUtc, head.Price, "Глава", direction),
                new SetupCheckPoint(candles[right.Index].TimeUtc, right.Price, "Дясно рамо", direction, breached)
            ],
            [new SetupCheckLine("Neckline", candles[left.Index].TimeUtc, firstNeck, candles[right.Index].TimeUtc, secondNeck, isTop ? "#f07d68" : "#84bf59", "dashed")]));
    }

    private static void AddTriangle(
        ICollection<SetupCheckPattern> patterns,
        IReadOnlyList<Candle> candles,
        IReadOnlyList<SwingPoint> swings,
        decimal atr)
    {
        var windowStart = Math.Max(0, candles.Count - 55);
        var highs = swings.Where(point => point.IsHigh && point.Index >= windowStart).TakeLast(3).ToArray();
        var lows = swings.Where(point => !point.IsHigh && point.Index >= windowStart).TakeLast(3).ToArray();
        if (highs.Length < 2 || lows.Length < 2)
            return;
        var highFirst = highs[0];
        var highLast = highs[^1];
        var lowFirst = lows[0];
        var lowLast = lows[^1];
        if (highLast.Index <= highFirst.Index || lowLast.Index <= lowFirst.Index)
            return;
        var upperSlope = (highLast.Price - highFirst.Price) / (highLast.Index - highFirst.Index);
        var lowerSlope = (lowLast.Price - lowFirst.Price) / (lowLast.Index - lowFirst.Index);
        var firstWidth = highFirst.Price - lowFirst.Price;
        var upperNow = Project(highFirst, upperSlope, candles.Count - 1);
        var lowerNow = Project(lowFirst, lowerSlope, candles.Count - 1);
        var nowWidth = upperNow - lowerNow;
        var converging = upperSlope < -atr * 0.002m && lowerSlope > atr * 0.002m &&
            firstWidth > 0m && nowWidth > 0m && nowWidth < firstWidth * 0.8m;
        if (!converging)
            return;

        var latest = candles[^1];
        var previousUpper = Project(highFirst, upperSlope, candles.Count - 2);
        var previousLower = Project(lowFirst, lowerSlope, candles.Count - 2);
        var breakoutUp = latest.Close > upperNow && candles[^2].Close <= previousUpper;
        var breakoutDown = latest.Close < lowerNow && candles[^2].Close >= previousLower;
        var invalidated = breakoutUp || breakoutDown;
        var direction = breakoutUp ? "BUY" : breakoutDown ? "SELL" : "NEUTRAL";
        var invalidation = breakoutUp ? lowerNow : breakoutDown ? upperNow : lowerNow;
        patterns.Add(new SetupCheckPattern(
            "triangle",
            "Сходящ се триъгълник",
            direction,
            invalidated ? "ПОТВЪРДЕНА" : "ИЗЧАКВА",
            breakoutUp || breakoutDown ? "Затваряне извън сходящия диапазон." : "Линиите се сближават; изчакай затваряне извън формацията.",
            candles[Math.Min(highFirst.Index, lowFirst.Index)].TimeUtc,
            candles[^1].TimeUtc,
            breakoutUp ? upperNow : lowerNow,
            invalidation,
            false,
            [
                new SetupCheckPoint(candles[highFirst.Index].TimeUtc, highFirst.Price, "По-нисък връх", direction),
                new SetupCheckPoint(candles[highLast.Index].TimeUtc, highLast.Price, "Връх", direction),
                new SetupCheckPoint(candles[lowFirst.Index].TimeUtc, lowFirst.Price, "По-високо дъно", direction),
                new SetupCheckPoint(candles[lowLast.Index].TimeUtc, lowLast.Price, "Дъно", direction, invalidated)
            ],
            [
                new SetupCheckLine("Горна граница", candles[highFirst.Index].TimeUtc, highFirst.Price, candles[^1].TimeUtc, upperNow, "#d2a84e", "dashed"),
                new SetupCheckLine("Долна граница", candles[lowFirst.Index].TimeUtc, lowFirst.Price, candles[^1].TimeUtc, lowerNow, "#d2a84e", "dashed")
            ]));
    }

    private static void AddFlag(ICollection<SetupCheckPattern> patterns, IReadOnlyList<Candle> candles, decimal atr)
    {
        if (candles.Count < 35)
            return;
        var start = candles.Count - 15;
        var impulseStart = candles.Count - 34;
        var impulse = candles[^15].Close - candles[impulseStart].Close;
        var bullish = impulse >= atr * 2.5m;
        var bearish = impulse <= -atr * 2.5m;
        if (!bullish && !bearish)
            return;

        var flagBars = candles.Skip(start).Take(14).ToArray();
        var flagHigh = flagBars.Max(candle => candle.High);
        var flagLow = flagBars.Min(candle => candle.Low);
        if (flagHigh - flagLow > atr * 3m)
            return;
        var firstHighIndex = start + Array.FindIndex(flagBars, candle => candle.High == flagHigh);
        var firstLowIndex = start + Array.FindIndex(flagBars, candle => candle.Low == flagLow);
        var latest = candles[^1];
        var breakout = bullish
            ? latest.Close > flagHigh && candles[^2].Close <= flagHigh
            : latest.Close < flagLow && candles[^2].Close >= flagLow;
        var adverseBreak = bullish ? latest.Close < flagLow : latest.Close > flagHigh;
        var direction = adverseBreak ? "NEUTRAL" : bullish ? "BUY" : "SELL";
        patterns.Add(new SetupCheckPattern(
            bullish ? "bull-flag" : "bear-flag",
            bullish ? "Бичи флаг" : "Мечи флаг",
            direction,
            adverseBreak ? "НЕВАЛИДНА" : breakout ? "ПОТВЪРДЕНА" : "ИЗЧАКВА",
            adverseBreak ? "Затварянето е срещу посоката на импулса." : breakout ? "Пробивът на флага е потвърден със затваряне." : "Импулсът е последван от консолидация; изчакай затваряне извън флага.",
            candles[impulseStart].TimeUtc,
            candles[^1].TimeUtc,
            bullish ? flagHigh : flagLow,
            bullish ? flagLow - atr * 0.1m : flagHigh + atr * 0.1m,
            false,
            [
                new SetupCheckPoint(candles[impulseStart].TimeUtc, candles[impulseStart].Close, "Импулс", bullish ? "BUY" : "SELL"),
                new SetupCheckPoint(candles[bullish ? firstLowIndex : firstHighIndex].TimeUtc, bullish ? flagLow : flagHigh, "Флаг", direction, breakout)
            ],
            [
                new SetupCheckLine("Горна граница", candles[start].TimeUtc, flagHigh, candles[^1].TimeUtc, flagHigh, "#d2a84e", "dashed"),
                new SetupCheckLine("Долна граница", candles[start].TimeUtc, flagLow, candles[^1].TimeUtc, flagLow, "#d2a84e", "dashed")
            ]));
    }

    private static void AddConsolidationBreakout(ICollection<SetupCheckPattern> patterns, IReadOnlyList<Candle> candles, decimal atr)
    {
        if (candles.Count < 26)
            return;
        var start = candles.Count - 21;
        var rangeBars = candles.Skip(start).Take(20).ToArray();
        var rangeHigh = rangeBars.Max(candle => candle.High);
        var rangeLow = rangeBars.Min(candle => candle.Low);
        if (rangeHigh - rangeLow > atr * 5m)
            return;

        var latest = candles[^1];
        var previous = candles[^2];
        var breakoutUp = latest.Close > rangeHigh && previous.Close <= rangeHigh;
        var breakoutDown = latest.Close < rangeLow && previous.Close >= rangeLow;
        var recentRetestUp = breakoutUp && HasRetest(candles, candles.Count - 1, rangeHigh, isTop: false, atr);
        var recentRetestDown = breakoutDown && HasRetest(candles, candles.Count - 1, rangeLow, isTop: true, atr);
        var direction = breakoutUp ? "BUY" : breakoutDown ? "SELL" : "NEUTRAL";
        var boundary = breakoutDown ? rangeLow : rangeHigh;
        patterns.Add(new SetupCheckPattern(
            "consolidation-breakout",
            "Пробив от консолидация",
            direction,
            breakoutUp || breakoutDown ? "ПОТВЪРДЕНА" : "ИЗЧАКВА",
            breakoutUp || breakoutDown
                ? (recentRetestUp || recentRetestDown ? "Затваряне извън диапазона и retest." : "Затворена свещ пресече границата на диапазона.")
                : "Консолидацията още не е пробита със затваряне.",
            candles[start].TimeUtc,
            candles[^1].TimeUtc,
            boundary,
            breakoutUp ? rangeLow - atr * 0.1m : rangeHigh + atr * 0.1m,
            recentRetestUp || recentRetestDown,
            [
                new SetupCheckPoint(candles[start + Array.FindIndex(rangeBars, candle => candle.High == rangeHigh)].TimeUtc, rangeHigh, "Връх на диапазона", direction),
                new SetupCheckPoint(candles[start + Array.FindIndex(rangeBars, candle => candle.Low == rangeLow)].TimeUtc, rangeLow, "Дъно на диапазона", direction, breakoutUp || breakoutDown)
            ],
            [
                new SetupCheckLine("Горна граница", candles[start].TimeUtc, rangeHigh, candles[^1].TimeUtc, rangeHigh, "#bd8e42", "dashed"),
                new SetupCheckLine("Долна граница", candles[start].TimeUtc, rangeLow, candles[^1].TimeUtc, rangeLow, "#bd8e42", "dashed")
            ]));
    }

    private static void AddZoneRejection(
        ICollection<SetupCheckPattern> patterns,
        IReadOnlyList<Candle> candles,
        IReadOnlyList<SetupCheckLevel> levels,
        decimal atr)
    {
        var lookback = Math.Min(6, candles.Count);
        for (var index = candles.Count - 1; index >= candles.Count - lookback; index--)
        {
            var candle = candles[index];
            var range = candle.High - candle.Low;
            if (range < atr * 1.15m || range <= 0m)
                continue;
            var body = Math.Abs(candle.Close - candle.Open);
            var lowerWick = Math.Min(candle.Open, candle.Close) - candle.Low;
            var upperWick = candle.High - Math.Max(candle.Open, candle.Close);
            var support = levels.Where(level => level.Kind == "support" && Math.Abs(level.Price - candle.Low) <= atr * 0.25m).OrderBy(level => Math.Abs(level.Price - candle.Low)).FirstOrDefault();
            var resistance = levels.Where(level => level.Kind == "resistance" && Math.Abs(level.Price - candle.High) <= atr * 0.25m).OrderBy(level => Math.Abs(level.Price - candle.High)).FirstOrDefault();
            var bullish = support is not null && lowerWick >= Math.Max(body * 1.4m, range * 0.35m) && candle.Close > candle.Low + range * 0.55m;
            var bearish = resistance is not null && upperWick >= Math.Max(body * 1.4m, range * 0.35m) && candle.Close < candle.High - range * 0.55m;
            if (!bullish && !bearish)
                continue;

            var direction = bullish ? "BUY" : "SELL";
            var level = bullish ? support! : resistance!;
            patterns.Add(new SetupCheckPattern(
                "zone-rejection",
                "Отхвърляне на силно ниво",
                direction,
                "ПОТВЪРДЕНА",
                $"Дълга {(bullish ? "долна" : "горна")} сянка при {level.Name}; свещта се затвори обратно от нивото.",
                candle.TimeUtc,
                candle.TimeUtc,
                level.Price,
                bullish ? candle.Low - atr * 0.1m : candle.High + atr * 0.1m,
                false,
                [new SetupCheckPoint(candle.TimeUtc, bullish ? candle.Low : candle.High, "Отхвърляне", direction, true)],
                [new SetupCheckLine(level.Name, candles[Math.Max(0, index - 12)].TimeUtc, level.Price, candle.TimeUtc, level.Price, bullish ? "#84bf59" : "#f07d68", "dashed")]));
            return;
        }
    }

    private static SetupCheckRiskPlan BuildRiskPlan(
        SetupCheckPattern? pattern,
        IReadOnlyList<Candle> candles,
        IReadOnlyList<SetupCheckLevel> levels,
        decimal atr,
        decimal currentPrice)
    {
        if (pattern is null || pattern.Direction is not ("BUY" or "SELL"))
            return new SetupCheckRiskPlan("NEUTRAL", null, null, null, null, null, PlannedRiskPercent, false, "Няма потвърдена формация по посоката на H4/D1 тренда.");

        var isBuy = pattern.Direction == "BUY";
        var entry = currentPrice;
        var fallbackSwing = FindSwings(candles, 2, 30).LastOrDefault(point => point.IsHigh != isBuy);
        var stop = pattern.InvalidationPrice is { } invalidation
            ? invalidation + (isBuy ? -atr * 0.1m : atr * 0.1m)
            : fallbackSwing is null
                ? isBuy ? entry - atr * 1.5m : entry + atr * 1.5m
                : fallbackSwing.Price + (isBuy ? -atr * 0.15m : atr * 0.15m);
        if (isBuy && stop >= entry || !isBuy && stop <= entry)
            stop = fallbackSwing is null
                ? isBuy ? entry - atr * 1.5m : entry + atr * 1.5m
                : fallbackSwing.Price + (isBuy ? -atr * 0.15m : atr * 0.15m);
        var stopDistance = Math.Abs(entry - stop);
        if (stopDistance <= 0m || stopDistance > atr * 3m)
            return new SetupCheckRiskPlan(pattern.Direction, entry, stop, null, stopDistance, null, PlannedRiskPercent, false,
                "Стопът по структурата е невалиден или е по-далеч от 3 ATR.");

        var twoRTarget = entry + (isBuy ? 2m : -2m) * stopDistance;
        var nearestBarrier = levels
            .Where(level => isBuy
                ? (level.Kind is "resistance" or "psychological") && level.Price > entry
                : (level.Kind is "support" or "psychological") && level.Price < entry)
            .Select(level => level.Price)
            .Where(price => isBuy ? price < twoRTarget : price > twoRTarget)
            .OrderBy(price => Math.Abs(price - entry))
            .FirstOrDefault();
        var target = nearestBarrier > 0m ? nearestBarrier : twoRTarget;
        var rewardRisk = Math.Abs(target - entry) / stopDistance;
        var valid = rewardRisk >= 2m && (isBuy ? stop < entry && target > entry : stop > entry && target < entry);
        var summary = valid
            ? $"Вход {Format(entry)} · SL {Format(stop)} · TP {Format(target)} · R:R 1:{rewardRisk.ToString("0.##", System.Globalization.CultureInfo.InvariantCulture)} · риск {PlannedRiskPercent.ToString("0.##", System.Globalization.CultureInfo.InvariantCulture)}% от сметката."
            : $"Наличният потенциал е R:R 1:{rewardRisk.ToString("0.##", System.Globalization.CultureInfo.InvariantCulture)}; изискването е минимум 1:2.";
        return new SetupCheckRiskPlan(pattern.Direction, entry, stop, target, stopDistance, rewardRisk, PlannedRiskPercent, valid, summary);
    }

    private static bool HasLevelConfluence(
        SetupCheckPattern pattern,
        IReadOnlyList<SetupCheckLevel> levels,
        decimal atr,
        decimal currentPrice)
    {
        if (pattern.BoundaryPrice is { } boundary && levels.Any(level => Math.Abs(level.Price - boundary) <= atr * 0.45m))
            return true;
        return levels.Any(level => Math.Abs(level.Price - currentPrice) <= atr * 0.45m);
    }

    private static string FindConfluenceName(
        SetupCheckPattern pattern,
        IReadOnlyList<SetupCheckLevel> levels,
        decimal atr,
        decimal currentPrice)
    {
        var anchor = pattern.BoundaryPrice ?? currentPrice;
        return levels
            .Where(level => Math.Abs(level.Price - anchor) <= atr * 0.45m || Math.Abs(level.Price - currentPrice) <= atr * 0.45m)
            .OrderBy(level => Math.Min(Math.Abs(level.Price - anchor), Math.Abs(level.Price - currentPrice)))
            .Select(level => $"Съвпадение: {level.Name} {Format(level.Price)}.")
            .FirstOrDefault() ?? "Няма близко ниво.";
    }

    private static string BuildDecisionReason(
        bool stale,
        bool trendAligned,
        SetupCheckPattern? candidate,
        SetupCheckPattern? recentPattern,
        bool levelConfluence,
        bool momentumAligned,
        SetupCheckContext context,
        bool newsHighRisk,
        SetupCheckRiskPlan risk)
    {
        if (stale)
            return "Една или повече MT5 котировки са остарели. Пропусни setup-а до възстановяване на актуалните данни.";
        if (context.ImportantEventSoon)
            return $"Предстои важна новина: {context.ImportantEventTitle}. Изчакай поне публикуването и ново затваряне на свещ.";
        if (newsHighRisk)
            return "Новинарският feed показва висок риск. Изчакай пазара да се успокои и провери формацията отново.";
        if (!context.CalendarAvailable || context.CalendarStale)
            return "Официалният календар не е актуален; не може да се изключи важна новина. Изчакай обновяване.";
        if (context.DollarIndex is null || context.TreasuryYield is null)
            return "Липсва DXY proxy или US10Y от FRED. Изчакай наличен макроконтекст преди вход.";
        if (context.MacroTone == "НАСРЕЩЕН")
            return "USD индексът и доходността по US10Y са във възходящ тренд, който натиска златото. Изчакай макроконтекстът да се промени.";
        if (!trendAligned)
            return "H4 и D1 не показват една и съща потвърдена посока. Изчакай съвпадение на по-високите графики.";
        if (!momentumAligned)
            return "Краткосрочният импулс е срещу посоката на H4/D1 тренда. Изчакай да се изравнят преди вход.";
        if (recentPattern is null)
            return "Не е намерена формация с потвърдена затворена свещ. Изчакай; не търгувай моментно преминаване на ниво.";
        if (candidate is null || !levelConfluence)
            return "Последната формация няма едновременно посока с тренда и съвпадение със силно ниво.";
        if (!risk.IsValid)
            return risk.Summary;
        return $"{candidate.Name} е потвърдена в посоката на H4/D1 тренда, до ключово ниво, с {risk.RewardRisk:0.##}R потенциал. Планът е аналитичен и не изпраща поръчка.";
    }

    private static int FindBreakIndex(IReadOnlyList<Candle> candles, int startIndex, decimal level, bool isTop)
    {
        for (var index = Math.Max(1, startIndex + 1); index < candles.Count; index++)
        {
            if (isTop && candles[index].Close < level && candles[index - 1].Close >= level ||
                !isTop && candles[index].Close > level && candles[index - 1].Close <= level)
                return index;
        }
        return -1;
    }

    private static bool HasRetest(IReadOnlyList<Candle> candles, int breakIndex, decimal level, bool isTop, decimal atr)
    {
        if (breakIndex < 0 || breakIndex + 1 >= candles.Count)
            return false;
        var tolerance = atr * 0.16m;
        return candles.Skip(breakIndex + 1).Any(candle => isTop
            ? candle.High >= level - tolerance && candle.Close < level
            : candle.Low <= level + tolerance && candle.Close > level);
    }

    private static decimal Project(SwingPoint point, decimal slope, int targetIndex) =>
        point.Price + slope * (targetIndex - point.Index);

    private static (string Direction, string Summary) AnalyzeMomentum(IReadOnlyList<Candle> candles, decimal atr)
    {
        if (candles.Count < 8 || atr <= 0m)
            return ("NEUTRAL", "Импулс: няма достатъчно свещи за оценка.");
        var change = candles[^1].Close - candles[^6].Close;
        var atrMove = change / atr;
        var direction = atrMove >= 0.3m ? "UP" : atrMove <= -0.3m ? "DOWN" : "NEUTRAL";
        var directionLabel = direction switch
        {
            "UP" => "възходящ",
            "DOWN" => "низходящ",
            _ => "неутрален"
        };
        return (direction, $"Импулс за 5 свещи: {directionLabel} · {atrMove.ToString("+0.00;-0.00;0.00", System.Globalization.CultureInfo.InvariantCulture)} ATR.");
    }

    private static IReadOnlyList<SwingPoint> FindSwings(IReadOnlyList<Candle> candles, int strength, int lookback)
    {
        var start = Math.Max(strength, candles.Count - lookback);
        var end = candles.Count - strength;
        var result = new List<SwingPoint>();
        for (var index = start; index < end; index++)
        {
            var isHigh = true;
            var isLow = true;
            for (var offset = 1; offset <= strength; offset++)
            {
                if (candles[index].High <= candles[index - offset].High || candles[index].High < candles[index + offset].High)
                    isHigh = false;
                if (candles[index].Low >= candles[index - offset].Low || candles[index].Low > candles[index + offset].Low)
                    isLow = false;
                if (!isHigh && !isLow)
                    break;
            }
            if (isHigh)
                result.Add(new SwingPoint(index, candles[index].High, true));
            if (isLow)
                result.Add(new SwingPoint(index, candles[index].Low, false));
        }
        return result.OrderBy(point => point.Index).ToArray();
    }

    private static decimal CalculateAtr(IReadOnlyList<Candle> candles)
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

    private static IReadOnlyList<Candle> ClosedCandles(IReadOnlyList<Candle> candles, string timeframe, DateTimeOffset now)
    {
        var duration = CandleDuration(timeframe);
        return candles
            .Where(candle => candle.TimeUtc + duration <= now &&
                candle.Low <= Math.Min(candle.Open, candle.Close) &&
                candle.High >= Math.Max(candle.Open, candle.Close) &&
                candle.Low <= candle.High)
            .OrderBy(candle => candle.TimeUtc)
            .ToArray();
    }

    private static bool IsImportantEvent(string title, string category)
    {
        var text = $"{title} {category}";
        return ImportantEventTerms.Any(term => text.Contains(term, StringComparison.OrdinalIgnoreCase));
    }

    private static string NormalizeTimeframe(string timeframe) => timeframe.Trim().ToUpperInvariant() switch
    {
        "M1" or "1M" or "1MIN" => "M1",
        "M5" or "5M" or "5MIN" => "M5",
        "M15" or "15M" or "15MIN" => "M15",
        "M30" or "30M" or "30MIN" => "M30",
        "H4" or "4H" => "H4",
        "D1" or "1D" or "1DAY" => "D1",
        _ => "H1"
    };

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

    private static string TrendLabel(string direction) => direction switch
    {
        "UP" => "възходящ",
        "DOWN" => "низходящ",
        _ => "неутрален / неясен"
    };

    private static string Format(decimal price) => price.ToString("N2", System.Globalization.CultureInfo.GetCultureInfo("bg-BG"));

    private sealed record SwingPoint(int Index, decimal Price, bool IsHigh);
}
