using XYN_Trader.Models;

namespace XYN_Trader.Services;

public sealed class LiveSignalService(
    Mt5MarketDataProvider marketProvider,
    CandidateGeneratorClient generator)
{
    private const int MinimumClosedCandles = 100;
    private const int FeatureWarmupCandles = 2000;
    private static readonly TimeSpan MinimumMaximumCandleAge = TimeSpan.FromHours(4);

    public async Task<CandidateGenerationResult> GetCandidatesAsync(
        CancellationToken cancellationToken = default)
        => await GetCandidatesAsync("H1", cancellationToken);

    public async Task<CandidateGenerationResult> GetCandidatesAsync(
        string timeframe,
        CancellationToken cancellationToken = default)
    {
        timeframe = TimeframePreferenceService.Normalize(timeframe);
        var market = await marketProvider.GetSignalSnapshotAsync(
            timeframe,
            FeatureWarmupCandles,
            cancellationToken);
        return await GenerateFromSnapshotAsync(market, timeframe, cancellationToken);
    }

    public Task<MarketTickResult> GetCurrentQuoteAsync(CancellationToken cancellationToken = default) =>
        marketProvider.GetLatestTickAsync(cancellationToken);

    public async Task<CandidateGenerationResult> GenerateFromSnapshotAsync(
        MarketDataResult market,
        CancellationToken cancellationToken = default)
        => await GenerateFromSnapshotAsync(market, "H1", cancellationToken);

    public async Task<CandidateGenerationResult> GenerateFromSnapshotAsync(
        MarketDataResult market,
        string timeframe,
        CancellationToken cancellationToken = default)
    {
        timeframe = TimeframePreferenceService.Normalize(timeframe);
        var candleDuration = TimeframePreferenceService.CandleDuration(timeframe);
        var maximumCandleAge = TimeSpan.FromTicks(Math.Max(
            MinimumMaximumCandleAge.Ticks,
            candleDuration.Ticks * 2));
        if (market.ConnectionStatus != MarketConnectionStatus.Connected || market.Snapshot is null)
        {
            return await CachedOrUnavailableAsync(
                timeframe,
                market.Message ?? "Свещите от MT5 не са налични.",
                cancellationToken);
        }

        if (market.Snapshot.TickSize is not { } tickSize || tickSize <= 0m)
        {
            return await CachedOrUnavailableAsync(
                timeframe,
                "MT5 не върна валидна ценова стъпка за XAUUSD; нови сигнали не могат да бъдат подготвени за изпълнение.",
                cancellationToken);
        }

        var now = DateTimeOffset.UtcNow;
        var quoteTime = market.Snapshot.UpdatedAtUtc;
        if (Mt5MarketDataProvider.GetFreshness(quoteTime, now) != MarketFreshness.Fresh)
        {
            return await CachedOrUnavailableAsync(
                timeframe,
                "MT5 котировката е по-стара от 15 минути.",
                cancellationToken);
        }

        var candles = market.Snapshot.Candles
            .OrderBy(candle => candle.TimeUtc)
            .Where(candle => candle.TimeUtc + candleDuration <= now)
            .ToArray();
        if (candles.Length < MinimumClosedCandles)
        {
            return await CachedOrUnavailableAsync(
                timeframe,
                $"MT5 върна само {candles.Length} затворени {timeframe} свещи; нужни са поне {MinimumClosedCandles}.",
                cancellationToken);
        }

        var latestClosedBar = candles[^1].TimeUtc + candleDuration;
        if (latestClosedBar > now.AddMinutes(1))
        {
            return await CachedOrUnavailableAsync(
                timeframe,
                $"Времевият печат на последната {timeframe} свещ е в бъдещето.",
                cancellationToken);
        }

        if (now - latestClosedBar > maximumCandleAge)
        {
            return await CachedOrUnavailableAsync(
                timeframe,
                $"Последната затворена {timeframe} свещ е по-стара от допустимия интервал ({maximumCandleAge.TotalHours:0} ч.).",
                cancellationToken);
        }

        var generated = await generator.GenerateAsync(candles, timeframe, cancellationToken);
        if (!generated.Available)
            return await CachedOrUnavailableAsync(timeframe, generated.Message, cancellationToken);

        var candidates = generated.Candidates
            .Select(candidate => AlignCandidateToTick(candidate, tickSize))
            .Where(candidate => candidate is not null)
            .Select(candidate => candidate!)
            .ToArray();
        var skippedCount = generated.Candidates.Count - candidates.Length;
        var message = skippedCount > 0
            ? $"{generated.Message} Пропуснати са {skippedCount} кандидата, за които няма валидна подредба на цените в стъпка {FormatTickSize(tickSize)}."
            : generated.Message;
        return generated with { Candidates = candidates, Message = message };
    }

    private static GeneratedSignalCandidate? AlignCandidateToTick(
        GeneratedSignalCandidate signal,
        decimal tickSize)
    {
        var isBuy = signal.Direction == "BUY BELOW" && signal.EntryOrderType == "BUY LIMIT";
        var isSell = signal.Direction == "SELL BELOW" && signal.EntryOrderType == "SELL LIMIT";
        if (!isBuy && !isSell)
            return null;

        var firstEntryTick = CeilingToTick(signal.EntryLow, tickSize);
        var lastEntryTick = FloorToTick(signal.EntryHigh, tickSize);
        if (firstEntryTick > lastEntryTick)
            return null;

        var sourceEntry = signal.EntryPrice ?? (signal.EntryLow + signal.EntryHigh) / 2m;
        var entry = Math.Clamp(NearestTick(sourceEntry, tickSize), firstEntryTick, lastEntryTick);
        var stopLoss = isBuy
            ? FloorToTick(signal.StopLoss, tickSize)
            : CeilingToTick(signal.StopLoss, tickSize);
        var risk = Math.Abs(entry - stopLoss);
        if (risk <= 0m)
            return null;

        var tp1 = AlignTarget(signal.Tp1, signal.Tp1RiskReward, entry, risk, tickSize, isBuy);
        var tp2 = AlignTarget(signal.Tp2, signal.Tp2RiskReward, entry, risk, tickSize, isBuy);
        var tp3 = AlignTarget(signal.Tp3, signal.Tp3RiskReward, entry, risk, tickSize, isBuy);
        if (isBuy
                ? !(stopLoss < entry && entry < tp1 && tp1 <= tp2 && tp2 <= tp3)
                : !(stopLoss > entry && entry > tp1 && tp1 >= tp2 && tp2 >= tp3))
            return null;

        return signal with
        {
            EntryPrice = entry,
            StopLoss = stopLoss,
            Tp1 = tp1,
            Tp2 = tp2,
            Tp3 = tp3,
            Tp1RiskReward = Math.Abs(tp1 - entry) / risk,
            Tp2RiskReward = Math.Abs(tp2 - entry) / risk,
            Tp3RiskReward = Math.Abs(tp3 - entry) / risk
        };
    }

    private static decimal AlignTarget(
        decimal target,
        decimal minimumRewardRisk,
        decimal entry,
        decimal risk,
        decimal tickSize,
        bool isBuy)
    {
        var requiredPrice = isBuy
            ? entry + risk * minimumRewardRisk
            : entry - risk * minimumRewardRisk;
        return isBuy
            ? CeilingToTick(Math.Max(target, requiredPrice), tickSize)
            : FloorToTick(Math.Min(target, requiredPrice), tickSize);
    }

    private static decimal NearestTick(decimal price, decimal tickSize) =>
        Math.Round(price / tickSize, 0, MidpointRounding.AwayFromZero) * tickSize;

    private static decimal FloorToTick(decimal price, decimal tickSize) =>
        Math.Floor(price / tickSize) * tickSize;

    private static decimal CeilingToTick(decimal price, decimal tickSize) =>
        Math.Ceiling(price / tickSize) * tickSize;

    private static string FormatTickSize(decimal tickSize) =>
        tickSize.ToString("0.################", System.Globalization.CultureInfo.InvariantCulture);

    private async Task<CandidateGenerationResult> CachedOrUnavailableAsync(
        string timeframe,
        string unavailableReason,
        CancellationToken cancellationToken)
    {
        var cached = await generator.GetLatestAsync(cancellationToken);
        if (!cached.Available || !string.Equals(cached.Timeframe, timeframe, StringComparison.OrdinalIgnoreCase))
            return CandidateGenerationResult.Unavailable(unavailableReason);

        return cached with
        {
            IsStale = true,
            Message = $"{unavailableReason} Показани са запазените сценарии от последното успешно генериране. {cached.Message}"
        };
    }
}
