# GoldDan trade card extraction

`SignalPage.GetArticlesText()` now reads the structured fields from each
`.gd-trade` article instead of relying on the concatenated visible `article.Text`.

For the supplied sample card, the extracted text is equivalent to:

```text
BUY
Enter 3640 - 3638
Stop Lose 3628
TP1 3645
TP2 3650
TP3 3660
TP4 3680
13:54
XAUUSD
```

This text is intended as input to the existing `GoldDanPublicationFilter.TryFormat`
and `SignalArticlePresentation.Parse` pipeline. The UI markup
`<article class="signal-publication-card signal-buy">...` is rendered by the
application's presentation component; that component was not included in the
uploaded archive, so this change prepares the scraped data for it rather than
replacing the UI component itself.
