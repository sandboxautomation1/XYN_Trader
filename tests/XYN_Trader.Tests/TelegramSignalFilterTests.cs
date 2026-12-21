using XYN_Trader.Services;

namespace XYN_Trader.Tests;

public sealed class TelegramSignalFilterTests
{
    [Theory]
    [InlineData("3659+ 3663")]
    [InlineData("3659 - 3663")]
    [InlineData("3659 3663")]
    public void DisplaysGoldSignalWithEntryRange(string entry)
    {
        string text = $"*🟥 XAUUSD - SELL*\n*Entry:* {entry}\n*SL:* 3675\n*TP1:* 3654\n*TP OPEN*\nXAUUSD SELL";
        Assert.True(TelegramChannelFeedService.IsSignalPost(text));
    }

    [Fact]
    public void RejectsUnrelatedPosts()
    {
        Assert.False(TelegramChannelFeedService.IsSignalPost("XAUUSD market update"));
    }
}
