using System.Globalization;
using System.Net;
using System.Runtime.CompilerServices;
using System.Text.Json;
using SourceConnector.Http;

namespace SourceConnector.OData;

/// <summary>
/// An OData 4 service. Pages go on from the last row seen rather than from a number of rows to skip, so a row that leaves while a set is read does
/// not push another one out of sight. Where the service offers change tracking (<c>Prefer: odata.track-changes</c>), a set can be followed.
/// </summary>
public sealed class ODataSource : IFollowedSource
{
    /// <summary>The least time between two readings of the metadata for a name it does not hold: the service may have gained it since.</summary>
    private static readonly TimeSpan ModelBelievedFor = TimeSpan.FromMinutes(1);

    private readonly ODataService service;
    private readonly int pageSize;
    private readonly TimeProvider time;
    private readonly Lock gate = new();
    private (ODataModel Model, DateTimeOffset ReadAt)? known;

    /// <summary>A service read with an account.</summary>
    /// <param name="http">The caller's client, shared as it likes. <see cref="SourceHttp.CreateClient"/> makes one that sends a credential nowhere else.</param>
    /// <param name="serviceRoot">The service root, where <c>$metadata</c> is.</param>
    /// <param name="account">The account to read with; null when the service asks for none.</param>
    /// <param name="pageSize">The rows asked for at a time. A service that allows fewer answers <c>400</c>: ask for no more than it allows.</param>
    /// <param name="time">The clock; the system's when omitted.</param>
    public ODataSource(HttpClient http, Uri serviceRoot, HttpAccount? account = null, int pageSize = 500, TimeProvider? time = null)
    {
        ArgumentNullException.ThrowIfNull(http);
        ArgumentNullException.ThrowIfNull(serviceRoot);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(pageSize);
        if (serviceRoot is not { IsAbsoluteUri: true, UserInfo: "", Query: "", Fragment: "" })
        {
            throw new ArgumentException("A service root is an absolute address without a credential, a query or a fragment.", nameof(serviceRoot));
        }

        this.time = time ?? TimeProvider.System;
        this.pageSize = pageSize;
        service = new ODataService(http, serviceRoot, account, this.time);
    }

    /// <summary>The service root.</summary>
    public string Identity => service.Root.AbsoluteUri;

    /// <inheritdoc />
    public Task SignInAsync(CancellationToken cancellationToken = default) => service.SignInAsync(cancellationToken);

    /// <inheritdoc />
    public async Task<IReadOnlyList<string>?> ListSetsAsync(CancellationToken cancellationToken = default) =>
        (await ReadModelAsync(cancellationToken).ConfigureAwait(false)).Sets;

    /// <inheritdoc />
    public async Task<SourceSet> DescribeAsync(string setName, TimeSpan maxAge = default, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(setName);
        (ODataModel Model, DateTimeOffset ReadAt)? believed;
        lock (gate)
        {
            believed = known;
        }

        var found = (believed is { } b && time.GetUtcNow() - b.ReadAt < maxAge ? b.Model.Set(setName) : null)
            ?? (await ReadModelAsync(cancellationToken).ConfigureAwait(false)).Set(setName)
            ?? throw NoSet(setName);
        return new SourceSet(found.Name, found.Key, found.Columns.ToDictionary(c => c.Key, c => new SourceColumn(c.Key, c.Value.Kind, c.Value.Type), StringComparer.Ordinal));
    }

