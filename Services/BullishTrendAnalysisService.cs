using System.Globalization;
using XYN_Trader.Models;

namespace XYN_Trader.Services;

public sealed class BullishTrendAnalysisService
{
    private const int MinimumStructureCandles = 55;
    private const int MinimumAdxCandles = 30;
    private const int MinimumMacdCandles = 55;
    private const int EmaTrendPeriod = 200;
    private const int SwingStrength = 2;
    private const int StructureLookback = 80;
    private const int BreakoutLookback = StructureLookback;
    private const int VolumeLookback = 20;
    private const int RsiPeriod = 14;
    private const double MinimumAdx = 20d;

    public BullishTrendAssessment Analyze(
        MarketSnapshot market,
        string timeframe,
        CrossMarketTrendContext? crossMarketContext = null)
    {
        ArgumentNullException.ThrowIfNull(market);

        var candleDuration = TimeframeDuration(timeframe);
        var now = DateTimeOffset.UtcNow;
        var candles = market.Candles
            .Where(IsValidCandle)
            .Where(candle => candle.TimeUtc + candleDuration <= now)
            .OrderBy(candle => candle.TimeUtc)
            .ToArray();
        var structure = AnalyzeStructure(candles);

        var conditions = new List<TrendCondition>(7)
        {
            structure.Condition,
            AnalyzeMovingAverages(candles, market.Price),
            AnalyzeAdx(candles),
            AnalyzeRsi(candles),
            AnalyzeMacd(candles, structure.Breakout is not null),
            AnalyzeVolume(candles, structure.Breakout),
            AnalyzeMacroContext(crossMarketContext)
        };

        return new BullishTrendAssessment(
            timeframe.ToUpperInvariant(),
            market.UpdatedAtUtc,
            market.Price,
            conditions);
    }

    private static StructureAnalysis AnalyzeStructure(IReadOnlyList<Candle> candles)
    {
        if (candles.Count < MinimumStructureCandles)
        {
            return new StructureAnalysis(
                new TrendCondition(
                    "По-високи върхове и дъна · пробив и успешен ретест",
                    TrendConditionStatus.Unavailable,
                    $"Налични са {candles.Count} свещи; нужни са поне {MinimumStructureCandles} за потвърдени локални нива."),
                null);
        }

        var highs = FindSwingPoints(candles, isHigh: true);
        var lows = FindSwingPoints(candles, isHigh: false);
        if (highs.Count < 2 || lows.Count < 2)
        {
            return new StructureAnalysis(
                new TrendCondition(
                    "По-високи върхове и дъна · пробив и успешен ретест",
                    TrendConditionStatus.Unavailable,
                    $"Локални върхове: {highs.Count}/2 · локални дъна: {lows.Count}/2 в последните {StructureLookback} свещи."),
                null);
        }

        var previousHigh = highs[^2];
        var latestHigh = highs[^1];
        var previousLow = lows[^2];
        var latestLow = lows[^1];
        var higherHighs = latestHigh.Price > previousHigh.Price;
        var higherLows = latestLow.Price > previousLow.Price;
        var breakout = FindRecentBullishBreakout(candles, highs);

        var status = !higherHighs || !higherLows || breakout is null
            ? TrendConditionStatus.NotConfirmed
            : !breakout.HasRetest
                ? TrendConditionStatus.Pending
                : breakout.IsRetestSuccessful
                    ? TrendConditionStatus.Confirmed
                    : TrendConditionStatus.NotConfirmed;

        var detail = $"Върхове {Format(previousHigh.Price)} → {Format(latestHigh.Price)} ({(higherHighs ? "по-висок връх" : "няма по-висок връх")}) · " +
            $"дъна {Format(previousLow.Price)} → {Format(latestLow.Price)} ({(higherLows ? "по-високо дъно" : "няма по-високо дъно")})";

        if (breakout is null)
        {
            detail += $" · няма затваряне над потвърдена съпротива през последните {BreakoutLookback} свещи";
        }
        else if (!breakout.HasRetest)
        {
            detail += $" · пробив над {Format(breakout.Resistance)}, но още няма повторен тест като подкрепа";
        }
        else if (breakout.IsRetestSuccessful)
        {
            detail += $" · пробивът над {Format(breakout.Resistance)} е задържан при ретест; затваряне {Format(candles[^1].Close)}";
        }
        else
        {
            detail += $" · ретестът на {Format(breakout.Resistance)} е затворил под нивото; възможен фалшив пробив";
        }

        return new StructureAnalysis(
            new TrendCondition("По-високи върхове и дъна · пробив и успешен ретест", status, detail),
            breakout);
    }

