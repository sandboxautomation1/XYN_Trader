using XYN_Trader.Web;

namespace XYN_Trader.Tests;

public sealed class SignalArticlePresentationTests
{
    [Fact]
    public void ReadsPublicationWithoutColons()
    {
        var card = SignalArticlePresentation.Parse("BUY\nEnter 3653 - 3651\nStop Lose 3641\nTP1 3658\nTP2 3663\nTP3 3668\nTP4 3688\n09:35");
        Assert.Equal("BUY", card.Side);
        Assert.Equal(3653m, card.Entry);
        Assert.Equal(3651m, card.EntryEnd);
        Assert.Equal(3641m, card.StopLoss);
        Assert.Equal(4, card.Targets.Count);
    }

    [Fact]
    public void FormatsBuyLevelsAndTimeline()
    {
        var card = SignalArticlePresentation.Parse("XAUUSD BUY\nEntry: 3640 - 3638\nSL: 3628\nTP1: 3645\nTP2: 3650\nTP3: 3660\nTP4: 3680");
        Assert.Equal("BUY", card.Side);
        Assert.Equal("XAUUSD", card.Symbol);
        Assert.Equal(3640m, card.Entry);
        Assert.Equal(3638m, card.EntryEnd);
        Assert.Equal(4, card.Targets.Count);
        Assert.Equal(6, card.Timeline().Count);
        Assert.Contains("TP4: 3680", card.CopyLevels());
    }

    [Fact]
    public void FormatsSellLevelsWithEscapedMarkup()
    {
        var card = SignalArticlePresentation.Parse(@"\*XAUUSD SELL\*
\*Entry:\* 3667+ 3670
\*SL:\* 3680
\*TP1:\* 3664
\*TP2:\* 3661");
        Assert.Equal("SELL", card.Side);
        Assert.Equal(3670m, card.EntryEnd);
        Assert.Equal(4, card.Timeline().Count);
        Assert.Equal(98, card.Timeline()[^1].Position, 5);
    }

    [Fact]
    public void MissingLevelsDoNotCreateTimeline()
    {
        var card = SignalArticlePresentation.Parse("Gold market update");
        Assert.Empty(card.Timeline());
        Assert.Empty(card.Targets);
    }
}
