using System.Globalization;
using XYN_Trader.Models;

namespace XYN_Trader.Services;

public sealed class BearishTrendAnalysisService
{
    private const int MinimumIndicatorCandles = 55;
    private const int SwingStrength = 2;
    private const int StructureLookback = 60;
    private const int BreakoutLookback = 8;
    private const int VolumeLookback = 20;
    private const double MinimumAdx = 25d;

    public BearishTrendAssessment Analyze(
        MarketSnapshot market,
        string timeframe,
        CrossMarketTrendContext? crossMarketContext = null)
    {
        ArgumentNullException.ThrowIfNull(market);

        var candles = market.Candles
            .Where(IsValidCandle)
            .OrderBy(candle => candle.TimeUtc)
            .ToArray();
        var checks = new List<TrendCondition>(8);

        var ema20 = Last(TechnicalAnalysisService.CalculateEma(candles, 20));
        var ema50 = Last(TechnicalAnalysisService.CalculateEma(candles, 50));
        var hasEmaValues = market.Price > 0m && ema20 is not null && ema50 is not null;
        var priceBelowBoth = hasEmaValues && market.Price < (decimal)ema20!.Value && market.Price < (decimal)ema50!.Value;
        checks.Add(new TrendCondition(
            "Цената е под EMA 20 и EMA 50",
            Status(hasEmaValues ? priceBelowBoth : null),
            hasEmaValues
                ? $"Цена {Format(market.Price)} · EMA20 {Format(ema20!.Value)} · EMA50 {Format(ema50!.Value)}"
                : "Нужни са валидна цена и поне 50 свещи."));

        var lowerHigh = FindLowerHigh(candles);
        var supportBreak = FindRecentSupportBreak(candles);
        var structureAvailable = candles.Length >= MinimumIndicatorCandles && lowerHigh is not null;
        bool? structureConfirmed = structureAvailable
            ? lowerHigh!.IsLower && supportBreak is not null
            : null;
        var structureDetail = lowerHigh is null
            ? $"Нужни са поне два потвърдени локални върха; налични свещи: {candles.Length}."
            : $"Последни върхове {Format(lowerHigh.PreviousHigh)} → {Format(lowerHigh.LatestHigh)}" +
              (lowerHigh.IsLower ? " · по-нисък връх" : " · няма по-нисък връх") +
              (supportBreak is null
                  ? " · няма пробив на потвърдена подкрепа през последните 8 свещи"
                  : $" · подкрепа {Format(supportBreak.Support)} е пробита със затваряне {Format(candles[supportBreak.Index].Close)}");
        checks.Add(new TrendCondition(
            "По-нисък връх и пробив на локална подкрепа",
            Status(structureConfirmed),
            structureDetail));

        var currentMacd = candles.Length >= MinimumIndicatorCandles
            ? TechnicalAnalysisService.CalculateLatestMacd12_26_9(candles)
            : null;
        var previousMacd = candles.Length >= MinimumIndicatorCandles + 1
            ? TechnicalAnalysisService.CalculateLatestMacd12_26_9(candles[..^1])
            : null;
        var macdAvailable = currentMacd is not null && previousMacd is not null;
        var histogramExpanding = macdAvailable && currentMacd!.Value.Histogram < previousMacd!.Value.Histogram;
        var macdConfirmed = macdAvailable && currentMacd!.Value.Line < currentMacd.Value.Signal &&
            currentMacd.Value.Histogram < 0d && histogramExpanding;
        checks.Add(new TrendCondition(
            "MACD под сигналната линия, отрицателен и разширяващ се",
            Status(macdAvailable ? macdConfirmed : null),
            macdAvailable
                ? $"MACD {Format(currentMacd!.Value.Line)} · сигнал {Format(currentMacd.Value.Signal)} · хистограма {Format(currentMacd.Value.Histogram)} (предходна {Format(previousMacd!.Value.Histogram)}) · {(histogramExpanding ? "разширява се" : "не се разширява") }"
                : "Нужни са поне 55 свещи за MACD и сравнение с предходната свещ."));

        var rsi = candles.Length >= MinimumIndicatorCandles
            ? TechnicalAnalysisService.CalculateLatestRsi14(candles)
            : null;
        var rsiConfirmed = rsi is { } rsiValue && rsiValue < 50d;
        checks.Add(new TrendCondition(
            "RSI (14) остава под 50",
            Status(rsi is null ? null : rsiConfirmed),
            rsi is { } latestRsi ? $"RSI {Format(latestRsi)} · праг < 50" : "Нужни са поне 55 свещи за RSI (14)."));

        var adx = candles.Length >= MinimumIndicatorCandles
            ? TechnicalAnalysisService.CalculateLatestAdx14(candles)
            : null;
        var adxConfirmed = adx is { } adxValue && adxValue.Adx >= MinimumAdx && adxValue.MinusDi > adxValue.PlusDi;
        checks.Add(new TrendCondition(
            "ADX ≥ 25 и −DI е над +DI",
            Status(adx is null ? null : adxConfirmed),
            adx is { } latestAdx
                ? $"ADX {Format(latestAdx.Adx)} · −DI {Format(latestAdx.MinusDi)} · +DI {Format(latestAdx.PlusDi)} · праг ADX ≥ {Format(MinimumAdx)}"
                : "Нужни са поне 55 свещи за ADX (14)."));

        checks.Add(AnalyzeBreakoutVolume(candles, supportBreak));
        checks.Add(AnalyzeRetest(candles, supportBreak));
        checks.Add(AnalyzeMacroContext(crossMarketContext));

        return new BearishTrendAssessment(
            timeframe.ToUpperInvariant(),
            market.UpdatedAtUtc,
            market.Price,
            checks);
    }

