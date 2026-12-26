using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;

namespace SourceConnector.Http;

/// <summary>
/// An account whose id and secret are exchanged for a token, by the OAuth 2.0 client credentials grant (RFC 6749 section 4.4). The token is kept until
/// shortly before it expires; whoever needs it while it is asked for waits for the one answer.
/// </summary>
/// <param name="http">The client the token is asked with; <see cref="SourceHttp.CreateClient"/> makes one that sends the secret nowhere else.</param>
/// <param name="tokenEndpoint">Where the token is asked for.</param>
/// <param name="clientId">The account's id.</param>
/// <param name="secret">Gives the account's secret.</param>
/// <param name="scope">What the token is asked for, where the token endpoint wants it said.</param>
/// <param name="rest">How long a refused account is left alone; <see cref="RefusalRest.Default"/> when omitted.</param>
/// <param name="time">The clock tokens expire by; the system's when omitted.</param>
public sealed class ClientCredentials(
    HttpClient http, Uri tokenEndpoint, string clientId, SecretProvider secret, string? scope = null, RefusalRest? rest = null, TimeProvider? time = null) : HttpAccount
{
    private static readonly TimeSpan RenewBefore = TimeSpan.FromMinutes(1);

    /// <summary>The longest a token is waited for, whatever the client's own limit.</summary>
    private static readonly TimeSpan LongestAsk = TimeSpan.FromSeconds(100);

    /// <summary>A token that replaced a refused one and is refused within this time was never let in; later, it was withdrawn like any other.</summary>
    private static readonly TimeSpan SoonAfter = TimeSpan.FromSeconds(30);

    private readonly RefusedAccount resting = new(rest, time);

    // apart from the above: a token endpoint that goes on giving tokens says nothing of whether the source takes them
    private readonly RefusedAccount turnedAway = new(rest, time);
    private readonly TimeProvider time = time ?? TimeProvider.System;
    private readonly Lock gate = new();
    private Task<(AuthenticationHeaderValue Token, DateTimeOffset RenewAt)>? asking;

    /// <summary>The token given up because the source refused it, until another is asked for.</summary>
    private AuthenticationHeaderValue? givenUp;

    /// <summary>The last token that took the place of a refused one, and when it did.</summary>
    private (AuthenticationHeaderValue Token, DateTimeOffset At)? replacement;

    /// <inheritdoc />
    public override async ValueTask<AuthenticationHeaderValue> AuthorizeAsync(AuthenticationHeaderValue? refused, CancellationToken cancellationToken)
    {
        while (true)
        {
            Task<(AuthenticationHeaderValue Token, DateTimeOffset RenewAt)> asked;
            lock (gate)
            {
                // whoever is the first to say so: a read that began late got this one as its first, and would ask for one more
                if (refused is not null && replacement is { } last && last.Token.Equals(refused) && time.GetUtcNow() - last.At < SoonAfter)
                {
                    throw Refuse(refused);
                }

                if (asking is null or { IsFaulted: true } or { IsCanceled: true })
                {
                    resting.ThrowIfResting();
                    turnedAway.ThrowIfResting();

                    // everybody who needs the token waits for this one request, so it is nobody's to cancel
                    asking = AskAsync(givenUp ?? refused);
                    givenUp = null;
                }

                asked = asking;
            }

            var (token, renewAt) = await asked.WaitAsync(cancellationToken).ConfigureAwait(false);
            if (!token.Equals(refused) && time.GetUtcNow() < renewAt)
            {
                return token;
            }

            lock (gate)
            {
                if (ReferenceEquals(asking, asked))
                {
                    asking = null;
                    givenUp = token.Equals(refused) ? token : null;
                }
            }
        }
    }

    /// <inheritdoc />
    public override SourceFailureException Refuse(AuthenticationHeaderValue credential)
    {
        lock (gate)
        {
            asking = null;
            return turnedAway.Refuse(SourceFailureKind.Refused, HttpStatusCode.Unauthorized, null);
        }
    }

    /// <summary>Asks for a token. The one the source has just refused is none, though the token endpoint gives it again: asking on would not end.</summary>
    private async Task<(AuthenticationHeaderValue, DateTimeOffset)> AskAsync(AuthenticationHeaderValue? refused)
    {
        // off the lock the caller holds, before anything that may take time
        await Task.Yield();
        using var limit = new CancellationTokenSource(LongestAsk);
        var fields = new Dictionary<string, string>
        {
            ["grant_type"] = "client_credentials",
            ["client_id"] = clientId,
            ["client_secret"] = RefusedAccount.Given(await secret(limit.Token).ConfigureAwait(false)),
        };
        if (scope is not null)
        {
            fields["scope"] = scope;
        }

        using var form = new FormUrlEncodedContent(fields);
        var askedAt = time.GetUtcNow();
        HttpResponseMessage response;
        try
        {
            response = await SourceHttp.SendAsync(http, new HttpRequestMessage(HttpMethod.Post, tokenEndpoint) { Content = form }, limit.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException e)
        {
            throw new SourceFailureException(SourceFailureKind.Down, "The source did not answer.", e);
        }

        using (response)
        {
            try
            {
                SourceHttp.Check(response, time);
            }
            catch (SourceFailureException e) when (e.Kind is SourceFailureKind.Refused or SourceFailureKind.Limited || e.Status is HttpStatusCode.BadRequest)
            {
                // RFC 6749 section 5.2: invalid_client and its neighbours may come back as 400
                throw resting.Refuse(e.Kind is SourceFailureKind.Limited ? SourceFailureKind.Limited : SourceFailureKind.Refused, e.Status, e.RetryAfter);
            }

            using var body = await SourceHttp.ReadJsonAsync(response, limit.Token).ConfigureAwait(false);
            if (body.RootElement.ValueKind != JsonValueKind.Object
                || !body.RootElement.TryGetProperty("access_token", out var value) || value.ValueKind != JsonValueKind.String || value.GetString() is not { Length: > 0 } token)
            {
                throw new SourceFailureException(SourceFailureKind.Unexpected, "The token endpoint answered without an access token.");
            }

            var lifetime = body.RootElement.TryGetProperty("expires_in", out var seconds) && seconds.ValueKind == JsonValueKind.Number && seconds.TryGetInt32(out var s) && s > 0
                ? TimeSpan.FromSeconds(s)
                : TimeSpan.FromMinutes(5);
            resting.LetIn();
            var credential = new AuthenticationHeaderValue("Bearer", token);
            if (credential.Equals(refused))
            {
                throw turnedAway.Refuse(SourceFailureKind.Refused, HttpStatusCode.Unauthorized, null);
            }

            if (refused is not null)
            {
                lock (gate)
                {
                    replacement = (credential, time.GetUtcNow());
                }
            }

            return (credential, askedAt + (lifetime > RenewBefore * 2 ? lifetime - RenewBefore : lifetime / 2));
        }
    }
}
