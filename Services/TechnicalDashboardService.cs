using System.Globalization;
using XYN_Trader.Models;

namespace XYN_Trader.Services;

/// <summary>Calculates the detailed, explainable technical dashboard from the supplied MT5 candles.</summary>
public sealed class TechnicalDashboardService
{
    private static readonly int[] MovingAveragePeriods = [10, 20, 30, 50, 100, 200];

    public TechnicalDashboardSnapshot Build(MarketSnapshot market, string timeframe)
    {
        ArgumentNullException.ThrowIfNull(market);

        var candles = market.Candles.OrderBy(candle => candle.TimeUtc).ToArray();
        if (candles.Length > 0 && market.Price > 0m)
        {
            var last = candles[^1];
            candles[^1] = last with
            {
                High = Math.Max(last.High, market.Price),
                Low = Math.Min(last.Low, market.Price),
                Close = market.Price
            };
        }

        var closes = candles.Select(candle => (double)candle.Close).ToArray();
        var price = (double)market.Price;
        var movingAverages = BuildMovingAverages(closes, price);
        var indicators = BuildIndicators(candles, closes, price);
        var movingSignals = movingAverages
            .SelectMany(row => new[] { row.SimpleSignal, row.ExponentialSignal });
        var movingSummary = Summarize(movingSignals);
        var indicatorSummary = Summarize(indicators.Select(indicator => indicator.Signal));
        var totalSummary = new SignalCount(
            movingSummary.Buy + indicatorSummary.Buy,
            movingSummary.Sell + indicatorSummary.Sell,
            movingSummary.Neutral + indicatorSummary.Neutral);
        var score = totalSummary.Total == 0
            ? 50
            : Math.Clamp((int)Math.Round(50d + 50d * (totalSummary.Buy - totalSummary.Sell) / totalSummary.Total), 0, 100);
        var overallSignal = totalSummary.Total == 0
            ? TechnicalSignal.Neutral
            : score <= 30 ? TechnicalSignal.StrongSell
            : score < 45 ? TechnicalSignal.Sell
            : score <= 55 ? TechnicalSignal.Neutral
            : score < 70 ? TechnicalSignal.Buy
            : TechnicalSignal.StrongBuy;

        var (pivotRows, pivotWarning) = BuildPivotPoints(candles);
        return new TechnicalDashboardSnapshot(
            market.Symbol,
            timeframe.ToUpperInvariant(),
            market.UpdatedAtUtc,
            score,
            overallSignal,
            movingSummary,
            indicatorSummary,
            totalSummary,
            movingAverages,
            indicators,
            pivotRows,
            pivotWarning);
    }

    private static IReadOnlyList<MovingAverageReading> BuildMovingAverages(double[] closes, double price)
    {
        var rows = new List<MovingAverageReading>(MovingAveragePeriods.Length);
        foreach (var period in MovingAveragePeriods)
        {
            var simple = closes.Length >= period ? closes.TakeLast(period).Average() : (double?)null;
            var exponential = Last(EmaSeries(closes, period));
            rows.Add(new MovingAverageReading(
                period,
                simple,
                Compare(price, simple),
                exponential,
                Compare(price, exponential)));
        }
        return rows;
    }

