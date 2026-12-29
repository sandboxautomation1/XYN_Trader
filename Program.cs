using XYN_Trader.Components;
using XYN_Trader.Models;
using XYN_Trader.Services;
using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Xml.Linq;

var builder = WebApplication.CreateBuilder(args);
builder.Services.ConfigureHttpJsonOptions(options =>
    options.SerializerOptions.Converters.Add(
        new JsonStringEnumConverter(JsonNamingPolicy.CamelCase)));

builder.Services
    .AddRazorComponents()
    .AddInteractiveServerComponents();
builder.Services.AddSingleton<DemoMarketDataService>();
builder.Services.AddSingleton<TechnicalAnalysisService>();
builder.Services.AddSingleton<BearishTrendAnalysisService>();
builder.Services.AddSingleton<BullishTrendAnalysisService>();
builder.Services.AddSingleton<TechnicalDashboardService>();
builder.Services.AddSingleton<TechnicalSignalService>();
builder.Services.AddSingleton<MethodologySignalService>();
builder.Services.AddScoped<SetupCheckService>();
builder.Services.AddScoped<TimeframePreferenceService>();
builder.Services.AddSingleton<ScenarioAssessmentService>();
builder.Services.AddScoped<PositionReviewService>();
builder.Services.AddSingleton<PricePredictionService>();
builder.Services.AddHttpClient("BlsCalendar", (serviceProvider, client) =>
{
    var configuration = serviceProvider.GetRequiredService<IConfiguration>();
    var blsContact = configuration["EconomicCalendar:BlsContact"]?.Trim();
    var contactComment = string.IsNullOrWhiteSpace(blsContact) ? string.Empty : $" (+{blsContact})";
    client.BaseAddress = new Uri(EconomicCalendarService.BlsCalendarUrl, UriKind.Absolute);
    client.Timeout = TimeSpan.FromSeconds(15);
    client.DefaultRequestHeaders.UserAgent.ParseAdd($"XYN-Trader/0.1{contactComment}");
});
builder.Services.AddHttpClient("BeaCalendar", client =>
{
    client.BaseAddress = new Uri("https://www.bea.gov/", UriKind.Absolute);
    client.Timeout = TimeSpan.FromSeconds(15);
    client.DefaultRequestHeaders.UserAgent.ParseAdd("XYN-Trader/0.1");
});
builder.Services.AddHttpClient("FedCalendar", client =>
{
    client.BaseAddress = new Uri(EconomicCalendarService.FomcCalendarUrl, UriKind.Absolute);
    client.Timeout = TimeSpan.FromSeconds(15);
    client.DefaultRequestHeaders.UserAgent.ParseAdd("XYN-Trader/0.1");
});
builder.Services.AddHttpClient("CensusCalendar", client =>
{
    client.BaseAddress = new Uri(EconomicCalendarService.CensusCalendarUrl, UriKind.Absolute);
    client.Timeout = TimeSpan.FromSeconds(15);
    client.DefaultRequestHeaders.UserAgent.ParseAdd("XYN-Trader/0.1");
});
builder.Services.AddSingleton<EconomicCalendarService>();
builder.Services.AddHttpClient("GdeltNews", (serviceProvider, client) =>
{
    var configuration = serviceProvider.GetRequiredService<IConfiguration>();
    var baseAddress = configuration["NewsFeed:BaseAddress"] ?? NewsFeedService.DefaultBaseAddress;
    client.BaseAddress = new Uri(baseAddress, UriKind.Absolute);
    client.Timeout = TimeSpan.FromSeconds(12);
    client.DefaultRequestHeaders.UserAgent.ParseAdd("XYN-Trader/0.1");
});
builder.Services.AddHttpClient("AlphaVantageNews", client =>
{
    client.BaseAddress = new Uri(NewsFeedService.AlphaVantageBaseAddress, UriKind.Absolute);
    client.Timeout = TimeSpan.FromSeconds(15);
    client.DefaultRequestHeaders.UserAgent.ParseAdd("XYN-Trader/0.1");
});
// Alpha Vantage requires its API key in the query string; suppress request-URI info logs.
builder.Logging.AddFilter("System.Net.Http.HttpClient.AlphaVantageNews", LogLevel.Warning);
builder.Services.AddSingleton<NewsFeedService>();
builder.Services.AddSingleton<TelegramChannelFeedService>();
builder.Services.AddSingleton<AccountSettingsService>();
builder.Services.AddSingleton<AutomaticMt5RiskPolicySettingsService>();
builder.Services.AddSingleton<AutomaticMt5OrderJournal>();
builder.Services.AddSingleton<AutomaticMt5RiskStateService>();
builder.Services.AddSingleton<AutomaticMt5ActionLog>();
builder.Services.AddSingleton<PublicationOrderStatusService>();
builder.Services.AddHostedService(serviceProvider =>
    serviceProvider.GetRequiredService<TelegramChannelFeedService>());
