using System.Collections.Specialized;
using System.Globalization;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Web;

namespace SourceConnector.OData.Tests;

/// <summary>How a service writes a delta: OData 4.0 and 4.01 do it differently, and some mix the two.</summary>
public enum DeltaWriting
{
    /// <summary>The prefixed names of 4.0 with the <c>removed</c> of 4.01 and the key.</summary>
    PrefixedRemoved,

    /// <summary>4.0: a row that left is an object of its own, whose context ends in <c>/$deletedEntity</c> and whose <c>id</c> is a URL.</summary>
    V40,

    /// <summary>4.01: names without the <c>odata.</c> prefix, and the key of a row that left.</summary>
    V401,

    /// <summary>4.01 where the key is left out, so the <c>@id</c> of the row must be there.</summary>
    V401IdOnly,
}

/// <summary>One entity set of the fake: its columns by name with their types, and its rows.</summary>
internal sealed class FakeSet(string name, string[] key, params (string Name, string Type)[] columns)
{
    public string Name { get; } = name;

    public string[] Key { get; } = key;

    public Dictionary<string, string> Columns { get; } = columns.ToDictionary(c => c.Name, c => c.Type);

    public List<Dictionary<string, object?>> Rows { get; } = [];

    /// <summary>What <see cref="Put"/> and <see cref="Delete"/> did, in order.</summary>
    public List<(long Seq, string[] Key, bool Removed)> Changes { get; } = [];

    /// <summary>Adds the row or replaces the one with its key. A column that is not named is empty.</summary>
    public void Put(params object?[] values)
    {
        var row = Columns.Keys.Select((c, i) => (c, Value: i < values.Length ? values[i] : null)).ToDictionary(c => c.c, c => c.Value);
        Rows.RemoveAll(r => KeyOf(r).SequenceEqual(KeyOf(row)));
        Rows.Add(row);
        Changes.Add((Changes.Count + 1, KeyOf(row), false));
    }

    public void Delete(params string[] key)
    {
        Rows.RemoveAll(r => KeyOf(r).SequenceEqual(key));
        Changes.Add((Changes.Count + 1, key, true));
    }

    public string[] KeyOf(Dictionary<string, object?> row) => [.. Key.Select(k => Convert.ToString(row[k], CultureInfo.InvariantCulture)!)];
}

/// <summary>An OData service in memory. It evaluates the filters it is given, and refuses what it does not understand.</summary>
internal sealed class FakeODataService : HttpMessageHandler
{
    public const string Root = "http://localhost/odata/";

    public FakeSet Orders { get; private set; } = NewOrders("Edm.String");

    public FakeSet Lines { get; } = new("Lines", ["Order", "No"], ("Order", "Edm.String"), ("No", "Edm.Int32"), ("Item", "Edm.String"));

    /// <summary>The most rows the service puts in one answer, whatever was asked, and says nothing of it.</summary>
    public int Cap { get; set; } = 1000;

    /// <summary>Whether text is compared without regard to case, as many databases do.</summary>
    public bool Loose { get; set; }

    public List<string> Requests { get; } = [];

    /// <summary>The <c>Prefer</c> header of each request for rows, in order.</summary>
    public List<string> Prefers { get; } = [];

    /// <summary>The <c>OData-MaxVersion</c> of each request; empty when it named none.</summary>
    public List<string> MaxVersions { get; } = [];

    /// <summary>Called with the number of the answer (from 1) before rows are read. A response it returns is sent instead.</summary>
    public Func<int, HttpResponseMessage?>? BeforeRows { get; set; }

    public string? RequiredToken { get; set; }

    public Queue<string> TokensToIssue { get; } = new();

    /// <summary>The service's own clock, which it stamps its answers with. Without one, answers carry no time.</summary>
    public Func<DateTimeOffset>? Clock { get; set; }

    /// <summary>Whether the service offers change tracking.</summary>
    public bool Tracks { get; set; }

    public DeltaWriting Writing { get; set; }

    /// <summary>Changes at or below this were let go of: a position before it is answered <c>410 Gone</c>.</summary>
    public long Purged { get; set; }

    /// <summary>What a delta answers in <c>Iyu-Caught-Up-To</c>; nothing when null.</summary>
    public DateTimeOffset? CaughtUpTo { get; set; }

    private int answers;

    public void KeyOrdersBy(string type) => Orders = NewOrders(type);

    public HttpClient Client() => new(this, disposeHandler: false);

