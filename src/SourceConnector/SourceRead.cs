using System.Globalization;

namespace SourceConnector;

/// <summary>What to read of a set.</summary>
/// <param name="Set">The set, by the source's own name.</param>
/// <param name="Columns">The columns to give, by the source's own names. No other is asked for but those that key and order the rows.</param>
public sealed record SourceRead(string Set, IReadOnlyList<string> Columns)
{
    /// <summary>The columns that key a row, where they are not the set's own key. A row that holds nothing in one of them is not given.</summary>
    public IReadOnlyList<string>? Key { get; init; }

    /// <summary>What every row given has to meet.</summary>
    public IReadOnlyList<SourceCondition> Where { get; init; } = [];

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

    /// <summary>The value is somewhere in the text the column holds, letter case aside. Nothing in the value is a pattern.</summary>
    Contains,

    /// <summary>The column holds nothing. The condition's value is not looked at.</summary>
    Empty,
}

/// <summary>One thing a row has to meet. A row that holds nothing in the column meets none but <see cref="SourceComparison.Empty"/>.</summary>
/// <param name="Column">The column, by the source's own name.</param>
/// <param name="Comparison">How it is compared.</param>
/// <param name="Value">The value as text, the way the source gives it. It is written as a value of the column's type and cannot become more than that.</param>
public sealed record SourceCondition(string Column, SourceComparison Comparison, string Value)
{
    /// <summary>The column holds <paramref name="value"/>.</summary>
    public static SourceCondition Equal(string column, string value) => new(column, SourceComparison.Equal, value);

    /// <summary>The column holds <paramref name="value"/> or a greater one.</summary>
    public static SourceCondition AtLeast(string column, string value) => new(column, SourceComparison.AtLeast, value);

    /// <summary>The column holds <paramref name="time"/> or a later time.</summary>
    public static SourceCondition AtLeast(string column, DateTimeOffset time) =>
        new(column, SourceComparison.AtLeast, time.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss.FFFFFFF'Z'", CultureInfo.InvariantCulture));

    /// <summary>The text of the column has <paramref name="words"/> in it.</summary>
    public static SourceCondition Contains(string column, string words) => new(column, SourceComparison.Contains, words);

    /// <summary>The column holds nothing.</summary>
    public static SourceCondition Empty(string column) => new(column, SourceComparison.Empty, "");
}