    private static TrendCondition AnalyzeMovingAverages(IReadOnlyList<Candle> candles, decimal price)
    {
        if (candles.Count < EmaTrendPeriod)
        {
            return new TrendCondition(
                "Цена над EMA 50/200 · EMA 20 над EMA 50 · наклон нагоре",
                TrendConditionStatus.Unavailable,
                $"Налични са {candles.Count} свещи; нужни са поне {EmaTrendPeriod} за EMA 200 и оценка на наклона.");
        }

        var ema20 = TechnicalAnalysisService.CalculateEma(candles, 20);
        var ema50 = TechnicalAnalysisService.CalculateEma(candles, 50);
        var ema200 = TechnicalAnalysisService.CalculateEma(candles, EmaTrendPeriod);
        var slopeIndex = candles.Count - 6;
        if (ema20[^1] is not { } latestEma20 || ema50[^1] is not { } latestEma50 ||
            ema200[^1] is not { } latestEma200 || ema20[slopeIndex] is not { } oldEma20 ||
            ema50[slopeIndex] is not { } oldEma50 || ema200[slopeIndex] is not { } oldEma200)
        {
            return new TrendCondition(
                "Цена над EMA 50/200 · EMA 20 над EMA 50 · наклон нагоре",
                TrendConditionStatus.Unavailable,
                "EMA стойностите не могат да се изчислят за наличните свещи.");
        }

        var priceAboveLongAverages = price > (decimal)latestEma50 && price > (decimal)latestEma200;
        var shortAboveMedium = latestEma20 > latestEma50;
        var slopesUp = latestEma20 > oldEma20 && latestEma50 > oldEma50 && latestEma200 > oldEma200;
        var pullbackSupport = HasRecentEmaSupport(candles, ema20, ema50);
        var confirmed = priceAboveLongAverages && shortAboveMedium && slopesUp;
        var pullbackDetail = pullbackSupport switch
        {
            true => "корекцията е намерила подкрепа около EMA 20/50",
            false => "не е засечено задържане около EMA 20/50 при последните 12 свещи",
            null => "няма достатъчно свещи за оценка на корекцията"
        };

        return new TrendCondition(
            "Цена над EMA 50/200 · EMA 20 над EMA 50 · наклон нагоре",
            Status(confirmed),
            $"Цена {Format(price)} · EMA20 {Format(latestEma20)} · EMA50 {Format(latestEma50)} · EMA200 {Format(latestEma200)} · " +
            $"наклон за 5 свещи: EMA20 {(latestEma20 > oldEma20 ? "↑" : "↓")}, EMA50 {(latestEma50 > oldEma50 ? "↑" : "↓")}, EMA200 {(latestEma200 > oldEma200 ? "↑" : "↓")} · {pullbackDetail}");
    }

    private static bool? HasRecentEmaSupport(
        IReadOnlyList<Candle> candles,
        IReadOnlyList<double?> ema20,
        IReadOnlyList<double?> ema50)
    {
        var firstIndex = Math.Max(0, candles.Count - 12);
        if (candles.Count - firstIndex < 3)
            return null;

        for (var index = firstIndex; index < candles.Count; index++)
        {
            if (ema20[index] is { } value20 && IsSupportTouch(candles[index], value20))
                return true;
            if (ema50[index] is { } value50 && IsSupportTouch(candles[index], value50))
                return true;
        }

        return false;
    }

    private static bool IsSupportTouch(Candle candle, double ema)
    {
        var tolerance = Math.Abs(ema) * 0.0025d;
        return Math.Abs((double)candle.Low - ema) <= tolerance && (double)candle.Close >= ema - tolerance;
    }

