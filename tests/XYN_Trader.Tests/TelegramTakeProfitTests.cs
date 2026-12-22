using XYN_Trader.Services;

namespace XYN_Trader.Tests;

public sealed class TelegramTakeProfitTests
{
    [Theory]
    [InlineData("SELL SL: 3615 TP1: 3597 TP2: 3594 TP3: 3590 TP4: 3587 TP5: 3684 TP6: 3670 TP7: 3550",
        new int[] { 1, 2, 3, 4, 7 })]
    [InlineData("BUY SL: 90 TP1: 105 TP2: 104 TP3: 105 TP4: 110",
        new int[] { 1, 4 })]
    public void SkipsTargetsThatDoNotFollowTheLastAcceptedTarget(string text, int[] expectedIndices)
    {
        Assert.True(TelegramMt5AutoTrader.TryReadTargets(text, out _, out _, out var targets, out var reason), reason);
        Assert.Equal(expectedIndices, targets.Select(target => target.Index));
    }

    [Fact]
    public void StillRejectsConflictingPricesForTheSameTarget()
    {
        Assert.False(TelegramMt5AutoTrader.TryReadTargets(
            "SELL SL: 110 TP1: 95 TP1: 94", out _, out _, out _, out _));
    }
}