builder.Services.AddHttpClient("TelegramAutoTrade", (serviceProvider, client) =>
{
    var configuration = serviceProvider.GetRequiredService<IConfiguration>();
    var baseAddress = configuration["MT5Bridge:BaseAddress"] ?? Mt5MarketDataProvider.DefaultBaseAddress;
    client.BaseAddress = new Uri(baseAddress, UriKind.Absolute);
    client.Timeout = TimeSpan.FromSeconds(10);
});
builder.Services.AddSingleton<TelegramMt5AutoTrader>();
builder.Services.AddHostedService<AutomaticMt5PositionMonitorService>();
builder.Services.AddHttpClient<CandidateGeneratorClient>((serviceProvider, client) =>
{
    var configuration = serviceProvider.GetRequiredService<IConfiguration>();
    var baseAddress = configuration["AIService:BaseAddress"] ?? CandidateGeneratorClient.DefaultBaseAddress;
    client.BaseAddress = new Uri(baseAddress, UriKind.Absolute);
    client.Timeout = TimeSpan.FromSeconds(120);
});
builder.Services.AddScoped<LiveSignalService>();
builder.Services.AddHttpClient<Mt5MarketDataProvider>((serviceProvider, client) =>
{
    var configuration = serviceProvider.GetRequiredService<IConfiguration>();
    var baseAddress = configuration["MT5Bridge:BaseAddress"] ?? Mt5MarketDataProvider.DefaultBaseAddress;
    client.BaseAddress = new Uri(baseAddress, UriKind.Absolute);
    client.Timeout = TimeSpan.FromSeconds(10);
})
.ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
{
    // Uvicorn keeps idle HTTP connections for 60 seconds. Expire pooled client connections first.
    PooledConnectionIdleTimeout = TimeSpan.FromSeconds(15)
});
builder.Services.AddHttpClient("FredMarketData", client =>
{
    client.BaseAddress = new Uri("https://api.stlouisfed.org/", UriKind.Absolute);
    client.Timeout = TimeSpan.FromSeconds(15);
});
// FRED requires its API key in the query string; suppress request-URI info logs.
builder.Logging.AddFilter("System.Net.Http.HttpClient.FredMarketData", LogLevel.Warning);
builder.Services.AddSingleton<FredMarketDataProvider>();
builder.Services.AddHttpClient("TwelveData", client =>
{
    client.BaseAddress = new Uri(TwelveDataMarketDataProvider.ApiBaseAddress, UriKind.Absolute);
    client.Timeout = TimeSpan.FromSeconds(15);
});
builder.Services.AddScoped(serviceProvider =>
{
    var client = serviceProvider.GetRequiredService<IHttpClientFactory>().CreateClient("TwelveData");
    var apiKey = serviceProvider.GetRequiredService<IConfiguration>()["TwelveData:ApiKey"];
    return new TwelveDataMarketDataProvider(client, apiKey);
});
builder.Services.AddScoped<SignalMarketDataService>();
builder.Services.AddSingleton<TechnicalTradeSignalService>();
builder.Services.AddSingleton<TrendFollowingSignalService>();
builder.Services.AddHttpClient("MT5LearningHistory", (serviceProvider, client) =>
{
    var configuration = serviceProvider.GetRequiredService<IConfiguration>();
    var baseAddress = configuration["MT5Bridge:BaseAddress"] ?? Mt5MarketDataProvider.DefaultBaseAddress;
    client.BaseAddress = new Uri(baseAddress, UriKind.Absolute);
    client.Timeout = TimeSpan.FromSeconds(30);
})
.ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
{
    PooledConnectionIdleTimeout = TimeSpan.FromSeconds(15)
});
builder.Services.AddHostedService<SignalLearningCollectorService>();

var app = builder.Build();

if (!app.Environment.IsDevelopment())
{
    app.UseExceptionHandler("/Error", createScopeForErrors: true);
    app.UseHsts();
}