    private static TrendCondition AnalyzeBreakoutVolume(IReadOnlyList<Candle> candles, SupportBreak? supportBreak)
    {
        if (supportBreak is null)
        {
            return new TrendCondition(
                "Пробивът е подкрепен от по-висок обем",
                TrendConditionStatus.NotConfirmed,
                "Няма скорошен пробив, за който да се сравни обемът.");
        }

        var firstVolumeIndex = supportBreak.Index - VolumeLookback;
        if (firstVolumeIndex < 0 || candles[supportBreak.Index].TickVolume <= 0)
        {
            return new TrendCondition(
                "Пробивът е подкрепен от по-висок обем",
                TrendConditionStatus.Unavailable,
                "Липсва обемът на пробивната свещ или 20 предходни свещи.");
        }

        var baselineVolumes = candles.Skip(firstVolumeIndex).Take(VolumeLookback)
            .Select(candle => candle.TickVolume)
            .Where(volume => volume > 0)
            .ToArray();
        if (baselineVolumes.Length < VolumeLookback)
        {
            return new TrendCondition(
                "Пробивът е подкрепен от по-висок обем",
                TrendConditionStatus.Unavailable,
                $"Наличен Tick Volume за {baselineVolumes.Length} от нужните {VolumeLookback} предходни свещи.");
        }

        var breakoutVolume = candles[supportBreak.Index].TickVolume;
        var averageVolume = baselineVolumes.Average();
        var ratio = breakoutVolume / averageVolume;
        var confirmed = breakoutVolume > averageVolume;
        return new TrendCondition(
            "Пробивът е подкрепен от по-висок обем",
            Status(confirmed),
            $"Обем при пробива {breakoutVolume:N0} · средно за 20 свещи {averageVolume:N0} · {ratio:N2}×");
    }

    private static TrendCondition AnalyzeMacroContext(CrossMarketTrendContext? context)
    {
        const string title = "Силен USD и растяща US10Y подкрепят натиска върху златото";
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
            var dxyReason = dxy is null ? context.DollarIndexUnavailableReason ?? "няма USD индекс" : null;
            var yieldReason = treasuryYield is null ? context.TreasuryYieldUnavailableReason ?? "няма US10Y" : null;
            return new TrendCondition(
                title,
                TrendConditionStatus.Unavailable,
                $"Липсва макроданна от FRED: {dxyReason}{(dxyReason is not null && yieldReason is not null ? "; " : string.Empty)}{yieldReason}. Контекстът е допълнителен и не блокира техническото потвърждение.");
        }

