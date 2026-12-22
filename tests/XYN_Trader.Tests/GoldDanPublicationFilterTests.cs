using XYN_Trader.Web;

namespace XYN_Trader.Tests;

public sealed class GoldDanPublicationFilterTests
{
    [Fact]
    public void ReadsGoldDanRenderedCardText()
    {
        var text = """
            ▼
            SELL
            XAUUSD
            В движение · TP1 ✓
            +100
            пипса досега
            SL
            ВХОД
            TP1
            TP2
            TP3
            TP4
            ВХОД
            3617 · още 3619
            СТОП
            3629
            TP1 ✓
            3612
            TP2
            3607
            TP3
            3602
            TP4
            3582
            Развитие · 2
            Копирай нивата
            04:20
            """;
        Assert.True(GoldDanPublicationFilter.TryFormat(text, out var formatted));
        Assert.Equal("XAUUSD SELL\nEntry: 3617 - 3619\nSL: 3629\nTP1: 3612\nTP2: 3607\nTP3: 3602\nTP4: 3582", formatted);
    }

    [Fact]
    public void RemovesCommentaryAndKeepsSignalLevels()
    {
        var text = """
            🟢 XAUUSD BUY
            Gold is recovering. Avoid a SELL until the market changes.
            Entry zone: 3653 - 3651
            Stop Lose 3641
            Take Profit 1: 3658
            TP2 3663
            TP3: 3668
            TP OPEN
            Subscribe for more signals.
            """;
        var formatted = GoldDanPublicationFilter.Format(text);
        Assert.Equal("XAUUSD BUY\nEntry: 3653 - 3651\nSL: 3641\nTP1: 3658\nTP2: 3663\nTP3: 3668\nTP OPEN", formatted);
        Assert.DoesNotContain("Subscribe", formatted);
    }

    [Fact]
    public void PreservesOriginalWhenLevelsCannotBeRecognized()
    {
        const string original = "Gold market news and analysis.";
        Assert.False(GoldDanPublicationFilter.TryFormat(original, out var formatted));
        Assert.Equal(original, formatted);
    }

    [Fact]
    public void RecognizesBulgarianLabelsAndSeparators()
    {
        Assert.True(GoldDanPublicationFilter.TryFormat(
            "XAUUSD SELL\nВход = 3667 - 3670\nСтоп лос: 3680\nЦел 1: 3664\nЦел 2: 3661\nКоментар за пазара.", out var formatted));
        Assert.Equal("XAUUSD SELL\nEntry: 3667 - 3670\nSL: 3680\nTP1: 3664\nTP2: 3661", formatted);
    }

    [Fact]
    public void RecognizesEntryInDirectionHeading()
    {
        Assert.True(GoldDanPublicationFilter.TryFormat(
            "XAUUSD SELL 3667 - 3670\nSL 3680\nTP1 3664\nMarket commentary.", out var formatted));
        Assert.Equal("XAUUSD SELL\nEntry: 3667 - 3670\nSL: 3680\nTP1: 3664", formatted);
    }
}