    private static IReadOnlyList<TechnicalIndicatorReading> BuildIndicators(
        IReadOnlyList<Candle> candles,
        double[] closes,
        double price)
    {
        var rows = new List<TechnicalIndicatorReading>(13);
        var midPrices = candles.Select(candle => ((double)candle.High + (double)candle.Low) / 2d).ToArray();
        var ao = DifferenceOfAverages(midPrices, 5, 34);
        rows.Add(Reading("Awesome Oscillator (5,34)", ao, "N2",
            ao is null ? TechnicalSignal.Unavailable : ao > 0d ? TechnicalSignal.Buy : ao < 0d ? TechnicalSignal.Sell : TechnicalSignal.Neutral));

        var cci = CalculateCci(candles, 20);
        rows.Add(Reading("CCI (20)", cci, "N2",
            cci is null ? TechnicalSignal.Unavailable : cci > 0d ? TechnicalSignal.Buy : cci < 0d ? TechnicalSignal.Sell : TechnicalSignal.Neutral,
            cci is null ? null : "Посока спрямо нулевата линия"));

        var hma = CalculateHullMovingAverage(closes, 9);
        rows.Add(Reading("HMA (9)", hma, "N2", Compare(price, hma)));

        var ppo = CalculatePpo(closes, 12, 26, 9);
        rows.Add(Reading("PPO (12,26,9)", ppo.Value, "N2",
            ppo.Value is null || ppo.Signal is null ? TechnicalSignal.Unavailable : Compare(ppo.Value.Value, ppo.Signal)));

        var adx = CalculateAdx(candles, 14);
        rows.Add(Reading("ADX (14)", adx.Value, "N2",
            adx.Value is null ? TechnicalSignal.Unavailable
            : adx.Value < 20d ? TechnicalSignal.Neutral
            : adx.PlusDi >= adx.MinusDi ? TechnicalSignal.Buy : TechnicalSignal.Sell,
            adx.Value is null ? null : $"+DI {Format(adx.PlusDi)} · −DI {Format(adx.MinusDi)} · трендът се отчита при ADX ≥ 20"));

        var macd = CalculateMacd(closes, 12, 26, 9);
        rows.Add(Reading("MACD (12,26)", macd.Value, "N2",
            macd.Value is null || macd.Signal is null ? TechnicalSignal.Unavailable : Compare(macd.Value.Value, macd.Signal)));

        var ichimoku = CalculateIchimoku(candles);
        rows.Add(Reading("Ichimoku (52)", ichimoku.Value, "N2", ichimoku.Signal));

        var rsiSeries = CalculateRsiSeries(closes, 14);
        var rsi = Last(rsiSeries);
        rows.Add(Reading("RSI (14)", rsi, "N2",
            rsi is null ? TechnicalSignal.Unavailable : rsi > 50d ? TechnicalSignal.Buy : rsi < 50d ? TechnicalSignal.Sell : TechnicalSignal.Neutral));

        double? momentum = closes.Length > 20 && closes[^21] != 0d ? 100d * price / closes[^21] : null;
        rows.Add(Reading("Momentum (20)", momentum, "N2",
            momentum is null ? TechnicalSignal.Unavailable
            : momentum > 101d ? TechnicalSignal.Buy
            : momentum < 99d ? TechnicalSignal.Sell
            : TechnicalSignal.Neutral,
            momentum is null ? null : "Неутрална зона: 99–101"));

        var stochasticRsi = CalculateStochasticRsi(rsiSeries, 14);
        rows.Add(Reading("Stochastic RSI (14)", stochasticRsi, "N2",
            stochasticRsi is null ? TechnicalSignal.Unavailable
            : stochasticRsi <= 20d ? TechnicalSignal.Buy
            : stochasticRsi >= 80d ? TechnicalSignal.Sell
            : TechnicalSignal.Neutral));

        var ultimate = CalculateUltimateOscillator(candles, 7, 14, 28);
        rows.Add(Reading("Ultimate Oscillator (7,14,28)", ultimate, "N2",
            ultimate is null ? TechnicalSignal.Unavailable
            : ultimate > 50d ? TechnicalSignal.Buy
            : ultimate < 50d ? TechnicalSignal.Sell
            : TechnicalSignal.Neutral));

        var williams = CalculateWilliamsR(candles, 14);
        rows.Add(Reading("Williams %R (14)", williams, "N2",
            williams is null ? TechnicalSignal.Unavailable
            : williams <= -80d ? TechnicalSignal.Buy
            : williams >= -20d ? TechnicalSignal.Sell
            : TechnicalSignal.Neutral));

        var bullBearPower = CalculateBullBearPower(candles, closes, 13);
        rows.Add(Reading("Bull/Bear Power (13)", bullBearPower, "N2",
            bullBearPower is null ? TechnicalSignal.Unavailable : Compare(bullBearPower.Value, 0d)));

        return rows;
    }

