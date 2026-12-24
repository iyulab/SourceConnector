using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace SourceConnector.OData;

/// <summary>An entry of a delta that says a row left. OData 4.0 and 4.01 write it differently, and some services mix the two.</summary>
internal static partial class ODataRemoved
{
    public static bool Is(JsonElement row) => ODataPage.Control(row, "removed") is not null || IsDeletedEntity(row);

    /// <summary>
    /// The key of the row that left, or null when it is not to be known. 4.01 gives the key itself, or the row's id when it leaves the key out. In
    /// 4.0 there is only the id, in a property named <c>id</c>, which is then not a column of the row.
    /// </summary>
    public static SourceKey? KeyOf(JsonElement row, ODataSet set)
    {
        if (IsDeletedEntity(row))
        {
            return row.TryGetProperty("id", out var url) ? KeyIn(url, set) : null;
        }

        var given = set.Key.Select(column => row.TryGetProperty(column, out var value) ? SourceRow.TextOf(value) : null).ToList();
        return given.All(part => part is not null) ? new SourceKey(given!)
            : ODataPage.Control(row, "id") is { } id ? KeyIn(id, set)
            : null;
    }

    private static bool IsDeletedEntity(JsonElement row) =>
        ODataPage.Control(row, "context") is { ValueKind: JsonValueKind.String } context && context.GetString()!.EndsWith("/$deletedEntity", StringComparison.Ordinal);

    /// <summary>
    /// The key in a row's id, as in <c>Orders('k1')</c>, <c>Orders(Id='k1')</c> or <c>Lines(Order='k1',No=2)</c>. The standard says the id is a URL,
    /// but Dataverse writes the key alone: that is read where the key's type tells it from a URL.
    /// </summary>
    private static SourceKey? KeyIn(JsonElement id, ODataSet set)
    {
        if (id.ValueKind != JsonValueKind.String)
        {
            return null;
        }

        var text = id.GetString()!;
        if (set.Key.Count == 1 && (set.Columns[set.Key[0]].Kind switch
        {
            SourceType.Uuid => Guid.TryParseExact(text, "D", out _),
            SourceType.WholeNumber => long.TryParse(text, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out _),
            _ => false,
        }))
        {
            return new SourceKey(text);
        }

        var match = Regex.Match(Uri.UnescapeDataString(text), $@"(?:\A|/){Regex.Escape(set.Name)}\((?<key>(?:[^'()]|'(?:[^']|'')*')+)\)\z", RegexOptions.CultureInvariant);
        if (!match.Success)
        {
            return null;
        }

        var parts = new Dictionary<string, string>(StringComparer.Ordinal);
        var inside = match.Groups["key"].Value;
        for (var at = 0; at < inside.Length;)
        {
            var part = Part().Match(inside, at);
            if (!part.Success || part.Index != at)
            {
                return null;
            }

            var column = part.Groups["name"].Success ? part.Groups["name"].Value : set.Key.Count == 1 ? set.Key[0] : null;
            var quoted = part.Groups["text"].Success;
            if (column is null || !set.Key.Contains(column) || quoted != (set.Columns[column].Type == "Edm.String")
                || !parts.TryAdd(column, quoted ? part.Groups["text"].Value.Replace("''", "'", StringComparison.Ordinal) : part.Groups["bare"].Value))
            {
                return null;
            }

            at += part.Length;
        }

        return parts.Count == set.Key.Count ? new SourceKey(set.Key.Select(column => parts[column])) : null;
    }

    [GeneratedRegex(@"\G(?:(?<name>[^=',]+)=)?(?:'(?<text>(?:[^']|'')*)'|(?<bare>[^',=]+))(?:,(?=.)|\z)", RegexOptions.CultureInvariant)]
    private static partial Regex Part();
}