    private static TrendCondition AnalyzeAdx(IReadOnlyList<Candle> candles)
    {
        if (candles.Count < MinimumAdxCandles)
        {
            return new TrendCondition(
                "ADX се покачва · +DI над −DI · разликата се разширява",
                TrendConditionStatus.Unavailable,
                $"Налични са {candles.Count} свещи; нужни са поне {MinimumAdxCandles} за ADX (14) и сравнение с предходната свещ.");
        }

        var latest = TechnicalAnalysisService.CalculateLatestAdx14(candles);
        var previous = TechnicalAnalysisService.CalculateLatestAdx14(candles.Take(candles.Count - 1).ToArray());
        if (latest is null || previous is null)
        {
            return new TrendCondition(
                "ADX се покачва · +DI над −DI · разликата се разширява",
                TrendConditionStatus.Unavailable,
                "ADX (14) не може да се изчисли за наличните свещи.");
        }

        var latestGap = latest.Value.PlusDi - latest.Value.MinusDi;
        var previousGap = previous.Value.PlusDi - previous.Value.MinusDi;
        var adxRising = latest.Value.Adx > previous.Value.Adx;
        var gapWidening = latestGap > previousGap;
        var confirmed = latest.Value.Adx >= MinimumAdx && adxRising && latestGap > 0d && gapWidening;
        var strength = latest.Value.Adx >= 25d ? "силен праг ≥ 25" : "минимален праг ≥ 20";

        return new TrendCondition(
            "ADX се покачва · +DI над −DI · разликата се разширява",
            Status(confirmed),
            $"ADX {Format(latest.Value.Adx)} ({(adxRising ? "↑" : "↓")} от {Format(previous.Value.Adx)}) · +DI {Format(latest.Value.PlusDi)} · −DI {Format(latest.Value.MinusDi)} · разлика {Format(latestGap)} ({(gapWidening ? "разширява се" : "не се разширява")}) · {strength}");
    }

    private static TrendCondition AnalyzeRsi(IReadOnlyList<Candle> candles)
    {
        var values = CalculateRsiSeries(candles, RsiPeriod);
        if (values.Length < 3 || values[^1] is not { } latest || values[^2] is not { } previous || values[^3] is not { } previous2)
        {
            return new TrendCondition(
                "RSI се задържа над 50 · ускорение над 60",
                TrendConditionStatus.Unavailable,
                $"Нужни са поне {RsiPeriod + 3} свещи за RSI (14) и сравнение на последните стойности.");
        }

        var holdsAbove50 = latest > 50d && previous > 50d && previous2 > 50d;
        var accelerationAbove60 = latest > 60d && latest > previous;
        var higherLows = HasHigherRsiLows(values);
        var bearishDivergence = HasBearishRsiDivergence(candles, values);
        var correctionDetail = higherLows switch
        {
            true => "RSI показва по-високи локални дъна",
            false => "няма потвърдени по-високи локални RSI дъна",
            _ => "няма достатъчно локални RSI дъна за сравнение"
        };
        var divergenceDetail = bearishDivergence ? " · внимание: възможна меча дивергенция цена/RSI" : string.Empty;

        return new TrendCondition(
            "RSI се задържа над 50 · ускорение над 60",
            Status(holdsAbove50),
            $"RSI {Format(latest)} · предходни {Format(previous2)}, {Format(previous)} · " +
            $"ускорение над 60: {(accelerationAbove60 ? "да" : "не")} · {correctionDetail}{divergenceDetail} · стойност над 70 сама по себе си не е сигнал за продажба");
    }

    private static TrendCondition AnalyzeMacd(IReadOnlyList<Candle> candles, bool hasRecentBreakout)
    {
        if (candles.Count < MinimumMacdCandles)
        {
            return new TrendCondition(
                "MACD над сигнала · положителна и нарастваща хистограма",
                TrendConditionStatus.Unavailable,
                $"Налични са {candles.Count} свещи; нужни са поне {MinimumMacdCandles} за MACD (12,26,9) и сравнение.");
        }

        var latest = TechnicalAnalysisService.CalculateLatestMacd12_26_9(candles);
        var previous = TechnicalAnalysisService.CalculateLatestMacd12_26_9(candles.Take(candles.Count - 1).ToArray());
        if (latest is null || previous is null)
        {
            return new TrendCondition(
                "MACD над сигнала · положителна и нарастваща хистограма",
                TrendConditionStatus.Unavailable,
                "MACD не може да се изчисли за наличните свещи.");
        }

        var histogramExpanding = latest.Value.Histogram > previous.Value.Histogram;
        var confirmed = latest.Value.Line > latest.Value.Signal &&
            latest.Value.Histogram > 0d && histogramExpanding && hasRecentBreakout;

        return new TrendCondition(
            "MACD над сигнала · положителна и нарастваща хистограма",
            Status(confirmed),
            $"MACD {Format(latest.Value.Line)} · сигнал {Format(latest.Value.Signal)} · хистограма {Format(latest.Value.Histogram)} (предходна {Format(previous.Value.Histogram)}) · " +
            $"хистограмата {(histogramExpanding ? "се увеличава" : "не се увеличава")} · {(hasRecentBreakout ? "след скорошен пробив" : "няма скорошен пробив за потвърждение")}");
    }

