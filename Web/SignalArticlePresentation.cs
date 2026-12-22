using System.Globalization;
using System.Text.RegularExpressions;
using XYN_Trader.Services;

namespace XYN_Trader.Web;

public sealed record SignalCardTarget(int Number, decimal Price);

public sealed record SignalCardData(
    string? Side, string? Symbol, decimal? Entry, decimal? EntryEnd, decimal? StopLoss,
    IReadOnlyList<SignalCardTarget> Targets)
{
    public static string Price(decimal value) => value.ToString("0.#####", CultureInfo.InvariantCulture);

    public string CopyLevels()
    {
        var lines = new List<string>();
        if (Symbol is not null || Side is not null) lines.Add($"{Symbol} {Side}".Trim());
        if (Entry is { } entry) lines.Add($"Entry: {Price(entry)}{(EntryEnd is { } end ? " - " + Price(end) : "")}");
        if (StopLoss is { } stop) lines.Add($"SL: {Price(stop)}");
        lines.AddRange(Targets.Select(target => $"TP{target.Number}: {Price(target.Price)}"));
        return string.Join("\n", lines);
    }

    public IReadOnlyList<(string Label, decimal Price, double Position)> Timeline()
    {
        if (Entry is not { } entry || StopLoss is not { } stop || Targets.Count == 0) return [];
        var last = Targets[^1].Price;
        if (last == stop) return [];
        var levels = new List<(string Label, decimal Price)> { ("SL", stop), ("ВХОД", entry) };
        levels.AddRange(Targets.Select(target => ($"TP{target.Number}", target.Price)));
        var positions = levels.Select(level => (double)((level.Price - stop) / (last - stop)) * 96 + 2).ToArray();
        if (positions.Any(position => position < 2 || position > 98) ||
            positions.Zip(positions.Skip(1), (a, b) => b <= a).Any(invalid => invalid))
            return [];
        var gap = Math.Min(8, 92.0 / (positions.Length - 1));
        for (var i = 1; i < positions.Length; i++) positions[i] = Math.Max(positions[i], positions[i - 1] + gap);
        positions[^1] = 98;
        for (var i = positions.Length - 2; i >= 0; i--) positions[i] = Math.Min(positions[i], positions[i + 1] - gap);
        return levels.Select((level, index) => (level.Label, level.Price, positions[index])).ToArray();
    }
}

public static class SignalArticlePresentation
{
    private static Regex Pattern(string expression) => new(expression,
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled, TimeSpan.FromMilliseconds(100));
    private static readonly Regex Side = Pattern(@"\b(BUY|SELL)\b");
    private static readonly Regex Symbol = Pattern(@"\bXAUUSD\b");
    private static readonly Regex Entry = Pattern(@"\b(?:Entry|Enter)\b(?:[ \t]+(?:zone|price))?(?:\s*:\s*|[ \t]+)[*_]*\s*(?<first>\d+(?:[.,]\d+)?)(?:[ \t]*[-–—+/][ \t]*(?<last>\d+(?:[.,]\d+)?))?");
    private static readonly Regex Stop = Pattern(@"\b(?:SL|Stop\s*(?:Loss|Lose))\b(?:\s*:\s*|[ \t]+)[*_]*\s*(?<price>\d+(?:[.,]\d+)?)");
    private static readonly Regex Target = Pattern(@"\bTP\s*(?<number>[1-9]\d*)(?:\s*:\s*|[ \t]+)[*_]*\s*(?<price>\d+(?:[.,]\d+)?)");

    public static SignalCardData Parse(string text)
    {
        text = TelegramSignalText.Normalize(text);
        var sides = Side.Matches(text).Select(match => match.Value.ToUpperInvariant()).Distinct().ToArray();
        var entry = Entry.Match(text);
        var targets = new SortedDictionary<int, decimal>();
        foreach (Match match in Target.Matches(text))
            if (int.TryParse(match.Groups["number"].Value, out var number) && ReadPrice(match, "price") is { } price)
                targets.TryAdd(number, price);
        return new(sides.Length == 1 ? sides[0] : null, Symbol.IsMatch(text) ? "XAUUSD" : null,
            ReadPrice(entry, "first"), ReadPrice(entry, "last"), ReadPrice(Stop.Match(text), "price"),
            targets.Select(pair => new SignalCardTarget(pair.Key, pair.Value)).ToArray());
    }

    private static decimal? ReadPrice(Match match, string group) =>
        decimal.TryParse(match.Groups[group].Value.Replace(',', '.'), NumberStyles.AllowDecimalPoint,
            CultureInfo.InvariantCulture, out var price) && price > 0 ? price : null;
}
