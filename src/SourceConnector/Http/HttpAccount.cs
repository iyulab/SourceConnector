using System.Net;
using System.Net.Http.Headers;
using System.Text;

namespace SourceConnector.Http;

/// <summary>Gives a secret when it is needed. It is asked each time and what it gives is not kept.</summary>
public delegate ValueTask<string> SecretProvider(CancellationToken cancellationToken);

/// <summary>
/// The account a source is read with over HTTP. An account that was refused is not presented again for a while: every read would otherwise be another
/// failed sign-in, and a source that locks an account for those would lock this one. Share one account object among the reads that use the account.
/// </summary>
public abstract class HttpAccount
{
    /// <summary>
    /// The credential to send. <paramref name="refused"/> is one the source has just answered <c>401</c> to: another is given, or the account is refused.
    /// </summary>
    /// <exception cref="SourceFailureException">There is none to send; <see cref="SourceFailureKind.Refused"/> also while a refused account rests.</exception>
    public abstract ValueTask<AuthenticationHeaderValue> AuthorizeAsync(AuthenticationHeaderValue? refused, CancellationToken cancellationToken);

    /// <summary>
    /// Told that the source answered <c>401</c> to <paramref name="credential"/> as well, which was given in place of a refused one: the account is
    /// not presented again for a while.
    /// </summary>
    /// <returns>The failure to throw.</returns>
    public abstract SourceFailureException Refuse(AuthenticationHeaderValue credential);

    /// <summary>
    /// Told that the source answered a request with <paramref name="credential"/> otherwise than with <c>401</c>. When it answers <c>401</c> to it
    /// later, the credential was withdrawn and the account not refused.
    /// </summary>
    public virtual void LetIn(AuthenticationHeaderValue credential)
    {
    }

    /// <summary>Has the first request with a credential go ahead of the others; null when any number may go at once.</summary>
    private protected virtual FirstAnswer? First => null;

    /// <summary>
    /// Sends a request with the account's credential. One the source answers <c>401</c> to is renewed once, where the account can. Until the source
    /// has let a password or a key in, one request at a time presents it. The others wait for its answer, and fail with it when there is none.
    /// </summary>
    /// <param name="http">The client to send with; <see cref="SourceHttp.CreateClient"/> makes one that sends the credential nowhere else.</param>
    /// <param name="request">Makes the request, again for each time it is sent. Its <c>Authorization</c> is set here.</param>
    /// <param name="cancellationToken">Ends the wait for the answer.</param>
    /// <returns>The answer, whatever its status other than <c>401</c>.</returns>
    /// <exception cref="SourceFailureException">The account was refused or rests, or there was no answer.</exception>
    public async Task<HttpResponseMessage> SendAsync(HttpClient http, Func<HttpRequestMessage> request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(http);
        ArgumentNullException.ThrowIfNull(request);
        AuthenticationHeaderValue? refused = null;
        TaskCompletionSource? turn = null;
        SourceFailureException? unanswered = null;
        try
        {
            while (true)
            {
                var credential = await AuthorizeAsync(refused, cancellationToken).ConfigureAwait(false);
                if (turn is null && First?.Before(credential, out turn) is { } ahead)
                {
                    await ahead.WaitAsync(cancellationToken).ConfigureAwait(false);
                    continue;
                }

                var message = request();
                message.Headers.Authorization = credential;
                var response = await SourceHttp.SendAsync(http, message, cancellationToken).ConfigureAwait(false);
                if (response.StatusCode != HttpStatusCode.Unauthorized)
                {
                    LetIn(credential);
                    return response;
                }

                response.Dispose();
                if (refused is not null)
                {
                    throw Refuse(credential);
                }

                // a token may have been withdrawn early: one new one before calling it a refusal
                refused = credential;
            }
        }
        catch (SourceFailureException e) when (turn is not null && e.Kind is SourceFailureKind.Down)
        {
            unanswered = e;
            throw;
        }
        finally
        {
            if (turn is not null)
            {
                First!.End(turn, unanswered);
            }
        }
    }

    /// <summary>A user name and a password, sent with every request (HTTP Basic).</summary>
    public static HttpAccount Basic(string user, SecretProvider password, RefusalRest? rest = null, TimeProvider? time = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(user);
        return user.Contains(':', StringComparison.Ordinal)
            ? throw new ArgumentException("A user name sent with HTTP Basic holds no colon.", nameof(user))
            : new FixedAccount(password, secret => new AuthenticationHeaderValue("Basic", Convert.ToBase64String(Encoding.UTF8.GetBytes($"{user}:{secret}"))), rest, time);
    }

    /// <summary>A token that was given beforehand, an API key say, sent with every request.</summary>
    public static HttpAccount Bearer(SecretProvider token, RefusalRest? rest = null, TimeProvider? time = null) =>
        new FixedAccount(token, secret => new AuthenticationHeaderValue("Bearer", RefusedAccount.Given(secret)), rest, time);

    private sealed class FixedAccount(SecretProvider secret, Func<string, AuthenticationHeaderValue> write, RefusalRest? rest, TimeProvider? time) : HttpAccount
    {
        private readonly RefusedAccount resting = new(rest, time);

        private protected override FirstAnswer First { get; } = new();

        public override async ValueTask<AuthenticationHeaderValue> AuthorizeAsync(AuthenticationHeaderValue? refused, CancellationToken cancellationToken)
        {
            resting.ThrowIfResting();
            var credential = write(await secret(cancellationToken).ConfigureAwait(false));

            // a secret that was changed meanwhile is another credential, and has not been refused
            return refused is null || !credential.Equals(refused) ? credential : throw Refuse(credential);
        }

        public override SourceFailureException Refuse(AuthenticationHeaderValue credential)
        {
            First.Refused();
            return resting.Refuse(SourceFailureKind.Refused, HttpStatusCode.Unauthorized, null);
        }

        public override void LetIn(AuthenticationHeaderValue credential) => First.LetIn(credential);
    }
}

/// <summary>
/// How long an account that was refused is not presented again: <paramref name="First"/>, doubled for every further refusal, up to
/// <paramref name="Longest"/>. After as long as <paramref name="Longest"/> without one it begins anew.
/// </summary>
public sealed record RefusalRest(TimeSpan First, TimeSpan Longest)
{
    /// <summary>Half a minute, up to a quarter of an hour.</summary>
    public static RefusalRest Default { get; } = new(TimeSpan.FromSeconds(30), TimeSpan.FromMinutes(15));
}