    private static TrendCondition AnalyzeVolume(IReadOnlyList<Candle> candles, BullishBreakout? breakout)
    {
        const string title = "Обем при пробив · по-нисък обем при корекция";
        if (breakout is null)
            return new TrendCondition(title, TrendConditionStatus.NotConfirmed, "Няма скорошен възходящ пробив, за който да се сравни обемът.");

        var firstVolumeIndex = breakout.Index - VolumeLookback;
        if (firstVolumeIndex < 0)
            return new TrendCondition(title, TrendConditionStatus.Unavailable, $"Нужни са {VolumeLookback} свещи преди пробива за базово сравнение на обема.");

        var baselineCandles = candles.Skip(firstVolumeIndex).Take(VolumeLookback).ToArray();
        var retestCandles = breakout.RetestIndices.Select(index => candles[index]).ToArray();
        var useRealVolume = baselineCandles.All(candle => candle.RealVolume > 0) &&
            candles[breakout.Index].RealVolume > 0 && retestCandles.All(candle => candle.RealVolume > 0);
        var baselineVolumes = baselineCandles.Select(candle => ReadVolume(candle, useRealVolume)).ToArray();
        var breakoutVolume = ReadVolume(candles[breakout.Index], useRealVolume);
        var retestVolumes = retestCandles.Select(candle => ReadVolume(candle, useRealVolume)).ToArray();
        var volumeName = useRealVolume ? "Real Volume" : "Tick Volume";

        if (baselineVolumes.Any(volume => volume <= 0) || breakoutVolume <= 0)
        {
            return new TrendCondition(
                title,
                TrendConditionStatus.Unavailable,
                $"Липсва {volumeName} за пробивната или 20-те предходни свещи. Open Interest не се подава от MT5 модела.");
        }

        if (retestVolumes.Length == 0)
        {
            return new TrendCondition(
                title,
                TrendConditionStatus.Pending,
                $"{volumeName} при пробива е {breakoutVolume:N0}; очаква се ретест, за да се сравни обемът при корекция. Open Interest не се подава от MT5 модела.");
        }

        if (retestVolumes.Any(volume => volume <= 0))
        {
            return new TrendCondition(
                title,
                TrendConditionStatus.Unavailable,
                $"Липсва {volumeName} за една или повече свещи при ретеста. Open Interest не се подава от MT5 модела.");
        }

        var averageVolume = baselineVolumes.Average();
        var retestAverage = retestVolumes.Average();
        if (averageVolume <= 0d)
            return new TrendCondition(title, TrendConditionStatus.Unavailable, $"Базовият {volumeName} за 20 свещи е нулев.");

        var breakoutVolumeRising = breakoutVolume > averageVolume;
        var pullbackVolumeLower = retestAverage < averageVolume;
        return new TrendCondition(
            title,
            Status(breakoutVolumeRising && pullbackVolumeLower),
            $"{volumeName}: пробив {breakoutVolume:N0} спрямо средно {averageVolume:N0} ({breakoutVolume / averageVolume:N2}×) · ретест средно {retestAverage:N0} · " +
            $"обем при пробива {(breakoutVolumeRising ? "нараства" : "не нараства")}, при корекция {(pullbackVolumeLower ? "намалява" : "не намалява")}. " +
            (useRealVolume ? "" : "При спот XAUUSD Tick Volume е брокерски и по-ограничен показател. ") +
            "Open Interest не се подава от MT5 модела.");
    }

