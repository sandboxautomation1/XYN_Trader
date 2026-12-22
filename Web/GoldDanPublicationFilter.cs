using System.Text.RegularExpressions;
using XYN_Trader.Services;

namespace XYN_Trader.Web;

public static class GoldDanPublicationFilter
{
    private static Regex Pattern(string expression) => new(expression,
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled, TimeSpan.FromMilliseconds(100));

    private static readonly Regex Direction = Pattern(@"\b(BUY|SELL)\b");
    private static readonly Regex SignalHeading = Pattern(@"^[^\p{L}\d]*(?:XAUUSD\s*[-–—:/]?\s*(?:BUY|SELL)|(?:BUY|SELL)\s*[-–—:/]?\s*XAUUSD)\b");
    private static readonly Regex StandaloneDirection = Pattern(@"^[^\p{L}\d]*(BUY|SELL)(?:\s+NOW)?[^\p{L}\d]*$");
    private static readonly Regex OpenTarget = Pattern(@"\bTP\s*OPEN\b");
    private static readonly Regex NamedTarget = Pattern(@"\bTake\s*Profit\s*([1-9]\d*)\b");
    private static readonly Regex SingleTarget = Pattern(@"\bTake\s*Profit\s*:");
    private static readonly Regex EntryAlias = Pattern(@"\b(?:Вход|Влизане|Цена\s+на\s+входа)\b");
    private static readonly Regex StopAlias = Pattern(@"\b(?:Стоп\s*лос|Стоп|Stop\s*Loss|Stop\s*Lose)\b");
    private static readonly Regex TargetAlias = Pattern(@"\b(?:Цел|Тейк\s*профит)\s*([1-9]\d*)\b");
    private static readonly Regex Separator = Pattern(@"\b(Entry|Enter|SL|TP\s*[1-9]\d*)[ \t]*[=@][ \t]*");
    private static readonly Regex DirectionEntry = Pattern(@"\b(?:BUY|SELL)[ \t]+(?:XAUUSD[ \t]+)?(?:(?:LIMIT|STOP|NOW|AT|FROM)[ \t]+)?(?<range>\d{3,5}(?:[.,]\d+)?(?:[ \t]*[-–—+/][ \t]*\d{3,5}(?:[.,]\d+)?)?)(?![\d:.,])");
    private const string CardPrice = @"\d{3,5}(?:[.,]\d+)?";
    private static readonly Regex CardEntry = Pattern(@"\b(?:ВХОД|Entry|Enter)\b\s*:?\s*(?<first>" + CardPrice +
        @")(?:\s*(?:[-–—+/]|·\s*още)\s*(?<last>" + CardPrice + @"))?");
    private static readonly Regex CardStop = Pattern(@"\b(?:СТОП|SL|Stop\s*Loss|Stop\s*Lose)\b\s*:?\s*(?<price>" + CardPrice + @")");
    private static readonly Regex CardTarget = Pattern(@"\bTP\s*(?<index>[1-9]\d*)[ \t]*[✓✔]?\s*:?\s*(?<price>" + CardPrice + @")");

    private static string? ReadSourceCard(string text)
    {
        var entry = CardEntry.Match(text);
        var stop = CardStop.Match(text);
        var targets = CardTarget.Matches(text).Cast<Match>()
            .GroupBy(match => match.Groups["index"].Value)
            .Select(group => group.First()).ToArray();
        if (!entry.Success || !stop.Success || targets.Length == 0) return null;

        var parsed = SignalArticlePresentation.Parse(text);
        var lines = new List<string>();
        if (parsed.Side is not null) lines.Add($"{parsed.Symbol ?? "XAUUSD"} {parsed.Side}");
        lines.Add($"Entry: {entry.Groups["first"].Value}" +
            (entry.Groups["last"].Success ? $" - {entry.Groups["last"].Value}" : ""));
        lines.Add($"SL: {stop.Groups["price"].Value}");
        lines.AddRange(targets.Select(match => $"TP{match.Groups["index"].Value}: {match.Groups["price"].Value}"));
        return string.Join("\n", lines);
    }

    public static bool TryFormat(string original, out string formatted)
    {
        var text = TelegramSignalText.Normalize(original).Replace("*", "").Replace("_", "");
        text = ReadSourceCard(text) ?? text;
        text = NamedTarget.Replace(text, "TP$1");
        text = SingleTarget.Replace(text, "TP1:");
        text = EntryAlias.Replace(text, "Entry");
        text = StopAlias.Replace(text, "SL");
        text = TargetAlias.Replace(text, "TP$1");
        text = Separator.Replace(text, "$1: ");
        var data = SignalArticlePresentation.Parse(text);
        if (data.Entry is null && DirectionEntry.Match(text) is { Success: true } directionEntry)
            data = SignalArticlePresentation.Parse(text + "\nEntry: " + directionEntry.Groups["range"].Value);
        var headerSides = text.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries)
            .Where(line => SignalHeading.IsMatch(line) || StandaloneDirection.IsMatch(line))
            .SelectMany(line => Direction.Matches(line).Select(match => match.Value.ToUpperInvariant()))
            .Distinct(StringComparer.Ordinal).ToArray();
        var side = headerSides.Length == 1 ? headerSides[0] : headerSides.Length == 0 ? data.Side : null;

        if (data.Entry is null && data.StopLoss is null && data.Targets.Count == 0)
        {
            formatted = original;
            return false;
        }

        var lines = new List<string>();
        if (data.Symbol is not null || side is not null)
            lines.Add($"{data.Symbol ?? "XAUUSD"} {side}".Trim());
        if (data.Entry is { } entry)
            lines.Add($"Entry: {SignalCardData.Price(entry)}{(data.EntryEnd is { } end ? " - " + SignalCardData.Price(end) : "")}");
        if (data.StopLoss is { } stop) lines.Add($"SL: {SignalCardData.Price(stop)}");
        lines.AddRange(data.Targets.Select(target => $"TP{target.Number}: {SignalCardData.Price(target.Price)}"));
        if (OpenTarget.IsMatch(text)) lines.Add("TP OPEN");
        formatted = string.Join("\n", lines);
        return true;
    }

    public static string Format(string text)
    {
        TryFormat(text, out var formatted);
        return formatted;
    }
}