    private static (IReadOnlyList<PivotPointRow> Rows, string? Warning) BuildPivotPoints(IReadOnlyList<Candle> candles)
    {
        if (candles.Count < 2)
            return ([], "Нужни са поне две свещи; изчислението използва предходната затворена свещ.");

        // MT5 history includes the active bar at the end; the preceding bar is the pivot source.
        var prior = candles[^2];
        var high = (double)prior.High;
        var low = (double)prior.Low;
        var close = (double)prior.Close;
        var open = (double)prior.Open;
        var range = high - low;
        if (range <= 0d)
            return ([], "Предходната свещ има невалиден диапазон за pivot изчисление.");

        var classicP = (high + low + close) / 3d;
        var woodiesP = (high + low + 2d * close) / 4d;
        var demarkX = close < open ? high + 2d * low + close
            : close > open ? 2d * high + low + close
            : high + low + 2d * close;
        var demarkP = demarkX / 4d;
        var fibP = classicP;

        var rows = new List<PivotPointRow>
        {
            new("Resistance 4", null, null, close + range * 1.1d / 2d, null, fibP + range * 1.618d),
            new("Resistance 3", high + 2d * (classicP - low), high + 2d * (woodiesP - low), close + range * 1.1d / 4d, null, fibP + range),
            new("Resistance 2", classicP + range, woodiesP + range, close + range * 1.1d / 6d, null, fibP + range * 0.618d),
            new("Resistance 1", 2d * classicP - low, 2d * woodiesP - low, close + range * 1.1d / 12d, demarkX / 2d - low, fibP + range * 0.382d),
            new("Pivot Point", classicP, woodiesP, null, demarkP, fibP),
            new("Support 1", 2d * classicP - high, 2d * woodiesP - high, close - range * 1.1d / 12d, demarkX / 2d - high, fibP - range * 0.382d),
            new("Support 2", classicP - range, woodiesP - range, close - range * 1.1d / 6d, null, fibP - range * 0.618d),
            new("Support 3", low - 2d * (high - classicP), low - 2d * (high - woodiesP), close - range * 1.1d / 4d, null, fibP - range),
            new("Support 4", null, null, close - range * 1.1d / 2d, null, fibP - range * 1.618d)
        };
        return (rows, null);
    }

    private static SignalCount Summarize(IEnumerable<TechnicalSignal> signals)
    {
        var values = signals.ToArray();
        return new SignalCount(
            values.Count(signal => signal == TechnicalSignal.Buy),
            values.Count(signal => signal == TechnicalSignal.Sell),
            values.Count(signal => signal == TechnicalSignal.Neutral));
    }

    private static TechnicalIndicatorReading Reading(string name, double? value, string format, TechnicalSignal signal, string? note = null) =>
        new(name, value, format, value is null ? TechnicalSignal.Unavailable : signal, note);

    private static TechnicalSignal Compare(double left, double? right) =>
        right is null ? TechnicalSignal.Unavailable : Compare(left, right.Value);

    private static TechnicalSignal Compare(double left, double right) =>
        left > right ? TechnicalSignal.Buy : left < right ? TechnicalSignal.Sell : TechnicalSignal.Neutral;

    private static double? Last(IReadOnlyList<double?> values) => values.Count == 0 ? null : values[^1];

    private static double?[] EmaSeries(IReadOnlyList<double> values, int period)
    {
        var result = new double?[values.Count];
        if (period <= 0 || values.Count < period)
            return result;

        var ema = values.Take(period).Average();
        result[period - 1] = ema;
        var multiplier = 2d / (period + 1d);
        for (var index = period; index < values.Count; index++)
        {
            ema += (values[index] - ema) * multiplier;
            result[index] = ema;
        }
        return result;
    }

    private static double? DifferenceOfAverages(IReadOnlyList<double> values, int fast, int slow) =>
        values.Count < slow ? null : values.TakeLast(fast).Average() - values.TakeLast(slow).Average();

    private static double? CalculateCci(IReadOnlyList<Candle> candles, int period)
    {
        if (candles.Count < period)
            return null;
        var typical = candles.TakeLast(period)
            .Select(candle => ((double)candle.High + (double)candle.Low + (double)candle.Close) / 3d)
            .ToArray();
        var mean = typical.Average();
        var meanDeviation = typical.Average(value => Math.Abs(value - mean));
        return meanDeviation == 0d ? 0d : (typical[^1] - mean) / (0.015d * meanDeviation);
    }

    private static double? CalculateHullMovingAverage(IReadOnlyList<double> values, int period)
    {
        if (values.Count < period)
            return null;
        var half = Math.Max(1, period / 2);
        var root = Math.Max(1, (int)Math.Sqrt(period));
        var raw = new List<double>(values.Count - period + 1);
        for (var end = period - 1; end < values.Count; end++)
            raw.Add(2d * WeightedAverage(values, end - half + 1, half) - WeightedAverage(values, end - period + 1, period));
        return raw.Count < root ? null : WeightedAverage(raw, raw.Count - root, root);
    }

