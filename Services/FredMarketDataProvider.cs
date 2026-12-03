using System.Globalization;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json.Serialization;
using XYN_Trader.Models;

namespace XYN_Trader.Services;

/// <summary>
/// Loads the daily Federal Reserve broad dollar index and 10-year Treasury yield from FRED.
/// DTWEXBGS is a broad-dollar proxy, not the ICE U.S. Dollar Index (DXY).
/// </summary>
public sealed class FredMarketDataProvider(
    IHttpClientFactory httpClientFactory,
    IConfiguration configuration)
{
    public const string DollarIndexDefaultSeriesId = "DTWEXBGS";
    public const string TreasuryYieldDefaultSeriesId = "DGS10";

    private const int EmaShortPeriod = 20;
    private const int EmaLongPeriod = 50;
    private const int MinimumObservations = EmaLongPeriod;
    private static readonly TimeSpan CacheDuration = TimeSpan.FromMinutes(30);
    private static readonly TimeSpan FailureCacheDuration = TimeSpan.FromMinutes(2);
    private static readonly TimeSpan ObservationLookback = TimeSpan.FromDays(240);
    private static readonly TimeSpan MaximumObservationAge = TimeSpan.FromDays(10);

    private readonly SemaphoreSlim _refreshLock = new(1, 1);
    private CrossMarketTrendContext? _cachedContext;
    private DateTimeOffset _cachedAtUtc;
    private TimeSpan _currentCacheDuration = FailureCacheDuration;

    public async Task<CrossMarketTrendContext> GetCrossMarketContextAsync(
        CancellationToken cancellationToken = default)
    {
        if (IsCacheFresh(DateTimeOffset.UtcNow))
            return _cachedContext!;

        await _refreshLock.WaitAsync(cancellationToken);
        try
        {
            var now = DateTimeOffset.UtcNow;
            if (IsCacheFresh(now))
                return _cachedContext!;

            var apiKey = configuration["Fred:ApiKey"]?.Trim();
            if (string.IsNullOrWhiteSpace(apiKey))
            {
                return new CrossMarketTrendContext(
                    null,
                    "Липсва FRED API ключ. Задайте Fred:ApiKey или Fred__ApiKey.",
                    null,
                    "Липсва FRED API ключ. Задайте Fred:ApiKey или Fred__ApiKey.");
            }

            var dollarSeriesId = GetSetting("Fred:DollarIndexSeriesId", DollarIndexDefaultSeriesId);
            var yieldSeriesId = GetSetting("Fred:TreasuryYieldSeriesId", TreasuryYieldDefaultSeriesId);
            var observationStart = DateOnly.FromDateTime(now.UtcDateTime.Subtract(ObservationLookback))
                .ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

            var dollarTask = FetchSeriesAsync(dollarSeriesId, apiKey, observationStart, cancellationToken);
            var yieldTask = FetchSeriesAsync(yieldSeriesId, apiKey, observationStart, cancellationToken);
            var results = await Task.WhenAll(dollarTask, yieldTask);

            var dollarReading = CreateReading("DXY", dollarSeriesId, results[0], now);
            var yieldReading = CreateReading("US10Y", yieldSeriesId, results[1], now);
            var context = new CrossMarketTrendContext(
                dollarReading,
                dollarReading is null ? results[0].Message : null,
                yieldReading,
                yieldReading is null ? results[1].Message : null);

            return Cache(context, dollarReading is not null && yieldReading is not null);
        }
        finally
        {
            _refreshLock.Release();
        }
    }

    private bool IsCacheFresh(DateTimeOffset now) =>
        _cachedContext is not null && now - _cachedAtUtc < _currentCacheDuration;

    private CrossMarketTrendContext Cache(CrossMarketTrendContext context, bool available)
    {
        _cachedContext = context;
        _cachedAtUtc = DateTimeOffset.UtcNow;
        _currentCacheDuration = available ? CacheDuration : FailureCacheDuration;
        return context;
    }

    private async Task<FredSeriesResult> FetchSeriesAsync(
        string seriesId,
        string apiKey,
        string observationStart,
        CancellationToken cancellationToken)
    {
        var path = "fred/series/observations" +
            $"?series_id={Uri.EscapeDataString(seriesId)}" +
            $"&api_key={Uri.EscapeDataString(apiKey)}" +
            "&file_type=json&sort_order=asc&limit=1000" +
            $"&observation_start={Uri.EscapeDataString(observationStart)}";

        try
        {
            var client = httpClientFactory.CreateClient("FredMarketData");
            using var response = await client.GetAsync(path, cancellationToken);
            if (!response.IsSuccessStatusCode)
            {
                var message = response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden
                    ? "FRED отказа заявката; проверете Fred:ApiKey."
                    : response.StatusCode == (HttpStatusCode)429
                        ? "FRED ограничи честотата на заявките; данните ще се опитат отново след малко."
                        : $"FRED върна HTTP {(int)response.StatusCode}.";
                return FredSeriesResult.Unavailable(message);
            }

            var payload = await response.Content.ReadFromJsonAsync<FredObservationsResponse>(
                cancellationToken: cancellationToken);
            if (payload?.Observations is null)
                return FredSeriesResult.Unavailable($"FRED не върна наблюдения за серия {seriesId}.");

            var observations = payload.Observations
                .Select(ParseObservation)
                .Where(observation => observation is not null)
                .Select(observation => observation!)
                .OrderBy(observation => observation.ObservedAtUtc)
                .ToArray();

            if (observations.Length < MinimumObservations)
                return FredSeriesResult.Unavailable(
                    $"FRED върна {observations.Length} валидни наблюдения за {seriesId}; нужни са поне {MinimumObservations}.");

            var latestObservation = observations[^1];
            var latestAge = DateTimeOffset.UtcNow - latestObservation.ObservedAtUtc;
            if (latestAge > MaximumObservationAge || latestAge < TimeSpan.FromDays(-1))
                return FredSeriesResult.Unavailable(
                    $"Последното наблюдение на серия {seriesId} е остаряло ({latestObservation.ObservedAtUtc:yyyy-MM-dd} UTC).");

            return FredSeriesResult.Available(observations);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return FredSeriesResult.Unavailable("Заявката към FRED изтече по време.");
        }
        catch (HttpRequestException)
        {
            return FredSeriesResult.Unavailable("FRED е недостъпен в момента.");
        }
        catch (System.Text.Json.JsonException)
        {
            return FredSeriesResult.Unavailable("FRED върна невалиден отговор.");
        }
    }

    private static Observation? ParseObservation(FredObservation observation)
    {
        if (!DateOnly.TryParseExact(
                observation.Date,
                "yyyy-MM-dd",
                CultureInfo.InvariantCulture,
                DateTimeStyles.None,
                out var date) ||
            !decimal.TryParse(
                observation.Value,
                NumberStyles.Float,
                CultureInfo.InvariantCulture,
                out var value))
        {
            return null;
        }

        return new Observation(
            value,
            new DateTimeOffset(date.ToDateTime(TimeOnly.MinValue), TimeSpan.Zero));
    }

    private static CrossMarketTrendReading? CreateReading(
        string symbol,
        string seriesId,
        FredSeriesResult result,
        DateTimeOffset now)
    {
        if (result.Observations is null)
            return null;

        var observations = result.Observations
            .Where(observation => observation.ObservedAtUtc <= now.AddDays(1))
            .ToArray();
        var values = observations.Select(observation => (double)observation.Value).ToArray();
        if (observations.Length < MinimumObservations ||
            !TryCalculateEma(values, EmaShortPeriod, out var ema20) ||
            !TryCalculateEma(values, EmaLongPeriod, out var ema50))
        {
            return null;
        }

        var latest = observations[^1];
        return new CrossMarketTrendReading(
            symbol,
            "D1",
            latest.Value,
            ema20,
            ema50,
            latest.ObservedAtUtc,
            "FRED",
            seriesId);
    }

    private static bool TryCalculateEma(IReadOnlyList<double> values, int period, out double ema)
    {
        ema = double.NaN;
        if (values.Count < period)
            return false;

        var current = values.Take(period).Average();
        var multiplier = 2d / (period + 1d);
        for (var index = period; index < values.Count; index++)
            current += (values[index] - current) * multiplier;

        ema = current;
        return double.IsFinite(ema);
    }

    private string GetSetting(string key, string fallback) =>
        string.IsNullOrWhiteSpace(configuration[key]) ? fallback : configuration[key]!.Trim();

    private sealed record FredObservationsResponse(
        [property: JsonPropertyName("observations")] IReadOnlyList<FredObservation>? Observations);

    private sealed record FredObservation(
        [property: JsonPropertyName("date")] string Date,
        [property: JsonPropertyName("value")] string Value);

    private sealed record Observation(decimal Value, DateTimeOffset ObservedAtUtc);

    private sealed record FredSeriesResult(IReadOnlyList<Observation>? Observations, string Message)
    {
        public static FredSeriesResult Available(IReadOnlyList<Observation> observations) =>
            new(observations, string.Empty);

        public static FredSeriesResult Unavailable(string message) => new(null, message);
    }
}
