using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;

namespace SourceConnector.Http;

/// <summary>
/// Lets one request go ahead with a credential the source has not let in yet, and has the others wait for what it is answered: a wrong password is
/// then one failed sign-in, however many reads begin together.
/// </summary>
internal sealed class FirstAnswer
{
    private readonly Lock gate = new();

    // the credential holds the secret, which is not kept: what is remembered tells whether another is the same, and nothing else
    private readonly byte[] salt = RandomNumberGenerator.GetBytes(32);
    private byte[]? letIn;
    private TaskCompletionSource? ahead;

    /// <summary>
    /// Null when a request may go with <paramref name="credential"/>. One that is the first has a <paramref name="turn"/> to <see cref="End"/>.
    /// Otherwise the answer to wait for, after which the account is asked again; it fails when the source did not answer.
    /// </summary>
    public Task? Before(AuthenticationHeaderValue credential, out TaskCompletionSource? turn)
    {
        turn = null;
        var mark = Mark(credential);
        lock (gate)
        {
            if (letIn is not null && CryptographicOperations.FixedTimeEquals(letIn, mark))
            {
                return null;
            }

            if (ahead is not null)
            {
                return ahead.Task;
            }

            turn = ahead = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            return null;
        }
    }

    /// <summary>Lets those who wait go on, or fail as the first did when the source did not answer it.</summary>
    public void End(TaskCompletionSource turn, SourceFailureException? unanswered)
    {
        lock (gate)
        {
            ahead = null;
        }

        if (unanswered is null)
        {
            turn.SetResult();
        }
        else
        {
            turn.SetException(unanswered);

            // nobody may have waited
            _ = turn.Task.Exception;
        }
    }

    public void LetIn(AuthenticationHeaderValue credential)
    {
        var mark = Mark(credential);
        lock (gate)
        {
            letIn = mark;
        }
    }

    public void Refused()
    {
        lock (gate)
        {
            letIn = null;
        }
    }

    private byte[] Mark(AuthenticationHeaderValue credential) => HMACSHA256.HashData(salt, Encoding.UTF8.GetBytes(credential.ToString()));
}
