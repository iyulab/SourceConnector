using System.Text.Json;

namespace SourceConnector;

/// <summary>One row as the source gave it.</summary>
/// <param name="Key">What the key columns hold.</param>
/// <param name="Values">The columns that were asked for, by name; <see cref="JsonValueKind.Null"/> for one that holds nothing.</param>
public sealed record SourceRow(SourceKey Key, IReadOnlyDictionary<string, JsonElement> Values)
{
    /// <summary>What <paramref name="column"/> holds as text, or null when it holds nothing.</summary>
    public string? Text(string column) => TextOf(Values[column]);

    /// <summary>A value as text, the way the source wrote it, or null when it is none.</summary>
    public static string? TextOf(JsonElement value) => value.ValueKind switch
    {
        JsonValueKind.Null or JsonValueKind.Undefined => null,
        JsonValueKind.String => value.GetString(),
        _ => value.GetRawText(),
    };
}

/// <summary>Rows that came in one answer.</summary>
/// <param name="Rows">The rows.</param>
/// <param name="AskedAt">When they were asked for, by this machine's clock: they are at least as new as that.</param>
public sealed record SourcePage(IReadOnlyList<SourceRow> Rows, DateTimeOffset AskedAt)
{
    /// <summary>When the source says it answered, by its own clock, which is the one its change stamps are written by; null when it does not say.</summary>
    public DateTimeOffset? AnsweredAt { get; init; }

    /// <summary>In a read of changes, the keys of the rows the source says left the set. A key that comes again in a later page is back.</summary>
    public IReadOnlyList<SourceKey> Removed { get; init; } = [];

    /// <summary>On the last page of a read that follows the set: the position its changes go on from. Null when the source keeps no record of them.</summary>
    public string? Next { get; init; }

    /// <summary>In a read of changes, by the source's clock: every change made before this time is in the read. Null when the source does not say.</summary>
    public DateTimeOffset? CaughtUpTo { get; init; }

    /// <summary>How many requests the page took.</summary>
    public int Requests { get; init; } = 1;
}

/// <summary>The greatest value of a column as the source writes it, null when no row holds one, and when the source said so, by its own clock.</summary>
public sealed record SourceNewest(string? Value, DateTimeOffset? AnsweredAt);
