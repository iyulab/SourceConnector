using System.Net;
using System.Net.Http.Headers;
using SourceConnector.Http;

namespace SourceConnector.OData;

/// <summary>An OData 4 service as one account reads it. Every request to the service is a <c>GET</c>.</summary>
internal sealed class ODataService(HttpClient http, Uri serviceRoot, HttpAccount? account, TimeProvider time)
{
    /// <summary>The service root, ending with <c>/</c>.</summary>
    public Uri Root { get; } = serviceRoot.AbsoluteUri.EndsWith('/') ? serviceRoot : new Uri(serviceRoot.AbsoluteUri + "/");

    public async Task SignInAsync(CancellationToken cancellationToken)
    {
        if (account is not null)
        {
            await account.AuthorizeAsync(null, cancellationToken).ConfigureAwait(false);
        }

        // a password or a key is only known to be right once the service has answered it
        if (account is not null and not ClientCredentials)
        {
            (await GetAsync("", "application/json", cancellationToken).ConfigureAwait(false)).Dispose();
        }
    }

    public async Task<ODataModel> ReadModelAsync(CancellationToken cancellationToken)
    {
        using var response = await GetAsync("$metadata", "application/xml", cancellationToken).ConfigureAwait(false);
        return ODataModel.Read(await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false));
    }

    /// <summary>One <c>GET</c> below the service root. A credential the service refuses is renewed once.</summary>
    /// <param name="relative">The address below the service root, already escaped.</param>
    /// <param name="accept">The media type to be answered in.</param>
    /// <param name="cancellationToken">Ends the wait for the answer.</param>
    /// <param name="prefer">What the request says it prefers, if anything.</param>
    /// <param name="passes">Which answers other than <c>200</c> the caller reads itself.</param>
    /// <exception cref="SourceFailureException">There was no answer, or it is not <c>200</c> and does not pass.</exception>
    public async Task<HttpResponseMessage> GetAsync(
        string relative, string accept, CancellationToken cancellationToken, string? prefer = null, Func<HttpStatusCode, bool>? passes = null)
    {
        var address = Below(relative) ?? throw new ArgumentException("The address leads outside the service.", nameof(relative));
        AuthenticationHeaderValue? refused = null;
        while (true)
        {
            var credential = account is null ? null : await account.AuthorizeAsync(refused, cancellationToken).ConfigureAwait(false);
            var request = new HttpRequestMessage(HttpMethod.Get, address);
            request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue(accept));
            request.Headers.Authorization = credential;

            // every OData 4 service can answer in 4.0, while some refuse a version they do not know
            request.Headers.TryAddWithoutValidation("OData-MaxVersion", "4.0");
            if (prefer is not null)
            {
                request.Headers.TryAddWithoutValidation("Prefer", prefer);
            }

            var response = await SourceHttp.SendAsync(http, request, cancellationToken).ConfigureAwait(false);
            if (response.StatusCode == HttpStatusCode.Unauthorized && credential is not null && refused is null)
            {
                // a token may have been withdrawn early: one new one before calling it a refusal
                refused = credential;
                response.Dispose();
                continue;
            }

            if (response.StatusCode == HttpStatusCode.Unauthorized && credential is not null)
            {
                response.Dispose();
                throw account!.Refuse(credential);
            }

            if (credential is not null)
            {
                account!.LetIn(credential);
            }

            try
            {
                if (passes?.Invoke(response.StatusCode) != true)
                {
                    SourceHttp.Check(response, time);
                }

                return response;
            }
            catch
            {
                response.Dispose();
                throw;
            }
        }
    }

    /// <summary>
    /// A link the service gave in its answer to <paramref name="relative"/>, as an address below the service root, or null when it leads anywhere
    /// else: the credential goes nowhere else.
    /// </summary>
    public string? Follow(string link, string relative) =>
        Uri.TryCreate(new Uri(Root, relative), link, out var target) && Below(target) ? target.AbsoluteUri[Root.AbsoluteUri.Length..] : null;

    private Uri? Below(string relative) => Uri.TryCreate(Root, relative, out var address) && Below(address) ? address : null;

    private bool Below(Uri address) => address.AbsoluteUri.StartsWith(Root.AbsoluteUri, StringComparison.Ordinal);
}
