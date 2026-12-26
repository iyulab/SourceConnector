using System.Text.Json;
using SourceConnector.Http;

namespace SourceConnector.OData;

/// <summary>The rows of one answer, and the links it ends with, as the service wrote them.</summary>
/// <param name="Rows">The rows, as the service wrote them.</param>
/// <param name="Next">Where the rows go on, when the service says that more follow.</param>
/// <param name="Delta">Where the changes of the set continue from, at the end of a tracked read.</param>
internal sealed record ODataPage(IReadOnlyList<JsonElement> Rows, string? Next, string? Delta)
{
    /// <exception cref="SourceFailureException">
    /// The answer holds no list of rows, or a link that is none.
    /// </exception>
    public static async Task<ODataPage> ReadAsync(HttpResponseMessage response, string set, CancellationToken cancellationToken)
    {
        using var body = await SourceHttp.ReadJsonAsync(response, cancellationToken).ConfigureAwait(false);
        if (body.RootElement.ValueKind != JsonValueKind.Object || !body.RootElement.TryGetProperty("value", out var value) || value.ValueKind != JsonValueKind.Array)
        {
            throw new SourceFailureException(SourceFailureKind.Unexpected, $"The source's answer for '{set}' holds no list of rows.") { Subject = set };
        }

        // a service that breaks off half way may close the list and say so after it, long after it answered 200
        if (body.RootElement.TryGetProperty("error", out _) || Control(body.RootElement, "error") is not null)
        {
            throw new SourceFailureException(SourceFailureKind.Unexpected, $"The source's answer for '{set}' ends in an error.") { Subject = set };
        }

        return new ODataPage([.. value.Clone().EnumerateArray()], Link(body.RootElement, "nextLink", set), Link(body.RootElement, "deltaLink", set));
    }

    /// <summary>A control information by its name: OData 4.0 writes it with the prefix <c>odata.</c>, and 4.01 may leave the prefix out.</summary>
    public static JsonElement? Control(JsonElement holder, string name) =>
        holder.ValueKind == JsonValueKind.Object && (holder.TryGetProperty($"@odata.{name}", out var value) || holder.TryGetProperty($"@{name}", out value)) ? value : null;

    private static string? Link(JsonElement answer, string name, string set) => Control(answer, name) switch
    {
        null or { ValueKind: JsonValueKind.Null } => null,
        { ValueKind: JsonValueKind.String } link => link.GetString(),
        _ => throw new SourceFailureException(SourceFailureKind.Unexpected, $"The source's answer for '{set}' holds a link that is not an address.") { Subject = set },
    };
}