    /// <inheritdoc />
    public async IAsyncEnumerable<SourcePage> ReadAsync(SourceRead read, [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        var asked = await AskAsync(read, cancellationToken).ConfigureAwait(false);
        if (read.Limit == 0)
        {
            yield break;
        }

        var requests = 1;
        if (read.Follow)
        {
            // one row at a time, so that a service that does not track the set tells so cheaply; only $select may go with the preference
            var (page, links, applied) = await ReadLinkedAsync(asked, $"{Uri.EscapeDataString(read.Set)}?$select={Select(asked.Key.Concat(read.Columns))}", 1, begin: true, cancellationToken).ConfigureAwait(false);
            if (applied)
            {
                var seen = new HashSet<SourceKey>();
                while (true)
                {
                    if (page.Removed.Count > 0 || !page.Rows.All(row => seen.Add(row.Key)))
                    {
                        throw Repeated(read.Set);
                    }

                    if (links.Delta is { } delta)
                    {
                        yield return page with { Next = delta };
                        yield break;
                    }

                    yield return page;
                    (page, links, _) = await ReadLinkedAsync(asked, links.Next!, pageSize, begin: false, cancellationToken).ConfigureAwait(false);
                }
            }

            requests = 2;
        }

        await foreach (var page in ReadByKeyAsync(asked, cancellationToken).ConfigureAwait(false))
        {
            yield return page with { Requests = requests };
            requests = 1;
        }
    }

    /// <inheritdoc />
    public async IAsyncEnumerable<SourcePage> ReadAfterAsync(SourceRead read, string position, [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(position);
        var asked = await AskAsync(read, cancellationToken).ConfigureAwait(false);
        RequireWhole(read);
        for (var link = position; ;)
        {
            var (page, links, _) = await ReadLinkedAsync(asked, link, pageSize, begin: false, cancellationToken, after: true).ConfigureAwait(false);
            if (links.Delta is { } delta)
            {
                yield return page with { Next = delta };
                yield break;
            }

            yield return page;
            link = links.Next!;
        }
    }

    /// <inheritdoc />
    public async Task<SourceNewest> ReadNewestAsync(string setName, string column, IReadOnlyList<SourceFilter>? where = null, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(column);
        var asked = await AskAsync(new SourceRead(setName, [column]) { Where = where ?? [] }, cancellationToken).ConfigureAwait(false);
        RequireOrdered(asked.Set, column);
        var filter = string.Join(" and ", asked.Conditions.Append($"{column} ne null"));
        var (rows, answeredAt) = await ReadRowsAsync(setName, Query([column], filter, $"{column} desc", 1), cancellationToken).ConfigureAwait(false);
        return new SourceNewest(rows.Rows.Count == 0 ? null : SourceRow.TextOf(Value(rows.Rows[0], setName, column)), answeredAt);
    }

    /// <summary>A read whose names the service has and whose values are written as it compares them.</summary>
    private sealed record Asked(SourceRead Read, ODataSet Set, IReadOnlyList<string> Key, IReadOnlyList<string> Conditions);

    private async Task<Asked> AskAsync(SourceRead read, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(read);
        if (read.Limit is { } limit)
        {
            ArgumentOutOfRangeException.ThrowIfNegative(limit);
        }

        if (read.Follow)
        {
            RequireWhole(read);
        }

        var set = await SetAsync(read.Set, [.. read.Columns, .. read.Key ?? [], .. read.Where.SelectMany(Conditions).Select(w => w.Column)], cancellationToken).ConfigureAwait(false);
        var key = read.Key is { Count: > 0 } named ? named : set.Key;
        if (key.Count == 0)
        {
            throw new SourceFailureException(SourceFailureKind.Undeclared, $"The source declares no key for '{read.Set}', so its rows cannot be told apart.") { Subject = read.Set };
        }

        foreach (var column in key)
        {
            RequireComparable(set, column);
        }

        return new Asked(read, set, key, [.. read.Where.Select(w => Written(set, w))]);
    }

    private static void RequireComparable(ODataSet set, string column)
    {
        if (set.Columns.TryGetValue(column, out var found) && found.Kind == SourceType.Other)
        {
            throw new SourceFailureException(SourceFailureKind.NotComparable, $"The column '{column}' of '{set.Name}' is of the type '{found.Type}', which is neither compared nor ordered by.") { Subject = column };
        }
    }

    private static void RequireOrdered(ODataSet set, string column)
    {
        RequireComparable(set, column);
        if (set.Columns[column].Kind == SourceType.Boolean)
        {
            throw new SourceFailureException(SourceFailureKind.NotComparable, $"The column '{column}' of '{set.Name}' is true or false, and neither is the greater.") { Subject = column };
        }
    }

    private static void RequireWhole(SourceRead read)
    {
        if (read is not { Key: null, Where.Count: 0, Limit: null })
        {
            throw new ArgumentException("A set is followed whole and by its own key: such a read has no key, condition or limit of its own.", nameof(read));
        }
    }

    private static IEnumerable<SourceCondition> Conditions(SourceFilter filter) => filter switch
    {
        SourceAny any => any.Filters.SelectMany(Conditions),
        SourceAll all => all.Filters.SelectMany(Conditions),
        _ => [(SourceCondition)filter],
    };

    private static string Written(ODataSet set, SourceFilter filter) => filter switch
    {
        SourceAny any => $"({string.Join(" or ", any.Filters.Select(f => Written(set, f)))})",
        SourceAll all => $"({string.Join(" and ", all.Filters.Select(f => Written(set, f)))})",
        _ => Condition(set, (SourceCondition)filter),
    };

    private static string Condition(ODataSet set, SourceCondition condition)
    {
        var column = set.Columns[condition.Column];
        if (condition.Comparison == SourceComparison.Empty)
        {
            return $"{column.Name} eq null";
        }

        if (condition.Comparison == SourceComparison.Contains)
        {
            return column.Type == "Edm.String"
                ? $"contains(tolower({column.Name}),{column.Literal(condition.Value.ToLowerInvariant())})"
                : throw new SourceFailureException(SourceFailureKind.NotComparable, $"The column '{column.Name}' of '{set.Name}' does not hold text, and words are looked for in text only.") { Subject = column.Name };
        }

        if (condition.Comparison != SourceComparison.Equal)
        {
            RequireOrdered(set, column.Name);
        }

        RequireComparable(set, column.Name);
        var literal = column.Literal(condition.Value)
            ?? throw new SourceFailureException(SourceFailureKind.ValueDoesNotFit, $"The column '{column.Name}' of '{set.Name}' is of the type '{column.Type}', and the value it is to be compared with is not.") { Subject = column.Name };
        var compares = condition.Comparison switch
        {
            SourceComparison.Equal => "eq",
            SourceComparison.AtLeast => "ge",
            SourceComparison.AtMost => "le",
            SourceComparison.Less => "lt",
            _ => throw new ArgumentOutOfRangeException(nameof(condition), condition.Comparison, "There is no such comparison."),
        };
        return $"{column.Name} {compares} {literal}";
    }

    /// <summary>
    /// The rows in key order. Rows that share a key the caller named are told apart by the set's own, so a page that ends between two of them does
    /// not lose the second.
    /// </summary>
    private async IAsyncEnumerable<SourcePage> ReadByKeyAsync(Asked asked, [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        var (read, set) = (asked.Read, asked.Set);
        string[] order = [.. asked.Key.Concat(set.Key).Distinct(StringComparer.Ordinal)];
        string[] columns = [.. order.Concat(read.Columns).Concat(read.Where.SelectMany(Conditions).Select(w => w.Column)).Distinct(StringComparer.Ordinal)];

        // the set's own key is never empty, and a column that is compared with a value is not either, unless an
        // alternative lets it be: the condition is left out there
        var named = asked.Key.Except(set.Key, StringComparer.Ordinal)
            .Except(read.Where.OfType<SourceCondition>().Where(w => w.Comparison is not SourceComparison.Empty).Select(w => w.Column), StringComparer.Ordinal)
            .Select(k => $"{k} ne null").ToList();
        var looksUp = read.Where.Any(LooksUp);
        var seen = new HashSet<SourceKey>();
        var given = 0;
        for (string? after = null; ;)
        {
            // what a look-up finds may not all be meant to the letter: when the first page falls short, whole ones follow
            var top = looksUp && after is not null ? pageSize : Math.Min(pageSize, read.Limit - given ?? pageSize);
            var filter = string.Join(" and ", asked.Conditions.Concat(named).Append(after).OfType<string>());
            var askedAt = time.GetUtcNow();
            var (answer, answeredAt) = await ReadRowsAsync(read.Set, Query(columns, filter, string.Join(',', order), top), cancellationToken).ConfigureAwait(false);
            if (answer.Rows.Count == 0)
            {
                // the rest cannot be reached by key, and it is not the end
                if (answer.Next is not null)
                {
                    throw new SourceFailureException(SourceFailureKind.Unexpected, $"The source says more rows of '{read.Set}' follow a page with none.") { Subject = read.Set };
                }

                yield break;
            }

            if (!answer.Rows.All(row => seen.Add(KeyOf(row, read.Set, order))))
            {
                throw Repeated(read.Set);
            }

            var rows = answer.Rows.Where(row => read.Where.All(w => MayMeet(row, read.Set, w))).Select(row => Row(row, asked)).Take(read.Limit - given ?? int.MaxValue).ToList();
            given += rows.Count;
            if (rows.Count > 0)
            {
                yield return new SourcePage(rows, askedAt) { AnsweredAt = answeredAt };
            }

            // A read of the whole ends with a page that has nothing in it: a short one may only be the service's own limit, unannounced. A look-up
            // takes the service at its word and saves the request.
            if (given == read.Limit || (looksUp && answer.Next is null && answer.Rows.Count < top))
            {
                yield break;
            }

            after = After(answer.Rows[^1], set, order);
        }
    }

    /// <summary>Whether only rows that a value names are given, and not the greater part of a set: every alternative has to name them.</summary>
    private static bool LooksUp(SourceFilter filter) => filter switch
    {
        SourceAny any => any.Filters.All(LooksUp),
        SourceAll all => all.Filters.Any(LooksUp),
        _ => ((SourceCondition)filter).Comparison is SourceComparison.Equal or SourceComparison.Contains,
    };

    /// <summary>
    /// Whether the row meets the filter by the letter. A service may match without regard to case, or read <c>007</c> as 7; that does not decide
    /// which row a value names. How a value is ordered is the service's to say: a row is left out only where no order could have let it in.
    /// </summary>
    private static bool MayMeet(JsonElement row, string set, SourceFilter filter) => filter switch
    {
        SourceAny any => any.Filters.Any(f => MayMeet(row, set, f)),
        SourceAll all => all.Filters.All(f => MayMeet(row, set, f)),
        _ => MayMeet(row, set, (SourceCondition)filter),
    };

    private static bool MayMeet(JsonElement row, string set, SourceCondition condition) => condition.Comparison switch
    {
        SourceComparison.Equal => SourceRow.TextOf(Value(row, set, condition.Column)) == condition.Value,
        SourceComparison.Contains => SourceRow.TextOf(Value(row, set, condition.Column))?.Contains(condition.Value, StringComparison.OrdinalIgnoreCase) == true,
        SourceComparison.Empty => SourceRow.TextOf(Value(row, set, condition.Column)) is null,
        _ => SourceRow.TextOf(Value(row, set, condition.Column)) is not null,
    };

    /// <summary>The rows after <paramref name="last"/>: a later first column, or the same and a later second, and so on.</summary>
    private static string After(JsonElement last, ODataSet set, string[] order)
    {
        var at = order.Select(column => (Column: column, Value: SourceRow.TextOf(Value(last, set.Name, column)) is { } text && set.Columns[column].Literal(text) is { } literal
            ? literal
            : throw new SourceFailureException(SourceFailureKind.Unexpected, $"A row of '{set.Name}' holds a '{column}' that is not of the type its description gives, so the rows after it cannot be asked for.") { Subject = column })).ToArray();

        // nested, so that its length grows with the columns and not with their square: services limit how long an address may be
        return at.Reverse().Aggregate("", (rest, a) => rest.Length == 0 ? $"{a.Column} gt {a.Value}" : $"({a.Column} gt {a.Value} or ({a.Column} eq {a.Value} and {rest}))");
    }

    private static string Select(IEnumerable<string> columns) => string.Join(',', columns.Distinct(StringComparer.Ordinal).Select(Uri.EscapeDataString));

    private static string Query(IEnumerable<string> columns, string filter, string order, int top) =>
        string.Create(CultureInfo.InvariantCulture, $"$select={Select(columns)}&$orderby={Uri.EscapeDataString(order)}&$top={top}{(filter.Length == 0 ? "" : "&$filter=" + Uri.EscapeDataString(filter))}");

    private async Task<(ODataPage Rows, DateTimeOffset? AnsweredAt)> ReadRowsAsync(string set, string query, CancellationToken cancellationToken)
    {
        using var response = await service.GetAsync($"{Uri.EscapeDataString(set)}?{query}", "application/json", cancellationToken).ConfigureAwait(false);
        return (await ODataPage.ReadAsync(response, set, cancellationToken).ConfigureAwait(false), response.Headers.Date);
    }

    /// <summary>One answer of a tracked read or of a delta link, and the links it ends with, relative to the service root.</summary>
    private async Task<(SourcePage Page, (string? Next, string? Delta) Links, bool Applied)> ReadLinkedAsync(
        Asked asked, string relative, int top, bool begin, CancellationToken cancellationToken, bool after = false)
    {
        var set = asked.Read.Set;
        var askedAt = time.GetUtcNow();
        using var response = await service.GetAsync(
            relative,
            "application/json",
            cancellationToken,
            string.Create(CultureInfo.InvariantCulture, $"{(begin ? "odata.track-changes, " : "")}odata.maxpagesize={top}"),
            after ? status => status is HttpStatusCode.Gone or HttpStatusCode.BadRequest : null).ConfigureAwait(false);
        if (response.StatusCode != HttpStatusCode.OK)
        {
            throw new SourceFailureException(SourceFailureKind.PositionLost, $"The source answered {(int)response.StatusCode} to the position it gave for '{set}'.") { Subject = set, Status = response.StatusCode };
        }

        // an answer that did not apply the preference only told that: its rows are read again by key, and its links are not followed
        if (begin && !(response.Headers.TryGetValues("Preference-Applied", out var applied) && applied.Any(p => p.Contains("track-changes", StringComparison.OrdinalIgnoreCase))))
        {
            return (new SourcePage([], askedAt), default, false);
        }

        var answer = await ODataPage.ReadAsync(response, set, cancellationToken).ConfigureAwait(false);
        var (next, delta) = (Link(answer.Next), Link(answer.Delta));
        if (next is null == delta is null)
        {
            throw new SourceFailureException(SourceFailureKind.Unexpected, $"An answer of a tracked read of '{set}' says neither where it goes on nor where its changes go on from.") { Subject = set };
        }

        // a page without rows may still go on, but not to itself
        if (next is not null && next == relative)
        {
            throw new SourceFailureException(SourceFailureKind.Unexpected, $"An answer of a tracked read of '{set}' goes on where it already is.") { Subject = set };
        }

        return (
            new SourcePage([.. answer.Rows.Where(row => !ODataRemoved.Is(row)).Select(row => Row(row, asked))], askedAt)
            {
                AnsweredAt = response.Headers.Date,
                Removed = [.. answer.Rows.Where(ODataRemoved.Is).Select(row => ODataRemoved.KeyOf(row, asked.Set)
                    ?? throw new SourceFailureException(SourceFailureKind.Unexpected, $"A row the source says left '{set}' came without its key.") { Subject = set })],

                // not of the standard: a service may say here how far its record of changes had come, which its Date does not tell
                CaughtUpTo = response.Headers.TryGetValues("Iyu-Caught-Up-To", out var said)
                    && DateTimeOffset.TryParse(said.FirstOrDefault(), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var at) ? at : null,
            },
            (next, delta),
            true);

        // a link is followed only below the service root: the credential goes nowhere else
        string? Link(string? link) => link is null ? null : service.Follow(link, relative)
            ?? throw new SourceFailureException(SourceFailureKind.Unexpected, $"The source's answer for '{set}' links outside the service.") { Subject = set };
    }

    private static SourceRow Row(JsonElement row, Asked asked) => new(
        KeyOf(row, asked.Read.Set, asked.Key),
        asked.Read.Columns.Distinct(StringComparer.Ordinal).ToDictionary(c => c, c => Value(row, asked.Read.Set, c), StringComparer.Ordinal));

    private static SourceKey KeyOf(JsonElement row, string set, IEnumerable<string> key) => new(key.Select(column => SourceRow.TextOf(Value(row, set, column))
        ?? throw new SourceFailureException(SourceFailureKind.Unexpected, $"A row of '{set}' came without a value in '{column}', which keys it.") { Subject = column }));

    /// <summary>A column of a row. An empty one is given as null; one that is not there was not answered, and is not an empty one.</summary>
    private static JsonElement Value(JsonElement row, string set, string column) =>
        row.ValueKind == JsonValueKind.Object && row.TryGetProperty(column, out var value)
            ? value
            : throw new SourceFailureException(SourceFailureKind.Unexpected, $"A row of '{set}' came without '{column}'.") { Subject = column };

    private static SourceFailureException NoSet(string set) => new(SourceFailureKind.Undeclared, $"The source has no entity set '{set}'.") { Subject = set };

    private static SourceFailureException Repeated(string set) =>
        new(SourceFailureKind.Unexpected, $"The source gave a row of '{set}' twice in one read, so its answers do not follow what was asked.") { Subject = set };

    /// <summary>The set, once the metadata is known to hold every one of the columns.</summary>
    private async Task<ODataSet> SetAsync(string name, IReadOnlyList<string> columns, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        (ODataModel Model, DateTimeOffset ReadAt)? believed;
        lock (gate)
        {
            believed = known;
        }

        while (true)
        {
            var model = believed?.Model ?? await ReadModelAsync(cancellationToken).ConfigureAwait(false);
            var set = model.Set(name);
            if (set is not null && columns.All(set.Columns.ContainsKey))
            {
                return set;
            }

            if (believed is null || time.GetUtcNow() - believed.Value.ReadAt < ModelBelievedFor)
            {
                throw set is null
                    ? NoSet(name)
                    : new SourceFailureException(SourceFailureKind.Undeclared, $"The entity set '{name}' has no column '{columns.First(c => !set.Columns.ContainsKey(c))}'.")
                    {
                        Subject = columns.First(c => !set.Columns.ContainsKey(c)),
                    };
            }

            believed = null;
        }
    }

    private async Task<ODataModel> ReadModelAsync(CancellationToken cancellationToken)
    {
        var readAt = time.GetUtcNow();
        var model = await service.ReadModelAsync(cancellationToken).ConfigureAwait(false);
        lock (gate)
        {
            known = (model, readAt);
        }

        return model;
    }
}
