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
            var handler = new BridgeHandler(status);
            using var client = new HttpClient(handler) { BaseAddress = new Uri("http://localhost/") };
            var configuration = new ConfigurationBuilder().Build();
            var provider = new Mt5MarketDataProvider(client, configuration);
            var environment = new TestEnvironment { ContentRootPath = directory.FullName };
            var journal = new AutomaticMt5OrderJournal(environment, NullLogger<AutomaticMt5OrderJournal>.Instance);
            var trader = new TelegramMt5AutoTrader(new TestClientFactory(client), configuration, settings, provider,
                NullLogger<TelegramMt5AutoTrader>.Instance, journal);
            var post = new TelegramChannelPost("1:2", 1, "Test", 2, DateTimeOffset.UtcNow,
                "BUY SL: 1900 TP1: 2100");

            Assert.Null(await trader.TryOpenPositionAsync(post));
            Assert.Empty(handler.Paths);
            settings.Save(0.75m);
            var ticket = await trader.TryOpenPositionAsync(post);
            Assert.Equal(expectedOrder ? 42L : null, ticket);
            Assert.Equal(expectedOrder, handler.Paths.Contains("/order"));
            Assert.Equal(expectedOrder ? 1 : 0, journal.Orders.Count);
            if (expectedOrder)
            {
                Assert.Equal(0.12m, handler.OrderVolume);
                var saved = Assert.Single(new AutomaticMt5OrderJournal(environment, NullLogger<AutomaticMt5OrderJournal>.Instance).Orders);
                Assert.Equal(post.Key, saved.Source.Key);
                Assert.Equal(42L, saved.Ticket);
                Assert.Equal("accepted", saved.Status);
            }
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    private sealed class TestClientFactory(HttpClient client) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => client;
    }

    private sealed class BridgeHandler(string status) : HttpMessageHandler
    {
        public List<string> Paths { get; } = [];
        public decimal? OrderVolume { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var path = request.RequestUri!.AbsolutePath;
            Paths.Add(path);
            string body;
            if (path == "/tick/XAUUSD")
                body = JsonSerializer.Serialize(new { time = DateTimeOffset.UtcNow.ToUnixTimeSeconds(), bid = 2000, ask = 2001 });
            else if (path == "/signal-calculator")
                body = JsonSerializer.Serialize(new { risk_percent = 0.75m, results = new[] { new { signal_id = "1:2", status, volume_lots = 0.12m } } });
            else if (path == "/order")
            {
                using var document = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(cancellationToken));
                OrderVolume = document.RootElement.GetProperty("volume").GetDecimal();
                body = "{\"status\":\"ok\",\"ticket\":42}";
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