    private static TrendCondition AnalyzeMacroContext(CrossMarketTrendContext? context)
    {
        const string title = "Слаб USD и падаща US10Y подкрепят златото";
        if (context is null)
        {
            return new TrendCondition(
                title,
                TrendConditionStatus.Unavailable,
                "Изчакват се дневните USD и US10Y данни от FRED. Този контекст не блокира техническото потвърждение.");
        }

        var dxy = context.DollarIndex;
        var treasuryYield = context.TreasuryYield;
        if (dxy is null || treasuryYield is null)
        {
            var dxyReason = dxy is null ? context.DollarIndexUnavailableReason ?? "няма DXY" : null;
            var yieldReason = treasuryYield is null ? context.TreasuryYieldUnavailableReason ?? "няма US10Y" : null;
            return new TrendCondition(
                title,
                TrendConditionStatus.Unavailable,
                $"Липсва макроданна от FRED: {dxyReason}{(dxyReason is not null && yieldReason is not null ? "; " : string.Empty)}{yieldReason}. Контекстът е допълнителен и не блокира техническото потвърждение.");
        }

        var dollarWeak = dxy.Price < (decimal)dxy.Ema20 && dxy.Ema20 <= dxy.Ema50;
        var yieldsFalling = treasuryYield.Price < (decimal)treasuryYield.Ema20 && treasuryYield.Ema20 <= treasuryYield.Ema50;
        var aligned = dollarWeak && yieldsFalling;
        var dollarLabel = dxy.SeriesId == FredMarketDataProvider.DollarIndexDefaultSeriesId
            ? "USD broad index (proxy за ICE DXY)"
            : $"USD индекс {dxy.SeriesId}";
        return new TrendCondition(
            title,
            Status(aligned),
            $"{dollarLabel} {Format(dxy.Price)} · EMA20 {Format(dxy.Ema20)} · EMA50 {Format(dxy.Ema50)} ({(dollarWeak ? "отслабва" : "не отслабва")}) · " +
            $"US10Y ({treasuryYield.SeriesId}) {Format(treasuryYield.Price)} · EMA20 {Format(treasuryYield.Ema20)} · EMA50 {Format(treasuryYield.Ema50)} ({(yieldsFalling ? "доходността спада" : "доходността не спада")}) · FRED {dxy.Timeframe} · наблюдения {dxy.UpdatedAtUtc:yyyy-MM-dd}/{treasuryYield.UpdatedAtUtc:yyyy-MM-dd} UTC.");
    }

    private static BullishBreakout? FindRecentBullishBreakout(
        IReadOnlyList<Candle> candles,
        IReadOnlyList<SwingPoint> swingHighs)
    {
        var firstIndex = Math.Max(1, candles.Count - BreakoutLookback);
        BullishBreakout? latestBreakout = null;
        for (var index = firstIndex; index < candles.Count; index++)
        {
            var previousClose = candles[index - 1].Close;
            var close = candles[index].Close;
            var resistance = swingHighs
                .Where(swing => swing.Index < index - 1 && swing.Price >= previousClose && swing.Price < close)
                .OrderByDescending(swing => swing.Price)
                .ThenByDescending(swing => swing.Index)
                .FirstOrDefault();
            if (resistance is null)
                continue;

            var tolerance = Math.Max(Math.Abs((double)resistance.Price) * 0.0002d, 0.01d);
            var retestIndices = new List<int>();
            var failed = false;
            for (var followUpIndex = index + 1; followUpIndex < candles.Count; followUpIndex++)
            {
                var followUp = candles[followUpIndex];
                if (followUp.Low <= resistance.Price + (decimal)tolerance)
                    retestIndices.Add(followUpIndex);
                if (followUp.Close < resistance.Price)
                    failed = true;
            }

            latestBreakout = new BullishBreakout(
                index,
                resistance.Price,
                retestIndices,
                retestIndices.Count > 0 && !failed && candles[^1].Close >= resistance.Price);
        }

        return latestBreakout;
    }

