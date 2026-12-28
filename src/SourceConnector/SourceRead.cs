using System.Globalization;

namespace SourceConnector;

/// <summary>What to read of a set.</summary>
/// <param name="Set">The set, by the source's own name.</param>
/// <param name="Columns">The columns to give, by the source's own names. No other is asked for but those that key and order the rows.</param>
public sealed record SourceRead(string Set, IReadOnlyList<string> Columns)
{
    /// <summary>The columns that key a row, where they are not the set's own key. A row that holds nothing in one of them is not given.</summary>
    public IReadOnlyList<string>? Key { get; init; }

    /// <summary>What a row has to meet to be given: every one of these. <see cref="SourceFilter.Any"/> puts alternatives into one.</summary>
    public IReadOnlyList<SourceFilter> Where { get; init; } = [];

    /// <summary>The most rows to give, the first in key order; every one when null.</summary>
    public int? Limit { get; init; }

    /// <summary>
    /// Asks the source to say where the set's changes go on from, for <see cref="IFollowedSource.ReadAfterAsync"/>. A source that keeps no record of
    /// the set's changes gives the rows all the same, and no position. A set is followed whole and by its own key, so this goes with neither
    /// <see cref="Key"/>, <see cref="Where"/> nor <see cref="Limit"/>.
    /// </summary>
    public bool Follow { get; init; }
}

/// <summary>How a condition compares.</summary>
public enum SourceComparison
{
    /// <summary>The column holds the value, compared as text and to the letter, however loosely the source itself compares.</summary>
    Equal,

    /// <summary>The column holds the value or a greater one, in the source's own order.</summary>
    AtLeast,

    /// <summary>The column holds the value or a smaller one, in the source's own order.</summary>
    AtMost,

    /// <summary>The column holds a smaller value, in the source's own order.</summary>
    Less,

    /// <summary>The value is somewhere in the text the column holds, letter case aside. Nothing in the value is a pattern.</summary>
    Contains,

    /// <summary>The column holds nothing. The condition's value is not looked at.</summary>
    Empty,
}

/// <summary>What a row has to meet: one <see cref="SourceCondition"/>, or several put together.</summary>
public abstract record SourceFilter
{
    private protected SourceFilter()
    {
    }

    /// <summary>At least one of <paramref name="filters"/> is met.</summary>
    public static SourceAny Any(params IReadOnlyList<SourceFilter> filters) => new(filters);

    /// <summary>Every one of <paramref name="filters"/> is met, which is how those of a read are taken: this is for use inside <see cref="Any"/>.</summary>
    public static SourceAll All(params IReadOnlyList<SourceFilter> filters) => new(filters);

    private protected static IReadOnlyList<SourceFilter> Several(IReadOnlyList<SourceFilter> filters)
    {
        ArgumentNullException.ThrowIfNull(filters);
        return filters.Count > 0 && filters.All(f => f is not null)
            ? [.. filters]
            : throw new ArgumentException("Filters are put together out of one or more, and none is null.", nameof(filters));
    }
}

/// <summary>Alternatives: a row meets it that meets at least one of <see cref="Filters"/>.</summary>
public sealed record SourceAny : SourceFilter
{
    internal SourceAny(IReadOnlyList<SourceFilter> filters) => Filters = Several(filters);

    /// <summary>The alternatives, one or more.</summary>
    public IReadOnlyList<SourceFilter> Filters { get; }
}

/// <summary>A row meets it that meets every one of <see cref="Filters"/>.</summary>
public sealed record SourceAll : SourceFilter
{
    internal SourceAll(IReadOnlyList<SourceFilter> filters) => Filters = Several(filters);

    /// <summary>What has to be met, one or more.</summary>
    public IReadOnlyList<SourceFilter> Filters { get; }
}

/// <summary>One thing a row has to meet. A row that holds nothing in the column meets none but <see cref="SourceComparison.Empty"/>.</summary>
/// <param name="Column">The column, by the source's own name.</param>
/// <param name="Comparison">How it is compared.</param>
/// <param name="Value">The value as text, the way the source gives it. It is written as a value of the column's type and cannot become more than that.</param>
public sealed record SourceCondition(string Column, SourceComparison Comparison, string Value) : SourceFilter
{
    /// <summary>The column holds <paramref name="value"/>.</summary>
    public static SourceCondition Equal(string column, string value) => new(column, SourceComparison.Equal, value);

    /// <summary>The column holds <paramref name="value"/> or a greater one.</summary>
    public static SourceCondition AtLeast(string column, string value) => new(column, SourceComparison.AtLeast, value);

    /// <summary>The column holds <paramref name="time"/> or a later time.</summary>
    public static SourceCondition AtLeast(string column, DateTimeOffset time) => new(column, SourceComparison.AtLeast, Utc(time));

    /// <summary>The column holds <paramref name="value"/> or a smaller one.</summary>
    public static SourceCondition AtMost(string column, string value) => new(column, SourceComparison.AtMost, value);

    /// <summary>The column holds <paramref name="time"/> or an earlier time.</summary>
    public static SourceCondition AtMost(string column, DateTimeOffset time) => new(column, SourceComparison.AtMost, Utc(time));

    /// <summary>The column holds a smaller value than <paramref name="value"/>.</summary>
    public static SourceCondition Less(string column, string value) => new(column, SourceComparison.Less, value);

    /// <summary>The column holds a time before <paramref name="time"/>: with <see cref="AtLeast(string, DateTimeOffset)"/>, a period whose end is the next one's beginning.</summary>
    public static SourceCondition Less(string column, DateTimeOffset time) => new(column, SourceComparison.Less, Utc(time));

    /// <summary>The text of the column has <paramref name="words"/> in it.</summary>
    public static SourceCondition Contains(string column, string words) => new(column, SourceComparison.Contains, words);

    /// <summary>The column holds nothing.</summary>
    public static SourceCondition Empty(string column) => new(column, SourceComparison.Empty, "");

    private static string Utc(DateTimeOffset time) => time.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss.FFFFFFF'Z'", CultureInfo.InvariantCulture);
}
