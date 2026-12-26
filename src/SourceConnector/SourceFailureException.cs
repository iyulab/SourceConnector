using System.Net;

namespace SourceConnector;

/// <summary>Why a source did not give what was asked.</summary>
public enum SourceFailureKind
{
    /// <summary>The source did not answer, or answered that it is broken. Asking again later may work.</summary>
    Down,

    /// <summary>The source refused the account, or refused it a moment ago and is not asked again yet.</summary>
    Refused,

    /// <summary>The source asked for fewer requests.</summary>
    Limited,

    /// <summary>The source answered in a way that is not understood, so nothing may be concluded from it.</summary>
    Unexpected,

    /// <summary>The source has no such set or column.</summary>
    Undeclared,

    /// <summary>A condition's value is no value of its column's type; another value may do. Nothing was read.</summary>
    ValueDoesNotFit,

    /// <summary>The column is of a type that cannot be compared or ordered that way, whatever the value: another column has to be named. Nothing was read.</summary>
    NotComparable,

    /// <summary>The source no longer reads changes from a position it gave.</summary>
    PositionLost,
}

/// <summary>A question a source did not answer. The message holds neither the source's own words, nor a value of a row, nor a credential.</summary>
public sealed class SourceFailureException(SourceFailureKind kind, string message, Exception? inner = null) : Exception(message, inner)
{
    /// <summary>Why.</summary>
    public SourceFailureKind Kind { get; } = kind;

    /// <summary>How long to leave the source alone, when that is known.</summary>
    public TimeSpan? RetryAfter { get; init; }

    /// <summary>The set or the column the failure is about, when it is about one that was asked for.</summary>
    public string? Subject { get; init; }

    /// <summary>The status a source read over HTTP answered, when it was the status that told of the failure.</summary>
    public HttpStatusCode? Status { get; init; }
}
