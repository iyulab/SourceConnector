using System.Globalization;
using System.Text.RegularExpressions;

namespace SourceConnector.OData.Tests;

/// <summary>
/// Evaluates the part of <c>$filter</c> the fake understands: <c>and</c>, <c>or</c>, parentheses, <c>eq</c>, <c>ne</c>, <c>gt</c>, <c>ge</c>,
/// <c>lt</c>, <c>le</c> and <c>contains(tolower(…),…)</c>, with the precedence OData gives them. Anything else fails the test that wrote it.
/// </summary>
internal sealed partial class FakeFilter
{
    /// <summary>Nothing before anything, text to the letter, and everything else in its own order.</summary>
    public static readonly IComparer<object?> Order = Comparer<object?>.Create((a, b) =>
        a is string x && b is string y ? string.CompareOrdinal(x, y) : Comparer<object?>.Default.Compare(a, b));

    private readonly FakeSet set;
    private readonly bool loose;
    private readonly Queue<string> tokens;
    private readonly Func<Dictionary<string, object?>, bool> meets;

    public FakeFilter(FakeSet set, string filter, bool loose)
    {
        (this.set, this.loose) = (set, loose);
        tokens = new Queue<string>(Token().Matches(filter).Select(m => m.Value));
        meets = Or();
        if (tokens.Count > 0)
        {
            throw new InvalidOperationException($"The fake does not understand '{filter}'.");
        }
    }

    public bool Meets(Dictionary<string, object?> row) => meets(row);

    private Func<Dictionary<string, object?>, bool> Or()
    {
        var left = And();
        while (tokens.TryPeek(out var next) && next == "or")
        {
            tokens.Dequeue();
            var (first, second) = (left, And());
            left = row => first(row) || second(row);
        }

        return left;
    }

    private Func<Dictionary<string, object?>, bool> And()
    {
        var left = One();
        while (tokens.TryPeek(out var next) && next == "and")
        {
            tokens.Dequeue();
            var (first, second) = (left, One());
            left = row => first(row) && second(row);
        }

        return left;
    }

    private Func<Dictionary<string, object?>, bool> One()
    {
        var token = tokens.Dequeue();
        if (token == "(")
        {
            var inside = Or();
            Expect(")");
            return inside;
        }

        if (token == "contains")
        {
            Array.ForEach(["(", "tolower", "("], Expect);
            var searched = tokens.Dequeue();
            Array.ForEach([")", ","], Expect);
            var words = (string)Value("Edm.String", tokens.Dequeue())!;
            Expect(")");
            return row => row[searched] is string text && text.ToLowerInvariant().Contains(words, StringComparison.Ordinal);
        }

        var comparison = tokens.Dequeue();
        var value = Value(set.Columns[token], tokens.Dequeue());
        return comparison switch
        {
            "eq" => row => Compare(row[token], value) == 0,
            "ne" => row => Compare(row[token], value) != 0,
            "gt" => row => row[token] is not null && Compare(row[token], value) > 0,
            "ge" => row => row[token] is not null && Compare(row[token], value) >= 0,
            "lt" => row => row[token] is not null && Compare(row[token], value) < 0,
            "le" => row => row[token] is not null && Compare(row[token], value) <= 0,
            _ => throw new InvalidOperationException($"The fake does not know '{comparison}'."),
        };
    }

    private void Expect(string token)
    {
        if (tokens.Dequeue() != token)
        {
            throw new InvalidOperationException($"The fake expected '{token}'.");
        }
    }

    private int Compare(object? a, object? b) =>
        a is null || b is null ? Order.Compare(a, b)
        : a is string x && b is string y ? loose ? string.Compare(x, y, StringComparison.OrdinalIgnoreCase) : string.CompareOrdinal(x, y)
        : a is DateTimeOffset or int or long ? Order.Compare(a, b)
        : throw new InvalidOperationException("The fake does not compare these.");

    private static object? Value(string type, string literal) => literal == "null" ? null : type switch
    {
        "Edm.String" => literal[0] == '\'' ? literal[1..^1].Replace("''", "'", StringComparison.Ordinal) : throw new InvalidOperationException("Text is written in quotes."),
        "Edm.Int32" => int.Parse(literal, CultureInfo.InvariantCulture),
        "Edm.Int64" => long.Parse(literal, CultureInfo.InvariantCulture),
        "Edm.DateTimeOffset" => DateTimeOffset.Parse(literal, CultureInfo.InvariantCulture),
        "Edm.Guid" => literal,
        _ => literal[(literal.IndexOf('\'', StringComparison.Ordinal) + 1)..^1],
    };

    [GeneratedRegex(@"[\w.]*'(?:[^']|'')*'|[(),]|[^\s(),']+")]
    private static partial Regex Token();
}