    public static HttpResponseMessage Json(string body) => new(HttpStatusCode.OK) { Content = new StringContent(body, Encoding.UTF8, "application/json") };

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        await Task.Yield();
        HttpResponseMessage response;
        lock (Requests)
        {
            response = Answer(request);
        }

        response.Headers.Date = Clock?.Invoke();
        return response;
    }

    private static FakeSet NewOrders(string keyType) => new(
        "Orders",
        ["Id"],
        ("Id", keyType),
        ("Title", "Edm.String"),
        ("UpdatedAt", "Edm.DateTimeOffset"),
        ("Priority", "Edm.Int32"),
        ("Status", "Model.OrderStatus"),
        ("Tags", "Collection(Edm.String)"),
        ("Urgent", "Edm.Boolean"));

    private HttpResponseMessage Answer(HttpRequestMessage request)
    {
        var uri = request.RequestUri!;
        Requests.Add(HttpUtility.UrlDecode(uri.PathAndQuery));
        if (uri.AbsolutePath == "/token")
        {
            return TokensToIssue.TryDequeue(out var token) ? Json($$"""{"access_token":"{{token}}","expires_in":3600}""") : new(HttpStatusCode.BadRequest);
        }

        MaxVersions.Add(string.Join(',', request.Headers.TryGetValues("OData-MaxVersion", out var versions) ? versions : []));
        if (request.Method != HttpMethod.Get)
        {
            return new(HttpStatusCode.MethodNotAllowed);
        }

        if (RequiredToken is not null && request.Headers.Authorization?.Parameter != RequiredToken)
        {
            return new(HttpStatusCode.Unauthorized);
        }

        if (uri.AbsoluteUri == Root)
        {
            return Json("""{"value":[]}""");
        }

        if (uri.AbsolutePath.EndsWith("$metadata", StringComparison.Ordinal))
        {
            return new(HttpStatusCode.OK) { Content = new StringContent(Metadata(), Encoding.UTF8, "application/xml") };
        }

        if (new[] { Orders, Lines }.FirstOrDefault(s => uri.AbsolutePath == $"/odata/{s.Name}") is not { } set)
        {
            return new(HttpStatusCode.NotFound);
        }

        var query = HttpUtility.ParseQueryString(uri.Query);
        var prefer = string.Join(',', request.Headers.TryGetValues("Prefer", out var preferences) ? preferences : []);
        Prefers.Add(prefer);
        if (BeforeRows?.Invoke(++answers) is { } instead)
        {
            return instead;
        }

        return query["$deltatoken"] is not null || (Tracks && prefer.Contains("track-changes", StringComparison.Ordinal)) ? Tracked(set, query, prefer) : Rows(set, query, prefer);
    }

    private static int? MaxPageSize(string prefer) =>
        Regex.Match(prefer, @"maxpagesize=(\d+)") is { Success: true } m ? int.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture) : null;

    private static Dictionary<string, object?> Shape(Dictionary<string, object?> row, string[] select) => select.ToDictionary(c => c, c => row[c]);

    private HttpResponseMessage Rows(FakeSet set, NameValueCollection query, string prefer)
    {
        IEnumerable<Dictionary<string, object?>> rows = set.Rows;
        if (query["$filter"] is { } filter)
        {
            rows = rows.Where(new FakeFilter(set, filter, Loose).Meets);
        }

        if (query["$orderby"] is { } order)
        {
            rows = order.Split(',').Reverse().Aggregate(rows, (sorted, by) => by.EndsWith(" desc", StringComparison.Ordinal)
                ? sorted.OrderByDescending(r => r[by[..^5]], FakeFilter.Order)
                : sorted.OrderBy(r => r[by], FakeFilter.Order));
        }

        var top = Math.Min(Cap, query["$top"] is { } asked ? int.Parse(asked, CultureInfo.InvariantCulture) : MaxPageSize(prefer) ?? Cap);
        return Json(JsonSerializer.Serialize(new { value = rows.Take(top).Select(r => Shape(r, query["$select"]!.Split(','))) }));
    }

    /// <summary>The name of a control information, with the prefix of 4.0 or without it.</summary>
    private string Control(string name) => Writing is DeltaWriting.V401 or DeltaWriting.V401IdOnly ? $"@{name}" : $"@odata.{name}";

    private Dictionary<string, object?> Left(FakeSet set, string[] key)
    {
        string Written(int i) => set.Columns[set.Key[i]] == "Edm.String" ? $"'{Uri.EscapeDataString(key[i].Replace("'", "''", StringComparison.Ordinal))}'" : key[i];
        var id = $"{set.Name}({(key.Length == 1 ? Written(0) : string.Join(',', key.Select((_, i) => $"{set.Key[i]}={Written(i)}")))})";
        var removed = new { reason = "deleted" };
        return Writing switch
        {
            DeltaWriting.V40 => new() { ["@odata.context"] = $"{Root}$metadata#{set.Name}/$deletedEntity", ["id"] = Root + id, ["reason"] = "deleted" },
            DeltaWriting.V401IdOnly => new() { ["@removed"] = removed, ["@id"] = id },
            _ => new(set.Key.Select((k, i) => KeyValuePair.Create(k, (object?)key[i]))) { [Control("removed")] = removed },
        };
    }

    private HttpResponseMessage Tracked(FakeSet set, NameValueCollection query, string prefer)
    {
        if (!Tracks || query.AllKeys.Any(k => k is not ("$select" or "$deltatoken")))
        {
            return new(HttpStatusCode.BadRequest);
        }

        var select = query["$select"]!.Split(',');
        var size = Math.Min(Cap, MaxPageSize(prefer) ?? 100);
        var token = query["$deltatoken"] is { } text ? text.Split('|') : ["I", "0", set.Changes.Count.ToString(CultureInfo.InvariantCulture)];
        var (skipped, at) = (int.Parse(token[1], CultureInfo.InvariantCulture), long.Parse(token[2], CultureInfo.InvariantCulture));
        if (at < Purged)
        {
            return new(HttpStatusCode.Gone);
        }

        string Link(string kind, int skip, long seq) => $"{Root}{set.Name}?$select={string.Join(',', select)}&$deltatoken={kind}|{skip}|{seq}";
        HttpResponseMessage answer;
        if (token[0] == "I")
        {
            var more = set.Rows.Count > skipped + size;
            answer = Json(JsonSerializer.Serialize(new Dictionary<string, object>
            {
                ["value"] = set.Rows.Skip(skipped).Take(size).Select(r => Shape(r, select)),
                [Control(more ? "nextLink" : "deltaLink")] = more ? Link("I", skipped + size, at) : Link("D", 0, at),
            }));
            answer.Headers.Add("Preference-Applied", "odata.track-changes");
            return answer;
        }

        var changes = set.Changes.Where(c => c.Seq > at).Take(size).ToList();
        var next = changes.Count == 0 ? at : changes[^1].Seq;
        answer = Json(JsonSerializer.Serialize(new Dictionary<string, object>
        {
            [Control("context")] = $"{Root}$metadata#{set.Name}/$delta",
            ["value"] = changes.GroupBy(c => string.Join('|', c.Key)).Select(g => g.Last())
                .Select(c => set.Rows.Find(r => set.KeyOf(r).SequenceEqual(c.Key)) is { } row ? Shape(row, select) : Left(set, c.Key)),
            [Control(set.Changes.Any(c => c.Seq > next) ? "nextLink" : "deltaLink")] = Link("D", 0, next),
        }));
        if (CaughtUpTo is { } caughtUp)
        {
            answer.Headers.Add("Iyu-Caught-Up-To", caughtUp.ToString("O", CultureInfo.InvariantCulture));
        }

        return answer;
    }

    private string Metadata() => $"""
        <edmx:Edmx Version="4.0" xmlns:edmx="http://docs.oasis-open.org/odata/ns/edmx"><edmx:DataServices>
          <Schema Namespace="Model" xmlns="http://docs.oasis-open.org/odata/ns/edm">
            <EnumType Name="OrderStatus"><Member Name="planned" /><Member Name="done" /></EnumType>
            {string.Concat(new[] { Orders, Lines }.Select(s => $"""
            <EntityType Name="{s.Name}Type"><Key>{string.Concat(s.Key.Select(k => $"<PropertyRef Name=\"{k}\" />"))}</Key>
              {string.Concat(s.Columns.Select(c => $"<Property Name=\"{c.Key}\" Type=\"{c.Value}\" />"))}
            </EntityType>
            """))}
            <EntityContainer Name="Container"><EntitySet Name="Orders" EntityType="Model.OrdersType" /><EntitySet Name="Lines" EntityType="Model.LinesType" /></EntityContainer>
          </Schema>
        </edmx:DataServices></edmx:Edmx>
        """;
}