    private static double WeightedAverage(IReadOnlyList<double> values, int start, int count)
    {
        var denominator = count * (count + 1d) / 2d;
        var weighted = 0d;
        for (var offset = 0; offset < count; offset++)
            weighted += values[start + offset] * (offset + 1d);
        return weighted / denominator;
    }

    private static (double? Value, double? Signal) CalculatePpo(IReadOnlyList<double> closes, int fast, int slow, int signalPeriod)
    {
        if (closes.Count < slow + signalPeriod - 1)
            return (null, null);
        var fastEma = EmaSeries(closes, fast);
        var slowEma = EmaSeries(closes, slow);
        var ppo = new List<double>();
        for (var index = 0; index < closes.Count; index++)
        {
            if (fastEma[index] is { } fastValue && slowEma[index] is { } slowValue && slowValue != 0d)
                ppo.Add(100d * (fastValue - slowValue) / slowValue);
        }
        if (ppo.Count < signalPeriod)
            return (null, null);
        return (ppo[^1], Last(EmaSeries(ppo, signalPeriod)));
    }

    private static (double? Value, double? Signal) CalculateMacd(IReadOnlyList<double> closes, int fast, int slow, int signalPeriod)
    {
        if (closes.Count < slow + signalPeriod - 1)
            return (null, null);
        var fastEma = EmaSeries(closes, fast);
        var slowEma = EmaSeries(closes, slow);
        var macd = new List<double>();
        for (var index = 0; index < closes.Count; index++)
        {
            if (fastEma[index] is { } fastValue && slowEma[index] is { } slowValue)
                macd.Add(fastValue - slowValue);
        }
        return macd.Count < signalPeriod ? (null, null) : (macd[^1], Last(EmaSeries(macd, signalPeriod)));
    }

    private static double?[] CalculateRsiSeries(IReadOnlyList<double> closes, int period)
    {
        var result = new double?[closes.Count];
        if (closes.Count <= period)
            return result;

        var gain = 0d;
        var loss = 0d;
        for (var index = 1; index <= period; index++)
        {
            var change = closes[index] - closes[index - 1];
            gain += Math.Max(change, 0d);
            loss += Math.Max(-change, 0d);
        }
        gain /= period;
        loss /= period;
        result[period] = Rsi(gain, loss);
        for (var index = period + 1; index < closes.Count; index++)
        {
            var change = closes[index] - closes[index - 1];
            gain = (gain * (period - 1) + Math.Max(change, 0d)) / period;
            loss = (loss * (period - 1) + Math.Max(-change, 0d)) / period;
            result[index] = Rsi(gain, loss);
        }
        return result;
    }

    private static double Rsi(double gain, double loss) => loss == 0d ? gain == 0d ? 50d : 100d : 100d - 100d / (1d + gain / loss);

    private static double? CalculateStochasticRsi(IReadOnlyList<double?> rsi, int period)
    {
        var available = rsi.Where(value => value.HasValue).Select(value => value!.Value).ToArray();
        if (available.Length < period)
            return null;
        var window = available.TakeLast(period).ToArray();
        var range = window.Max() - window.Min();
        return range == 0d ? 50d : (window[^1] - window.Min()) / range * 100d;
    }

    private static AdxReading CalculateAdx(IReadOnlyList<Candle> candles, int period)
    {
        if (candles.Count < period * 2)
            return new AdxReading(null, 0d, 0d);

        var trueRanges = new double[candles.Count];
        var positive = new double[candles.Count];
        var negative = new double[candles.Count];
        for (var index = 1; index < candles.Count; index++)
        {
            var upMove = (double)(candles[index].High - candles[index - 1].High);
            var downMove = (double)(candles[index - 1].Low - candles[index].Low);
            positive[index] = upMove > downMove && upMove > 0d ? upMove : 0d;
            negative[index] = downMove > upMove && downMove > 0d ? downMove : 0d;
            trueRanges[index] = Math.Max((double)(candles[index].High - candles[index].Low), Math.Max(
                Math.Abs((double)(candles[index].High - candles[index - 1].Close)),
                Math.Abs((double)(candles[index].Low - candles[index - 1].Close))));
        }

        var smoothRange = trueRanges.Skip(1).Take(period).Sum();
        var smoothPositive = positive.Skip(1).Take(period).Sum();
        var smoothNegative = negative.Skip(1).Take(period).Sum();
        var dxValues = new List<double>();
        var plusDi = 0d;
        var minusDi = 0d;
        for (var index = period; index < candles.Count; index++)
        {
            if (index > period)
            {
                smoothRange = smoothRange - smoothRange / period + trueRanges[index];
                smoothPositive = smoothPositive - smoothPositive / period + positive[index];
                smoothNegative = smoothNegative - smoothNegative / period + negative[index];
            }
            if (smoothRange <= 0d)
                continue;
            plusDi = 100d * smoothPositive / smoothRange;
            minusDi = 100d * smoothNegative / smoothRange;
            var sum = plusDi + minusDi;
            dxValues.Add(sum <= 0d ? 0d : 100d * Math.Abs(plusDi - minusDi) / sum);
        }
        if (dxValues.Count < period)
            return new AdxReading(null, 0d, 0d);
        var adx = dxValues.Take(period).Average();
        for (var index = period; index < dxValues.Count; index++)
            adx = (adx * (period - 1) + dxValues[index]) / period;
        return new AdxReading(adx, plusDi, minusDi);
    }

