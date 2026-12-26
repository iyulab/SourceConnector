using System.Net;

namespace SourceConnector.Http;

/// <summary>Remembers that an account was refused, and for how long it is left alone.</summary>
internal sealed class RefusedAccount(RefusalRest? rest, TimeProvider? time)
{
    private readonly RefusalRest rest = rest ?? RefusalRest.Default;
    private readonly TimeProvider time = time ?? TimeProvider.System;
    private readonly Lock gate = new();
    private SourceFailureKind kind;
    private DateTimeOffset until;
    private int refusals;

    /// <summary>A secret that is one: an empty one is a mistake on this side, and presenting it would be a failed sign-in at the source.</summary>
    public static string Given(string secret) => string.IsNullOrEmpty(secret)
        ? throw new SourceFailureException(SourceFailureKind.Refused, "The account's secret is empty, so it was not presented.")
        : secret;

    public void ThrowIfResting()
    {
        lock (gate)
        {
            if (until - time.GetUtcNow() is var left && left > TimeSpan.Zero)
            {
                throw Failure(kind, null, left);
            }
        }
    }

    /// <summary>Begins a rest, no shorter than the source <paramref name="asked"/> for.</summary>
    /// <returns>The failure to throw.</returns>
    public SourceFailureException Refuse(SourceFailureKind why, HttpStatusCode? status, TimeSpan? asked)
    {
        lock (gate)
        {
            // those that were refused together with the one that began the rest are the same refusal
            if (until - time.GetUtcNow() is var left && left > TimeSpan.Zero)
            {
                return Failure(kind, status, left);
            }

            // a refusal long after the last one is not one more in a row
            refusals = time.GetUtcNow() - until > rest.Longest ? 0 : refusals;
            var doubled = rest.First * Math.Pow(2, Math.Min(refusals++, 20));
            var wait = doubled < rest.Longest ? doubled : rest.Longest;
            wait = asked > wait ? asked.Value : wait;
            (kind, until) = (why, time.GetUtcNow() + wait);
            return Failure(why, status, wait);
        }
    }

    public void LetIn()
    {
        lock (gate)
        {
            refusals = 0;
        }
    }

    private static SourceFailureException Failure(SourceFailureKind kind, HttpStatusCode? status, TimeSpan left) => new(
        kind,
        kind is SourceFailureKind.Limited
            ? "The source asked for fewer sign-ins; it is not asked again for a while."
            : "The source refused the account; it is not presented again for a while.")
    {
        Status = status,
        RetryAfter = left,
    };
}
