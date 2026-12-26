namespace SourceConnector;

/// <summary>A set as the source describes it: an entity set, a table, a model.</summary>
/// <param name="Name">The source's own name for it.</param>
/// <param name="Key">The columns that key its rows, in order; empty when the source declares none.</param>
/// <param name="Columns">Its columns by name.</param>
public sealed record SourceSet(string Name, IReadOnlyList<string> Key, IReadOnlyDictionary<string, SourceColumn> Columns);

/// <summary>One column of a set.</summary>
/// <param name="Name">The source's own name for it.</param>
/// <param name="Type">What it holds.</param>
/// <param name="DeclaredType">The source's own name for the type.</param>
public sealed record SourceColumn(string Name, SourceType Type, string DeclaredType);

/// <summary>What a column holds, as far as a reader has to tell values apart.</summary>
public enum SourceType
{
    /// <summary>Text.</summary>
    Text,

    /// <summary>One of a list of names. It is compared as a whole: no words are looked for in it.</summary>
    Choice,

    /// <summary>A UUID.</summary>
    Uuid,

    /// <summary>A whole number. Each has one spelling, so comparing text compares numbers.</summary>
    WholeNumber,

    /// <summary>A number that may have a fraction.</summary>
    Number,

    /// <summary>True or false. Neither is the greater: it is compared for being equal only.</summary>
    Boolean,

    /// <summary>A date without a time.</summary>
    Date,

    /// <summary>A time of day without a date.</summary>
    TimeOfDay,

    /// <summary>A point in time.</summary>
    Timestamp,

    /// <summary>Anything else, such as a structure, a list, binary data, a duration or a place: it can be given, but no condition compares its value and no read is ordered by it.</summary>
    Other,
}