    private static (double? Value, TechnicalSignal Signal) CalculateIchimoku(IReadOnlyList<Candle> candles)
    {
        const int displacement = 26;
        var index = candles.Count - 1 - displacement;
        if (index < 51)
            return (null, TechnicalSignal.Unavailable);
        var tenkan = Midpoint(candles, index, 9);
        var kijun = Midpoint(candles, index, 26);
        var spanA = (tenkan + kijun) / 2d;
        var spanB = Midpoint(candles, index, 52);
        var current = (double)candles[^1].Close;
        var top = Math.Max(spanA, spanB);
        var bottom = Math.Min(spanA, spanB);
        var signal = current > top ? TechnicalSignal.Buy : current < bottom ? TechnicalSignal.Sell : TechnicalSignal.Neutral;
        return (spanB, signal);
    }

    private static double Midpoint(IReadOnlyList<Candle> candles, int endIndex, int period)
    {
        var window = candles.Skip(endIndex - period + 1).Take(period).ToArray();
        return ((double)window.Max(candle => candle.High) + (double)window.Min(candle => candle.Low)) / 2d;
    }

    private static double? CalculateUltimateOscillator(IReadOnlyList<Candle> candles, int shortPeriod, int mediumPeriod, int longPeriod)
    {
        if (candles.Count <= longPeriod)
            return null;
        var pressure = new double[candles.Count];
        var ranges = new double[candles.Count];
        for (var index = 1; index < candles.Count; index++)
        {
            var previousClose = (double)candles[index - 1].Close;
            var low = Math.Min((double)candles[index].Low, previousClose);
            var high = Math.Max((double)candles[index].High, previousClose);
            pressure[index] = (double)candles[index].Close - low;
            ranges[index] = high - low;
        }
        var avgShort = SumRatio(pressure, ranges, shortPeriod);
        var avgMedium = SumRatio(pressure, ranges, mediumPeriod);
        var avgLong = SumRatio(pressure, ranges, longPeriod);
        return avgShort is null || avgMedium is null || avgLong is null
            ? null
            : 100d * (4d * avgShort.Value + 2d * avgMedium.Value + avgLong.Value) / 7d;
    }

    private static double? SumRatio(IReadOnlyList<double> numerator, IReadOnlyList<double> denominator, int period)
    {
        if (numerator.Count <= period)
            return null;
        var n = numerator.Skip(numerator.Count - period).Sum();
        var d = denominator.Skip(denominator.Count - period).Sum();
        return d <= 0d ? null : n / d;
    }

    private static double? CalculateWilliamsR(IReadOnlyList<Candle> candles, int period)
    {
        if (candles.Count < period)
            return null;
        var window = candles.TakeLast(period).ToArray();
        var high = (double)window.Max(candle => candle.High);
        var low = (double)window.Min(candle => candle.Low);
        return high <= low ? -50d : -100d * (high - (double)window[^1].Close) / (high - low);
    }

    private static double? CalculateBullBearPower(IReadOnlyList<Candle> candles, IReadOnlyList<double> closes, int period)
    {
        if (candles.Count < period || closes.Count < period)
            return null;
        var ema = Last(EmaSeries(closes, period));
        return ema is null ? null : ((double)candles[^1].High - ema.Value + (double)candles[^1].Low - ema.Value) / 2d;
    }

    private static string Format(double value) => value.ToString("N2", CultureInfo.CurrentCulture);

    private sealed record AdxReading(double? Value, double PlusDi, double MinusDi);
}
