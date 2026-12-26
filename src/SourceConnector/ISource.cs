namespace SourceConnector;

/// <summary>
/// A business system as one account reads it, whatever it speaks. It only reads.
/// What it gives has the same shape whatever the source: rows with a key, columns as JSON values, and the same kinds of failure. A source may be
/// shared by reads that run at the same time.
/// </summary>
public interface ISource
{
    /// <summary>Which source this is, for as long as it is the same one. It holds no credential.</summary>
    string Identity { get; }

    /// <summary>Lets the account in, so that a refusal is known before anything is read.</summary>
    /// <exception cref="SourceFailureException">The account is refused, or the source does not answer.</exception>
    Task SignInAsync(CancellationToken cancellationToken = default);

    /// <summary>The sets the source says it has, or null when it does not list them to this account.</summary>
    Task<IReadOnlyList<string>?> ListSetsAsync(CancellationToken cancellationToken = default);

    /// <summary>The key and the columns of one set.</summary>
    /// <param name="setName">The set, by the source's own name.</param>
    /// <param name="maxAge">
    /// How long ago the source may have said it, for a caller that asks often; by default it is asked now. A set that what is known does not hold is
    /// asked for all the same.
    /// </param>
    /// <param name="cancellationToken">Ends the wait for the answer.</param>
    /// <exception cref="SourceFailureException"><see cref="SourceFailureKind.Undeclared"/> when the source has no such set.</exception>
    Task<SourceSet> DescribeAsync(string setName, TimeSpan maxAge = default, CancellationToken cancellationToken = default);

    /// <summary>
    /// The rows <paramref name="read"/> asks for, each once, a page at a time. An enumeration that ends without throwing is complete; what came
    /// before a failure says nothing about what did not come. A row that another user removes or adds meanwhile does not hide a third.
    /// </summary>
    /// <exception cref="SourceFailureException">The read did not complete.</exception>
    IAsyncEnumerable<SourcePage> ReadAsync(SourceRead read, CancellationToken cancellationToken = default);

    /// <summary>
    /// The greatest value of <paramref name="column"/> among the rows that meet <paramref name="where"/>, as the source writes it: for a column the
    /// source sets when a row changes, where the next read of what changed begins (<see cref="SourceCondition.AtLeast(string, string)"/>).
    /// </summary>
    Task<SourceNewest> ReadNewestAsync(string setName, string column, IReadOnlyList<SourceCondition>? where = null, CancellationToken cancellationToken = default);
}

/// <summary>A source that can keep a record of what changed in a set, and be read from a position in it.</summary>
public interface IFollowedSource : ISource
{
    /// <summary>
    /// What changed after <paramref name="position"/>, a <see cref="SourcePage.Next"/> this source gave for the same <paramref name="read"/>: the
    /// rows added or changed, and the keys of those that left (<see cref="SourcePage.Removed"/>), in the order they changed. The last page says
    /// where the changes go on from. A row may come again; none that changed is left out.
    /// </summary>
    /// <exception cref="SourceFailureException">
    /// <see cref="SourceFailureKind.PositionLost"/> when the source no longer reads from there: the set is then read whole again.
    /// </exception>
    IAsyncEnumerable<SourcePage> ReadAfterAsync(SourceRead read, string position, CancellationToken cancellationToken = default);
}
