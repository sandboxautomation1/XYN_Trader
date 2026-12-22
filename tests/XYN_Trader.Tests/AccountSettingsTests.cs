using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Configuration;
using System.Net;
using System.Text;
using System.Text.Json;
using XYN_Trader.Models;
using XYN_Trader.Services;

namespace XYN_Trader.Tests;

public sealed class AccountSettingsTests
{
    [Theory]
    [InlineData("0", false)]
    [InlineData("0.01", true)]
    [InlineData("1.5", true)]
    [InlineData("100", true)]
    [InlineData("100.01", false)]
    public void ValidatesRiskPercent(string value, bool expected) =>
        Assert.Equal(expected, AccountSettingsService.IsValid(decimal.Parse(value, System.Globalization.CultureInfo.InvariantCulture)));

    [Fact]
    public void SavesAndReloadsSettings()
    {
        var directory = Directory.CreateTempSubdirectory("xyn-account-test-");
        try
        {
            var environment = new TestEnvironment { ContentRootPath = directory.FullName };
            var logger = NullLogger<AccountSettingsService>.Instance;
            var settings = new AccountSettingsService(environment, logger);
            Assert.Null(settings.RiskPercent);
            settings.Save(0.75m);
            Assert.Equal(0.75m, new AccountSettingsService(environment, logger).RiskPercent);
            Assert.Throws<ArgumentOutOfRangeException>(() => settings.Save(0m));
            Assert.Equal(0.75m, settings.RiskPercent);
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    [Theory]
    [InlineData("calculated", true)]
    [InlineData("below_minimum", false)]
    public async Task AutomaticOrderUsesCalculatedVolumeOnlyWhenExecutable(string status, bool expectedOrder)
    {
        var directory = Directory.CreateTempSubdirectory("xyn-trade-test-");
        try
        {
            var settings = new AccountSettingsService(
                new TestEnvironment { ContentRootPath = directory.FullName }, NullLogger<AccountSettingsService>.Instance);
            var handler = new BridgeHandler(status, quote: 3670);
            using var client = new HttpClient(handler) { BaseAddress = new Uri("http://localhost/") };
            var configuration = new ConfigurationBuilder().Build();
            var provider = new Mt5MarketDataProvider(client, configuration);
            var environment = new TestEnvironment { ContentRootPath = directory.FullName };
            var journal = new AutomaticMt5OrderJournal(environment, NullLogger<AutomaticMt5OrderJournal>.Instance);
            var statuses = new PublicationOrderStatusService(environment, NullLogger<PublicationOrderStatusService>.Instance);
            var trader = new TelegramMt5AutoTrader(new TestClientFactory(client), configuration, settings, provider,
                NullLogger<TelegramMt5AutoTrader>.Instance, journal, statuses);
            var post = new TelegramChannelPost("1:2", 1, "Test", 2, DateTimeOffset.UtcNow,
                "BUY SL: 1900 TP1: 2100");

            Assert.Null(await trader.TryOpenPositionAsync(post));
            Assert.Equal("skipped", statuses.Get(post.Key)?.State);
            Assert.Empty(handler.Paths);
            settings.Save(0.75m);
            var ambiguous = post with { Key = "1:3", Text = "BUY or SELL SL: 1900 TP1: 2100" };
            Assert.Null(await trader.TryOpenPositionAsync(ambiguous));
            Assert.Contains("и BUY, и SELL", statuses.Get(ambiguous.Key)!.Reason);
            Assert.Empty(handler.Paths);
            var reloadedStatuses = new PublicationOrderStatusService(environment, NullLogger<PublicationOrderStatusService>.Instance);
            Assert.Equal(statuses.Get(ambiguous.Key), reloadedStatuses.Get(ambiguous.Key));
            post = post with { Text = @"\*🟥 XAUUSD - SELL\*\
\*Entry:\* 3667+ 3670\
\*SL:\* 3680\
\*TP1:\* 3664\
\*TP OPEN\*\
\*🟥 XAUUSD SELL" };
            Assert.True(TelegramChannelFeedService.IsSignalPost(post.Text));
            var ticket = await trader.TryOpenPositionAsync(post);
            Assert.Equal(expectedOrder ? 42L : null, ticket);
            Assert.Equal(expectedOrder, handler.Paths.Contains("/order"));
            Assert.Equal(expectedOrder ? 1 : 0, journal.Orders.Count);
            Assert.Equal(expectedOrder ? "accepted" : "skipped", statuses.Get(post.Key)?.State);
            if (expectedOrder)
            {
                Assert.Equal(0.12m, handler.OrderVolume);
                var saved = Assert.Single(new AutomaticMt5OrderJournal(environment, NullLogger<AutomaticMt5OrderJournal>.Instance).Orders);
                Assert.Equal(post.Key, saved.Source.Key);
                Assert.Equal(42L, saved.Ticket);
                Assert.Equal("accepted", saved.Status);
                Assert.True(journal.HasOrder(post.Key));
                Assert.Null(await trader.TryOpenPositionAsync(post, manual: true));
                Assert.Equal(1, handler.Paths.Count(path => path == "/order"));
            }
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    [Theory]
    [InlineData(true)]
    public async Task SendsOnlyDirectionallyValidTargetsWithOriginalIndices(bool hedging)
    {
        var directory = Directory.CreateTempSubdirectory("xyn-filter-test-");
        try
        {
            var environment = new TestEnvironment { ContentRootPath = directory.FullName };
            var settings = new AccountSettingsService(environment, NullLogger<AccountSettingsService>.Instance);
            settings.Save(0.75m);
            var handler = new BridgeHandler("calculated", hedging, quote: 3600);
            using var client = new HttpClient(handler) { BaseAddress = new Uri("http://localhost/") };
            var configuration = new ConfigurationBuilder().Build();
            var journal = new AutomaticMt5OrderJournal(environment, NullLogger<AutomaticMt5OrderJournal>.Instance);
            var statuses = new PublicationOrderStatusService(environment, NullLogger<PublicationOrderStatusService>.Instance);
            var trader = new TelegramMt5AutoTrader(new TestClientFactory(client), configuration, settings,
                new Mt5MarketDataProvider(client, configuration), NullLogger<TelegramMt5AutoTrader>.Instance, journal, statuses);
            var post = new TelegramChannelPost("1:2", 1, "Test", 2, DateTimeOffset.UtcNow,
                "SELL SL: 3615 TP1: 3597 TP2: 3594 TP3: 3590 TP4: 3587 TP5: 3684 TP6: 3670 TP7: 3550");

            Assert.Equal(42L, await trader.TryOpenPositionAsync(post));
            Assert.Equal(new decimal[] { 3597, 3594, 3590, 3587, 3550 },
                handler.Orders.Select(order => order.GetProperty("tp").GetDecimal()));
            Assert.Equal(new[] { 1, 2, 3, 4, 7 },
                journal.FindAllBySource(post.Key).Select(order => order.TakeProfitIndex));
            Assert.Contains("TP5, TP6", statuses.Get(post.Key)!.Reason);
        }
        finally { directory.Delete(recursive: true); }
    }

    [Theory]
    [InlineData(true, 0.12, 5)]
    [InlineData(true, 0.04, 4)]
    [InlineData(false, 0.12, 0)]
    public async Task SplitsRiskAcrossTargetsOnlyWhenBrokerAllowsIt(bool hedging, double volume, int expectedOrders)
    {
        var directory = Directory.CreateTempSubdirectory("xyn-target-test-");
        try
        {
            var environment = new TestEnvironment { ContentRootPath = directory.FullName };
            var settings = new AccountSettingsService(environment, NullLogger<AccountSettingsService>.Instance);
            settings.Save(0.75m);
            var handler = new BridgeHandler("calculated", hedging, volume);
            using var client = new HttpClient(handler) { BaseAddress = new Uri("http://localhost/") };
            var configuration = new ConfigurationBuilder().Build();
            var journal = new AutomaticMt5OrderJournal(environment, NullLogger<AutomaticMt5OrderJournal>.Instance);
            var statuses = new PublicationOrderStatusService(environment, NullLogger<PublicationOrderStatusService>.Instance);
            var trader = new TelegramMt5AutoTrader(new TestClientFactory(client), configuration, settings,
                new Mt5MarketDataProvider(client, configuration), NullLogger<TelegramMt5AutoTrader>.Instance, journal, statuses);
            var post = new TelegramChannelPost("1:2", 1, "Test", 2, DateTimeOffset.UtcNow,
                "XAUUSD SELL\nSL: 2010\nTP1: 1990\nTP2: 1980\nTP3: 1970\nTP4: 1960\nTP5: 1950\nSELL");
            var expired = post with { Key = "1:3", Text = "XAUUSD SELL\nSL: 2100\nTP1: 2050" };
            Assert.Null(await trader.TryOpenPositionAsync(expired));
            Assert.Contains("TP1 2050", statuses.Get(expired.Key)!.Reason);
            Assert.DoesNotContain("/signal-calculator", handler.Paths);
            var ticket = await trader.TryOpenPositionAsync(post);
            Assert.Equal(expectedOrders == 0 ? null : 42L, ticket);
            Assert.Equal(expectedOrders, handler.Orders.Count);
            Assert.Equal(expectedOrders, journal.FindAllBySource(post.Key).Count);
            if (expectedOrders == 5)
            {
                Assert.Equal(new decimal[] { 1990, 1980, 1970, 1960, 1950 },
                    handler.Orders.Select(order => order.GetProperty("tp").GetDecimal()));
                Assert.All(handler.Orders, order => Assert.Equal(2010m, order.GetProperty("sl").GetDecimal()));
                Assert.Equal(0.12m, handler.Orders.Sum(order => order.GetProperty("volume").GetDecimal()));
                Assert.Equal(new[] { 0.02m, 0.02m, 0.02m, 0.03m, 0.03m },
                    handler.Orders.Select(order => order.GetProperty("volume").GetDecimal()));
                Assert.Null(await trader.TryOpenPositionAsync(post, manual: true));
                Assert.Equal(5, handler.Orders.Count);
            }
            else Assert.Equal(expectedOrders > 0 ? "partial" : "skipped", statuses.Get(post.Key)?.State);
        }
        finally { directory.Delete(recursive: true); }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task StopsRemainingOrdersWhenBrokerReportsInsufficientFunds(bool manual)
    {
        var directory = Directory.CreateTempSubdirectory("xyn-margin-test-");
        try
        {
            var environment = new TestEnvironment { ContentRootPath = directory.FullName };
            var settings = new AccountSettingsService(environment, NullLogger<AccountSettingsService>.Instance);
            settings.Save(0.75m);
            var handler = new BridgeHandler("calculated", volume: 0.10, acceptedLimit: 3);
            using var client = new HttpClient(handler) { BaseAddress = new Uri("http://localhost/") };
            var configuration = new ConfigurationBuilder().Build();
            var journal = new AutomaticMt5OrderJournal(environment, NullLogger<AutomaticMt5OrderJournal>.Instance);
            var statuses = new PublicationOrderStatusService(environment, NullLogger<PublicationOrderStatusService>.Instance);
            var trader = new TelegramMt5AutoTrader(new TestClientFactory(client), configuration, settings,
                new Mt5MarketDataProvider(client, configuration), NullLogger<TelegramMt5AutoTrader>.Instance, journal, statuses);
            var post = new TelegramChannelPost("1:2", 1, "Test", 2, DateTimeOffset.UtcNow,
                "SELL\nSL: 2010\nTP1: 1990\nTP2: 1980\nTP3: 1970\nTP4: 1960\nTP5: 1950");

            Assert.Equal(42L, await trader.TryOpenPositionAsync(post, manual));
            Assert.Equal(4, handler.Orders.Count);
            Assert.Equal("partial", statuses.Get(post.Key)?.State);
            Assert.Equal(new[] { "accepted", "accepted", "accepted", "rejected", "not_sent" },
                journal.FindAllBySource(post.Key).Select(order => order.Status));
            Assert.Null(await trader.TryOpenPositionAsync(post, manual));
            Assert.Equal(4, handler.Orders.Count);
        }
        finally { directory.Delete(recursive: true); }
    }

    private sealed class TestClientFactory(HttpClient client) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => client;
    }

    private sealed class BridgeHandler(string status, bool hedging = true, double volume = 0.12, int quote = 2000, int? acceptedLimit = null) : HttpMessageHandler
    {
        public List<string> Paths { get; } = [];
        public decimal? OrderVolume { get; private set; }
        public List<JsonElement> Orders { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var path = request.RequestUri!.AbsolutePath;
            Paths.Add(path);
            string body;
            if (path == "/tick/XAUUSD")
                body = JsonSerializer.Serialize(new { time = DateTimeOffset.UtcNow.ToUnixTimeSeconds(), bid = quote, ask = quote + 1 });
            else if (path == "/signal-calculator")
                body = JsonSerializer.Serialize(new { risk_percent = 0.75m, hedging_enabled = hedging,
                    results = new[] { new { signal_id = "1:2", status, volume_lots = volume, volume_min = 0.01m, volume_step = 0.01m } } });
            else if (path == "/order")
            {
                using var document = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(cancellationToken));
                OrderVolume = document.RootElement.GetProperty("volume").GetDecimal();
                Orders.Add(document.RootElement.Clone());
                if (acceptedLimit is { } limit && Orders.Count > limit)
                    return new HttpResponseMessage(HttpStatusCode.Conflict) {
                        Content = new StringContent("{\"detail\":\"NO_MONEY: MT5 rejected the order (10019)\"}", Encoding.UTF8, "application/json") };
                body = JsonSerializer.Serialize(new { status = "ok", ticket = 41 + Orders.Count });
            }
            else throw new InvalidOperationException(path);
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(body, Encoding.UTF8, "application/json") };
        }
    }

    private sealed class TestEnvironment : IWebHostEnvironment
    {
        public string ApplicationName { get; set; } = "Tests";
        public string EnvironmentName { get; set; } = "Testing";
        public string ContentRootPath { get; set; } = "";
        public IFileProvider ContentRootFileProvider { get; set; } = new NullFileProvider();
        public string WebRootPath { get; set; } = "";
        public IFileProvider WebRootFileProvider { get; set; } = new NullFileProvider();
    }
}
