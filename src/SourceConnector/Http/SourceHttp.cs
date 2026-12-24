using System.Net;
using System.Text.Json;

namespace SourceConnector.Http;

/// <summary>Requests to a source read over HTTP, with every way of not answering told as a <see cref="SourceFailureException"/>.</summary>
public static class SourceHttp
{
    /// <summary>
    /// A client for sources: it does not follow redirects, so a credential is only ever sent where it was meant to go, and keeps no cookies, so
    /// nothing an answer to one account left behind goes with another's request. One client serves any number of sources and accounts.
    /// </summary>
    public static HttpClient CreateClient() =>
        new(new SocketsHttpHandler { AllowAutoRedirect = false, UseCookies = false, AutomaticDecompression = DecompressionMethods.All }) { Timeout = TimeSpan.FromSeconds(100) };

    /// <summary>Sends the request, disposes of it, and reads the answer to its end.</summary>
    /// <exception cref="SourceFailureException">There was no answer (<see cref="SourceFailureKind.Down"/>).</exception>
    public static async Task<HttpResponseMessage> SendAsync(HttpClient http, HttpRequestMessage request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(http);
        try
        {
            using (request)
            {
                // the body is read here too: a connection lost half way through is the source not answering
                return await http.SendAsync(request, HttpCompletionOption.ResponseContentRead, cancellationToken).ConfigureAwait(false);
            }
        }
        catch (Exception e) when (e is HttpRequestException or IOException || (e is OperationCanceledException && !cancellationToken.IsCancellationRequested))
        {
            throw new SourceFailureException(SourceFailureKind.Down, "The source did not answer.", e);
        }
    }

    /// <summary>Lets an answer of <c>200</c> pass.</summary>
    /// <exception cref="SourceFailureException">Any other status, told apart by its kind.</exception>
    public static void Check(HttpResponseMessage response, TimeProvider time)
    {
        ArgumentNullException.ThrowIfNull(response);
        ArgumentNullException.ThrowIfNull(time);
        var status = response.StatusCode;
        if (status != HttpStatusCode.OK)
        {
            throw new SourceFailureException(
                status switch
                {
                    HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden => SourceFailureKind.Refused,
                    HttpStatusCode.TooManyRequests => SourceFailureKind.Limited,
                    HttpStatusCode.RequestTimeout or >= HttpStatusCode.InternalServerError => SourceFailureKind.Down,
                    _ => SourceFailureKind.Unexpected,
                },
                $"The source answered {(int)status}.")
            {
                Status = status,
                RetryAfter = response.Headers.RetryAfter is { } retry ? retry.Delta ?? retry.Date - time.GetUtcNow() : null,
            };
        }
    }

    /// <summary>The body of an answer as JSON.</summary>
    /// <exception cref="SourceFailureException">It is not JSON.</exception>
    public static async Task<JsonDocument> ReadJsonAsync(HttpResponseMessage response, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(response);
        try
        {
            return await JsonDocument.ParseAsync(await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false), cancellationToken: cancellationToken).ConfigureAwait(false);
        }
        catch (JsonException e)
        {
            throw new SourceFailureException(SourceFailureKind.Unexpected, "The source answered with something that is not JSON.", e);
        }
    }
}