        var dollarStrong = dxy.Price > (decimal)dxy.Ema20 && dxy.Ema20 >= dxy.Ema50;
        var yieldsRising = treasuryYield.Price > (decimal)treasuryYield.Ema20 && treasuryYield.Ema20 >= treasuryYield.Ema50;
        var aligned = dollarStrong && yieldsRising;
        var dollarLabel = dxy.SeriesId == FredMarketDataProvider.DollarIndexDefaultSeriesId
            ? "USD broad index (proxy за ICE DXY)"
            : $"USD индекс {dxy.SeriesId}";
        return new TrendCondition(
            title,
            Status(aligned),
            $"{dollarLabel} {Format(dxy.Price)} · EMA20 {Format(dxy.Ema20)} · EMA50 {Format(dxy.Ema50)} ({(dollarStrong ? "засилва се" : "не се засилва")}) · " +
            $"US10Y ({treasuryYield.SeriesId}) {Format(treasuryYield.Price)} · EMA20 {Format(treasuryYield.Ema20)} · EMA50 {Format(treasuryYield.Ema50)} ({(yieldsRising ? "доходността расте" : "доходността не расте")}) · FRED {dxy.Timeframe} · наблюдения {dxy.UpdatedAtUtc:yyyy-MM-dd}/{treasuryYield.UpdatedAtUtc:yyyy-MM-dd} UTC.");
    }

    private static TrendCondition AnalyzeRetest(IReadOnlyList<Candle> candles, SupportBreak? supportBreak)
    {
        if (supportBreak is null)
        {
            return new TrendCondition(
                "При ретест цената остава под пробитата подкрепа",
                TrendConditionStatus.NotConfirmed,
                "Изисква се първо потвърден пробив на локална подкрепа.");
        }

        var tolerance = Math.Max(Math.Abs((double)supportBreak.Support) * 0.0002d, 0.01d);
        var retests = candles.Skip(supportBreak.Index + 1)
            .Where(candle => (double)candle.High >= (double)supportBreak.Support - tolerance)
            .ToArray();
        if (retests.Length == 0)
        {
            return new TrendCondition(
                "При ретест цената остава под пробитата подкрепа",
                TrendConditionStatus.Pending,
                $"Подкрепа {Format(supportBreak.Support)} е пробита, но още няма последващ ретест.");
        }

        var recoveredAbove = retests.Any(candle => candle.Close > supportBreak.Support);
        var lastRetest = retests[^1];
        return new TrendCondition(
            "При ретест цената остава под пробитата подкрепа",
            Status(!recoveredAbove),
            recoveredAbove
                ? $"Ретестът върна затваряне над подкрепата {Format(supportBreak.Support)}."
                : $"Ретест на {Format(supportBreak.Support)} · затваряне {Format(lastRetest.Close)} под нивото.");
    }

    private static LowerHigh? FindLowerHigh(IReadOnlyList<Candle> candles)
    {
        if (candles.Count < MinimumIndicatorCandles)
            return null;

        var firstIndex = Math.Max(SwingStrength, candles.Count - StructureLookback);
        var lastConfirmedIndex = candles.Count - SwingStrength;
        var highs = new List<(int Index, decimal Price)>();
        for (var index = firstIndex; index < lastConfirmedIndex; index++)
        {
            var price = candles[index].High;
            var isSwingHigh = price > candles[index - 1].High &&
                price > candles[index - 2].High &&
                price >= candles[index + 1].High &&
                price >= candles[index + 2].High;
            if (isSwingHigh)
                highs.Add((index, price));
        }

        return highs.Count < 2
            ? null
            : new LowerHigh(highs[^2].Price, highs[^1].Price, highs[^1].Price < highs[^2].Price);
    }

    private static SupportBreak? FindRecentSupportBreak(IReadOnlyList<Candle> candles)
    {
        if (candles.Count < MinimumIndicatorCandles)
            return null;

        var firstSwingIndex = Math.Max(SwingStrength, candles.Count - StructureLookback);
        var lastConfirmedIndex = candles.Count - SwingStrength;
        var supports = new List<(int Index, decimal Price)>();
        for (var index = firstSwingIndex; index < lastConfirmedIndex; index++)
        {
            var price = candles[index].Low;
            var isSwingLow = price < candles[index - 1].Low &&
                price < candles[index - 2].Low &&
                price <= candles[index + 1].Low &&
                price <= candles[index + 2].Low;
            if (isSwingLow)
                supports.Add((index, price));
        }

        var firstBreakIndex = Math.Max(1, candles.Count - BreakoutLookback);
        for (var index = candles.Count - 1; index >= firstBreakIndex; index--)
        {
            var previousClose = candles[index - 1].Close;
            var currentClose = candles[index].Close;
            var brokenSupport = supports
                .Where(support => support.Index < index - 1 && support.Price <= previousClose && support.Price > currentClose)
                .OrderByDescending(support => support.Price)
                .ThenByDescending(support => support.Index)
                .FirstOrDefault();
            if (brokenSupport != default)
                return new SupportBreak(brokenSupport.Index, index, brokenSupport.Price);
        }

        return null;
    }

    private static double? Last(IReadOnlyList<double?> values) => values.Count == 0 ? null : values[^1];

    private static bool IsValidCandle(Candle candle) =>
        candle.Low <= Math.Min(candle.Open, candle.Close) &&
        candle.High >= Math.Max(candle.Open, candle.Close) &&
        candle.Low <= candle.High;

    private static TrendConditionStatus Status(bool? isMet) => isMet switch
    {
        true => TrendConditionStatus.Confirmed,
        false => TrendConditionStatus.NotConfirmed,
        null => TrendConditionStatus.Unavailable
    };

    private static string Format(decimal value) => value.ToString("N2", CultureInfo.CurrentCulture);

    private static string Format(double value) => value.ToString("N2", CultureInfo.CurrentCulture);

    private sealed record LowerHigh(decimal PreviousHigh, decimal LatestHigh, bool IsLower);

    private sealed record SupportBreak(int SwingIndex, int Index, decimal Support);
}