app.UseHttpsRedirection();
app.UseAntiforgery();
app.MapStaticAssets();

app.MapGet("/health", () => Results.Ok(new { status = "ok", environment = app.Environment.EnvironmentName }));
app.MapGet("/api/market/snapshot", async (
    HttpContext context,
    Mt5MarketDataProvider provider,
    string? interval,
    CancellationToken cancellationToken) =>
{
    var intervalCode = interval?.ToLowerInvariant() switch
    {
        "m1" or "1min" => "M1",
        "m5" or "5min" => "M5",
        "m15" or "15min" => "M15",
        "m30" or "30min" => "M30",
        "h1" or "1h" or null or "" => "H1",
        "h4" or "4h" => "H4",
        "d1" or "1day" => "D1",
        _ => interval?.ToUpperInvariant() ?? "H1"
    };
    var result = await provider.GetSnapshotAsync(intervalCode, cancellationToken);
    var envelope = ApiEnvelope<MarketDataResult>.Create(result, context.TraceIdentifier);
    return result.ConnectionStatus == MarketConnectionStatus.Connected
        ? Results.Ok(envelope)
        : Results.Json(envelope, statusCode: result.ConnectionStatus == MarketConnectionStatus.Disconnected
            ? StatusCodes.Status503ServiceUnavailable
            : StatusCodes.Status502BadGateway);
});
app.MapGet("/api/analysis", async (
    HttpContext context,
    Mt5MarketDataProvider marketProvider,
    TechnicalAnalysisService analysisService,
    string? timeframe,
    CancellationToken cancellationToken) =>
{
    var timeframeCode = timeframe?.ToLowerInvariant() switch
    {
        "m1" or "1min" => "M1",
        "m5" or "5min" => "M5",
        "m15" or "15min" => "M15",
        "m30" or "30min" => "M30",
        "h4" or "4h" => "H4",
        "d1" or "1day" => "D1",
        "h1" or "1h" or null or "" => "H1",
        _ => timeframe!.ToUpperInvariant()
    };
    var market = await marketProvider.GetSnapshotAsync(timeframeCode, cancellationToken);
    if (market.Snapshot is null)
    {
        var statusCode = market.ConnectionStatus == MarketConnectionStatus.Disconnected
            ? StatusCodes.Status503ServiceUnavailable
            : StatusCodes.Status502BadGateway;
        return Results.Json(new { error = market.Message, source = market.Source, timeframe = timeframeCode }, statusCode: statusCode);
    }

    var analysis = analysisService.Analyze(market.Snapshot, timeframeCode);
    return Results.Ok(ApiEnvelope<AnalysisSnapshot>.Create(analysis, context.TraceIdentifier));
});
app.MapGet("/api/technical-dashboard", async (
    HttpContext context,
    Mt5MarketDataProvider marketProvider,
    TechnicalDashboardService dashboardService,
    string? timeframe,
    CancellationToken cancellationToken) =>
{
    var timeframeCode = timeframe?.Trim().ToLowerInvariant() switch
    {
        "m1" or "1min" => "M1",
        "m5" or "5min" => "M5",
        "m15" or "15min" => "M15",
        "m30" or "30min" => "M30",
        "h4" or "4h" => "H4",
        "d1" or "1day" => "D1",
        "h1" or "1h" or null or "" => "H1",
        _ => null
    };
    if (timeframeCode is null)
        return Results.BadRequest(new { error = "Невалидна времева рамка. Допустими стойности: M1, M5, M15, M30, H1, H4, D1.", traceId = context.TraceIdentifier });

    var market = await marketProvider.GetSnapshotAsync(timeframeCode, cancellationToken);
    if (market.Snapshot is null)
    {
        var statusCode = market.ConnectionStatus == MarketConnectionStatus.Disconnected
            ? StatusCodes.Status503ServiceUnavailable
            : StatusCodes.Status502BadGateway;
        return Results.Json(new { error = market.Message, source = market.Source, timeframe = timeframeCode, traceId = context.TraceIdentifier }, statusCode: statusCode);
    }

    var dashboard = dashboardService.Build(market.Snapshot, timeframeCode);
    var result = new TechnicalDashboardResult(market.Source, market.Freshness, market.ReceivedAtUtc, dashboard);
    return Results.Ok(ApiEnvelope<TechnicalDashboardResult>.Create(result, context.TraceIdentifier));
});
app.MapGet("/api/technical-signal", async (
    HttpContext context,
    Mt5MarketDataProvider marketProvider,
    TechnicalSignalService signalService,
    string? timeframe,
    CancellationToken cancellationToken) =>
{
    string? timeframeCode = timeframe?.Trim().ToLowerInvariant() switch
    {
        "5m" or "m5" => "M5",
        "15m" or "m15" => "M15",
        "1h" or "h1" => "H1",
        "1d" or "d1" => "D1",
        _ => null
    };
    if (timeframeCode is null)
    {
        return Results.BadRequest(new
        {
            error = "Невалидна времева рамка. Допустими стойности: 5m, 15m, 1h, 1d.",
            traceId = context.TraceIdentifier
        });
    }

    var market = await marketProvider.GetSnapshotAsync(timeframeCode, cancellationToken);
    if (market.Snapshot is null)
    {
        var statusCode = market.ConnectionStatus == MarketConnectionStatus.Disconnected
            ? StatusCodes.Status503ServiceUnavailable
            : StatusCodes.Status502BadGateway;
        return Results.Json(new
        {
            error = market.Message ?? "MT5 не върна данни за сигнала.",
            source = market.Source,
            timeframe = timeframeCode,
            traceId = context.TraceIdentifier
        }, statusCode: statusCode);
    }

    var signal = signalService.Analyze(market.Snapshot, timeframeCode) with
    {
        IsStale = market.Freshness != MarketFreshness.Fresh,
        DataWarning = market.Message
    };
    return Results.Ok(ApiEnvelope<TechnicalSignalSnapshot>.Create(signal, context.TraceIdentifier));
});
app.MapGet("/api/scenarios/status.xml", async (
    HttpContext context,
    ScenarioAssessmentService service,
    CancellationToken cancellationToken) =>
{
    var report = await service.AssessAsync(cancellationToken);
    context.Response.Headers.CacheControl = "no-store, no-cache, max-age=0";
    var document = new XDocument(
        new XElement("report",
            new XAttribute("generatedAtUtc", report.GeneratedAtUtc.ToString("O", CultureInfo.InvariantCulture)),
            new XAttribute("symbol", report.Symbol),
            new XElement("scenarios", report.Scenarios.Select(scenario =>
                new XElement("scenario",
                    new XAttribute("id", scenario.Id),
                    new XElement("name", scenario.Name),
                    new XElement("timeframe", scenario.Timeframe),
                    new XElement("status", scenario.Status),
                    new XElement("signal", scenario.Signal),
                    new XElement("reason", scenario.Reason),
                    new XElement("price", scenario.Price?.ToString(CultureInfo.InvariantCulture) ?? string.Empty),
                    new XElement("entry", scenario.Entry?.ToString(CultureInfo.InvariantCulture) ?? string.Empty),
                    new XElement("stopLoss", scenario.StopLoss?.ToString(CultureInfo.InvariantCulture) ?? string.Empty),
                    new XElement("takeProfit", scenario.TakeProfit?.ToString(CultureInfo.InvariantCulture) ?? string.Empty),
                    new XElement("expectedOutcome", scenario.ExpectedOutcome),
                    new XElement("traderAction", scenario.TraderAction),
                    new XElement("updatedAtUtc", scenario.UpdatedAtUtc?.ToString("O", CultureInfo.InvariantCulture) ?? string.Empty))))));
    return Results.Text(document.ToString(SaveOptions.DisableFormatting), "application/xml; charset=utf-8");
});
app.MapGet("/api/scenarios/status.csv", async (
    HttpContext context,
    ScenarioAssessmentService service,
    CancellationToken cancellationToken) =>
{
    var report = await service.AssessAsync(cancellationToken);
    context.Response.Headers.CacheControl = "no-store, no-cache, max-age=0";
    static string Csv(string? value) => $"\"{(value ?? string.Empty).Replace("\"", "\"\"")}\"";
    var lines = new List<string>
    {
        "id,name,timeframe,status,signal,reason,price,updatedAtUtc,entry,stopLoss,takeProfit,expectedOutcome,traderAction"
    };
    lines.AddRange(report.Scenarios.Select(scenario => string.Join(",",
        Csv(scenario.Id),
        Csv(scenario.Name),
        Csv(scenario.Timeframe),
        Csv(scenario.Status),
        Csv(scenario.Signal),
        Csv(scenario.Reason),
        Csv(scenario.Price?.ToString(CultureInfo.InvariantCulture)),
        Csv(scenario.UpdatedAtUtc?.ToString("O", CultureInfo.InvariantCulture)),
        Csv(scenario.Entry?.ToString(CultureInfo.InvariantCulture)),
        Csv(scenario.StopLoss?.ToString(CultureInfo.InvariantCulture)),
        Csv(scenario.TakeProfit?.ToString(CultureInfo.InvariantCulture)),
        Csv(scenario.ExpectedOutcome),
        Csv(scenario.TraderAction))));
    return Results.Text(string.Join(Environment.NewLine, lines), "text/csv; charset=utf-8");
});
app.MapGet("/api/price-prediction", async (
    HttpContext context,
    Mt5MarketDataProvider marketProvider,
    PricePredictionService predictionService,
    CancellationToken cancellationToken) =>
{
    var market = await marketProvider.GetSnapshotAsync("M5", cancellationToken);
    if (market.Snapshot is null)
    {
        var statusCode = market.ConnectionStatus == MarketConnectionStatus.Disconnected
            ? StatusCodes.Status503ServiceUnavailable
            : StatusCodes.Status502BadGateway;
        return Results.Json(new { error = market.Message, source = market.Source, timeframe = "M5" }, statusCode: statusCode);
    }

    var prediction = predictionService.Analyze(market.Snapshot);
    return Results.Ok(ApiEnvelope<PricePredictionSnapshot>.Create(prediction, context.TraceIdentifier));
});
app.MapGet("/api/news", async (
    HttpContext context,
    NewsFeedService newsFeed,
    CancellationToken cancellationToken) =>
{
    var result = await newsFeed.GetLatestAsync(cancellationToken: cancellationToken);
    var envelope = ApiEnvelope<NewsFeedSnapshot>.Create(result, context.TraceIdentifier);
    return result.Available
        ? Results.Ok(envelope)
        : Results.Json(envelope, statusCode: StatusCodes.Status502BadGateway);
});
app.MapGet("/api/economic-calendar", async (
    HttpContext context,
    EconomicCalendarService calendar,
    int? days,
    bool? refresh,
    CancellationToken cancellationToken) =>
{
    var result = await calendar.GetLatestAsync(days ?? 7, refresh == true, cancellationToken);
    var envelope = ApiEnvelope<EconomicCalendarSnapshot>.Create(result, context.TraceIdentifier);
    return result.Available
        ? Results.Ok(envelope)
        : Results.Json(envelope, statusCode: StatusCodes.Status503ServiceUnavailable);
});
app.MapGet("/api/learning/status", async (
    HttpContext context,
    CandidateGeneratorClient learningClient,
    double? spreadPrice,
    double? commissionR,
    double? slippagePricePerSide,
    CancellationToken cancellationToken) =>
{
    var result = await learningClient.GetLearningStatusAsync(
        cancellationToken,
        spreadPrice,
        commissionR,
        slippagePricePerSide);
    if (!result.Available || result.Status is null)
        return Results.Json(new { error = result.Message }, statusCode: StatusCodes.Status503ServiceUnavailable);

    return Results.Ok(ApiEnvelope<LearningStatusSnapshot>.Create(result.Status, context.TraceIdentifier));
});
app.MapGet("/api/user/profile", async (
    HttpContext context,
    CandidateGeneratorClient userDataClient,
    CancellationToken cancellationToken) =>
{
    var result = await userDataClient.GetUserProfileAsync(cancellationToken);
    if (!result.Available || result.Profile is null)
        return Results.Json(new { error = result.Message }, statusCode: StatusCodes.Status503ServiceUnavailable);

    return Results.Ok(ApiEnvelope<UserProfileSnapshot>.Create(result.Profile, context.TraceIdentifier));
});
app.MapPut("/api/user/signals/{signalId}", async (
    HttpContext context,
    CandidateGeneratorClient userDataClient,
    string signalId,
    UserSignalJournalSaveRequest request,
    CancellationToken cancellationToken) =>
{
    if (string.IsNullOrWhiteSpace(signalId) || signalId.Length > 128 ||
        signalId.Any(character => !char.IsAsciiLetterOrDigit(character) && character is not '.' and not '_' and not '-'))
    {
        return Results.BadRequest(new { error = "Невалиден идентификатор на сценарий.", traceId = context.TraceIdentifier });
    }
    if (request.Note is null || request.Note.Length > 4000)
    {
        return Results.BadRequest(new { error = "Бележката трябва да е до 4 000 знака.", traceId = context.TraceIdentifier });
    }

    var result = await userDataClient.SaveUserSignalEntryAsync(
        signalId,
        request.IsFavorite,
        request.Note,
        cancellationToken);
    var envelope = ApiEnvelope<UserSignalJournalEntry?>.Create(result.Entry, context.TraceIdentifier);
    return result.Available
        ? Results.Ok(envelope)
        : Results.Json(envelope, statusCode: StatusCodes.Status503ServiceUnavailable);
});
app.MapGet("/api/backtesting", async (
    HttpContext context,
    CandidateGeneratorClient learningClient,
    string? horizon,
    string? start,
    string? end,
    decimal? spreadPrice,
    decimal? commissionR,
    decimal? slippagePricePerSide,
    CancellationToken cancellationToken) =>
{
    var suppliedCostCount = new[] { spreadPrice, commissionR, slippagePricePerSide }.Count(value => value.HasValue);
    if (suppliedCostCount is > 0 and < 3 ||
        spreadPrice.GetValueOrDefault() < 0 || commissionR.GetValueOrDefault() < 0 ||
        slippagePricePerSide.GetValueOrDefault() < 0)
    {
        return Results.BadRequest(new
        {
            error = "Задай едновременно неотрицателни spread, commission R и slippage на страна.",
            traceId = context.TraceIdentifier
        });
    }

    var selectedHorizon = horizon?.ToLowerInvariant() switch
    {
        "1h" or "24h" or "48h" => horizon!.ToLowerInvariant(),
        null or "" => "48h",
        _ => horizon!.ToLowerInvariant()
    };
    var result = await learningClient.GetBacktestAsync(
        selectedHorizon,
        start,
        end,
        spreadPrice,
        commissionR,
        slippagePricePerSide,
        cancellationToken);
    var envelope = ApiEnvelope<BacktestResultResponse>.Create(result, context.TraceIdentifier);
    return result.Available
        ? Results.Ok(envelope)
        : Results.Json(envelope, statusCode: StatusCodes.Status503ServiceUnavailable);
});
app.MapGet("/api/signals", async (
    HttpContext context,
    LiveSignalService data,
    string? status,
    string? direction,
    string? timeframe,
    string? horizon,
    string? date,
    string? search,
    CancellationToken cancellationToken) =>
{
    var result = await data.GetCandidatesAsync(cancellationToken);
    if (result.Available)
    {
        int? requestedHorizon = int.TryParse(horizon?.TrimEnd('H', 'h'), out var hours) ? hours : null;
        var today = DateTime.UtcNow.Date;
        var candidates = result.Candidates
            .Where(candidate => string.IsNullOrWhiteSpace(status) ||
                string.Equals(candidate.Status, status, StringComparison.OrdinalIgnoreCase))
            .Where(candidate => string.IsNullOrWhiteSpace(direction) ||
                string.Equals(candidate.Direction, direction, StringComparison.OrdinalIgnoreCase))
            .Where(candidate => string.IsNullOrWhiteSpace(timeframe) ||
                string.Equals(candidate.Timeframe, timeframe, StringComparison.OrdinalIgnoreCase))
            .Where(candidate => requestedHorizon is null || candidate.HorizonHours == requestedHorizon)
            .Where(candidate => date?.ToLowerInvariant() switch
            {
                "today" => candidate.TimestampUtc.UtcDateTime.Date == today,
                "yesterday" => candidate.TimestampUtc.UtcDateTime.Date == today.AddDays(-1),
                "older" => candidate.TimestampUtc.UtcDateTime.Date < today.AddDays(-1),
                _ => true
            })
            .Where(candidate => string.IsNullOrWhiteSpace(search) ||
                candidate.SignalId.Contains(search, StringComparison.OrdinalIgnoreCase) ||
                candidate.Direction.Contains(search, StringComparison.OrdinalIgnoreCase) ||
                candidate.PolicyVersion.Contains(search, StringComparison.OrdinalIgnoreCase))
            .ToArray();
        result = result with { Candidates = candidates };
    }

    var envelope = ApiEnvelope<CandidateGenerationResult>.Create(result, context.TraceIdentifier);
    return result.Available
        ? Results.Ok(envelope)
        : Results.Json(envelope, statusCode: StatusCodes.Status503ServiceUnavailable);
});

app.MapRazorComponents<App>()
    .AddInteractiveServerRenderMode();

app.Run();