    private static IReadOnlyList<SwingPoint> FindSwingPoints(IReadOnlyList<Candle> candles, bool isHigh)
    {
        var firstIndex = Math.Max(SwingStrength, candles.Count - StructureLookback);
        var lastIndex = candles.Count - SwingStrength;
        var swings = new List<SwingPoint>();
        for (var index = firstIndex; index < lastIndex; index++)
        {
            var price = isHigh ? candles[index].High : candles[index].Low;
            var isSwing = true;
            for (var offset = 1; offset <= SwingStrength; offset++)
            {
                var previous = isHigh ? candles[index - offset].High : candles[index - offset].Low;
                var next = isHigh ? candles[index + offset].High : candles[index + offset].Low;
                if (isHigh
                    ? price <= previous || price < next
                    : price >= previous || price > next)
                {
                    isSwing = false;
                    break;
                }
            }

            if (isSwing)
                swings.Add(new SwingPoint(index, price));
        }

        return swings;
    }

    private static double?[] CalculateRsiSeries(IReadOnlyList<Candle> candles, int period)
    {
        var result = new double?[candles.Count];
        if (period <= 0 || candles.Count <= period)
            return result;

        var averageGain = 0d;
        var averageLoss = 0d;
        for (var index = 1; index <= period; index++)
        {
            var change = (double)(candles[index].Close - candles[index - 1].Close);
            averageGain += Math.Max(change, 0d);
            averageLoss += Math.Max(-change, 0d);
        }

        averageGain /= period;
        averageLoss /= period;
        result[period] = CalculateRsi(averageGain, averageLoss);
        for (var index = period + 1; index < candles.Count; index++)
        {
            var change = (double)(candles[index].Close - candles[index - 1].Close);
            averageGain = (averageGain * (period - 1) + Math.Max(change, 0d)) / period;
            averageLoss = (averageLoss * (period - 1) + Math.Max(-change, 0d)) / period;
            result[index] = CalculateRsi(averageGain, averageLoss);
        }

        return result;
    }

    private static double CalculateRsi(double averageGain, double averageLoss) =>
        averageLoss == 0d ? averageGain == 0d ? 50d : 100d : 100d - 100d / (1d + averageGain / averageLoss);

    private static bool? HasHigherRsiLows(IReadOnlyList<double?> values)
    {
        var firstIndex = Math.Max(SwingStrength, values.Count - 40);
        var swings = new List<double>();
        for (var index = firstIndex; index < values.Count - SwingStrength; index++)
        {
            if (values[index] is not { } current ||
                values[index - 1] is not { } previous1 || values[index - 2] is not { } previous2 ||
                values[index + 1] is not { } next1 || values[index + 2] is not { } next2)
                continue;

            if (current < previous1 && current < previous2 && current <= next1 && current <= next2)
                swings.Add(current);
        }

        return swings.Count < 2 ? null : swings[^1] > swings[^2];
    }

    private static bool HasBearishRsiDivergence(IReadOnlyList<Candle> candles, IReadOnlyList<double?> rsiValues)
    {
        var highs = FindSwingPoints(candles, isHigh: true);
        if (highs.Count < 2)
            return false;

        var previousHigh = highs[^2];
        var latestHigh = highs[^1];
        return latestHigh.Price > previousHigh.Price &&
            rsiValues[previousHigh.Index] is { } previousRsi &&
            rsiValues[latestHigh.Index] is { } latestRsi &&
            latestRsi < previousRsi;
    }

    private static long ReadVolume(Candle candle, bool realVolume) => realVolume ? candle.RealVolume : candle.TickVolume;

    private static TimeSpan TimeframeDuration(string timeframe) => timeframe.ToUpperInvariant() switch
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
        candle.Low <= Math.Min(candle.Open, candle.Close) &&
        candle.High >= Math.Max(candle.Open, candle.Close) &&
        candle.Low <= candle.High;

    private static TrendConditionStatus Status(bool isMet) => isMet
        ? TrendConditionStatus.Confirmed
        : TrendConditionStatus.NotConfirmed;

    private static string Format(decimal value) => value.ToString("N2", CultureInfo.CurrentCulture);

    private static string Format(double value) => value.ToString("N2", CultureInfo.CurrentCulture);

    private sealed record StructureAnalysis(TrendCondition Condition, BullishBreakout? Breakout);

    private sealed record SwingPoint(int Index, decimal Price);

    private sealed record BullishBreakout(
        int Index,
        decimal Resistance,
        IReadOnlyList<int> RetestIndices,
        bool IsRetestSuccessful)
    {
        public bool HasRetest => RetestIndices.Count > 0;
    }
}
