using System.Net;
using System.Text;
using System.Web;
using SourceConnector.Http;
using Xunit;

namespace SourceConnector.Tests;

public sealed class HttpAccountTests : IDisposable
{
    private readonly Clock clock = new();
    private readonly TokenEndpoint endpoint = new();
    private readonly HttpClient http;

    public HttpAccountTests() => http = new HttpClient(endpoint, disposeHandler: false);

    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    public void Dispose()
    {
        http.Dispose();
        endpoint.Dispose();
    }

    [Fact]
    public async Task A_password_and_a_key_are_sent_as_their_schemes_say()
    {
        var basic = await HttpAccount.Basic("jo", _ => ValueTask.FromResult("p:ü")).AuthorizeAsync(null, Cancel);
        var bearer = await HttpAccount.Bearer(_ => ValueTask.FromResult("key")).AuthorizeAsync(null, Cancel);

        Assert.Equal(("Basic", "jo:p:ü"), (basic.Scheme, Encoding.UTF8.GetString(Convert.FromBase64String(basic.Parameter!))));
        Assert.Equal("Bearer key", bearer.ToString());
        Assert.Throws<ArgumentException>(() => HttpAccount.Basic("jo:e", _ => ValueTask.FromResult("p")));
    }

    [Fact]
    public async Task A_refused_key_rests_longer_each_time_and_not_for_ever()
    {
        var account = HttpAccount.Bearer(_ => ValueTask.FromResult("key"), time: clock);

        foreach (var seconds in new[] { 30, 60, 120, 240, 480, 900, 900 })
        {
            var sent = await account.AuthorizeAsync(null, Cancel);
            Assert.Equal(TimeSpan.FromSeconds(seconds), (await RefusedAsync(account, sent)).RetryAfter);

            clock.Now += TimeSpan.FromSeconds(seconds - 1);
            Assert.Equal(TimeSpan.FromSeconds(1), (await RefusedAsync(account, null)).RetryAfter);
            clock.Now += TimeSpan.FromSeconds(1);
        }

        clock.Now += TimeSpan.FromHours(1);
        Assert.Equal(TimeSpan.FromSeconds(30), (await RefusedAsync(account, await account.AuthorizeAsync(null, Cancel))).RetryAfter);
    }

    [Fact]
    public async Task A_key_that_was_changed_meanwhile_has_not_been_refused()
    {
        var key = "old";
        var account = HttpAccount.Bearer(_ => ValueTask.FromResult(key), time: clock);
        var sent = await account.AuthorizeAsync(null, Cancel);
        key = "new";

        Assert.Equal("new", (await account.AuthorizeAsync(sent, Cancel)).Parameter);
    }

    [Fact]
    public async Task A_token_is_asked_for_once_until_shortly_before_it_expires()
    {
        var account = Token();

        var tokens = await Task.WhenAll(Enumerable.Range(0, 10).Select(_ => account.AuthorizeAsync(null, Cancel).AsTask()));
        Assert.Equal(["t1"], tokens.Select(t => t.Parameter).Distinct());

        clock.Now += TimeSpan.FromMinutes(58);
        Assert.Equal("t1", (await account.AuthorizeAsync(null, Cancel)).Parameter);
        clock.Now += TimeSpan.FromMinutes(1);
        Assert.Equal("t2", (await account.AuthorizeAsync(null, Cancel)).Parameter);
    }

    [Fact]
    public async Task Reads_refused_with_one_token_share_the_next()
    {
        var account = Token();
        var first = await account.AuthorizeAsync(null, Cancel);

        var next = await Task.WhenAll(Enumerable.Range(0, 5).Select(_ => account.AuthorizeAsync(first, Cancel).AsTask()));

        Assert.Equal(["t2"], next.Select(t => t.Parameter).Distinct());
    }

    [Fact]
    public async Task A_token_that_replaced_a_refused_one_and_is_refused_at_once_is_not_replaced_again()
    {
        var account = Token();
        var second = await account.AuthorizeAsync(await account.AuthorizeAsync(null, Cancel), Cancel);

        // a read that began late has the second token as its first, and is the first to hear that it is refused
        Assert.Equal(second, await account.AuthorizeAsync(null, Cancel));
        Assert.Equal(TimeSpan.FromSeconds(30), (await RefusedAsync(account, second)).RetryAfter);
        Assert.Equal(2, endpoint.Asked.Count);

        clock.Now += TimeSpan.FromSeconds(30);
        Assert.Equal("t3", (await account.AuthorizeAsync(null, Cancel)).Parameter);
    }

    [Fact]
    public async Task A_token_that_replaced_a_refused_one_and_is_withdrawn_later_is_replaced()
    {
        var account = Token();
        var second = await account.AuthorizeAsync(await account.AuthorizeAsync(null, Cancel), Cancel);

        clock.Now += TimeSpan.FromMinutes(5);

        Assert.Equal("t3", (await account.AuthorizeAsync(second, Cancel)).Parameter);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("api://source/.default")]
    public async Task What_the_token_is_for_is_said_when_it_is_known(string? scope)
    {
        await Token(scope).AuthorizeAsync(null, Cancel);

        var form = HttpUtility.ParseQueryString(Assert.Single(endpoint.Asked));
        Assert.Equal(("client_credentials", "id", "s&cret", scope), (form["grant_type"], form["client_id"], form["client_secret"], form["scope"]));
    }

    [Theory]
    [InlineData(HttpStatusCode.BadRequest, SourceFailureKind.Refused, true)]
    [InlineData(HttpStatusCode.Unauthorized, SourceFailureKind.Refused, true)]
    [InlineData(HttpStatusCode.TooManyRequests, SourceFailureKind.Limited, true)]
    [InlineData(HttpStatusCode.ServiceUnavailable, SourceFailureKind.Down, false)]
    public async Task A_refused_account_is_left_alone_and_a_broken_endpoint_is_asked_again(HttpStatusCode status, SourceFailureKind kind, bool rests)
    {
        endpoint.Status = status;
        var account = Token();

        var failure = await RefusedAsync(account, null, kind);
        Assert.DoesNotContain("s&cret", failure.ToString(), StringComparison.Ordinal);
        await RefusedAsync(account, null, kind);
        Assert.Equal(rests ? 1 : 2, endpoint.Asked.Count);

        endpoint.Status = HttpStatusCode.OK;
        clock.Now += TimeSpan.FromSeconds(30);
        Assert.NotNull(await account.AuthorizeAsync(null, Cancel));
    }

    [Fact]
    public async Task An_empty_secret_is_not_presented_and_the_account_does_not_rest_for_it()
    {
        var secret = "";
        var account = new ClientCredentials(http, new Uri("http://localhost/token"), "id", _ => ValueTask.FromResult(secret), time: clock);

        await RefusedAsync(account, null);
        await RefusedAsync(HttpAccount.Bearer(_ => ValueTask.FromResult("")), null);
        Assert.Empty(endpoint.Asked);

        secret = "s&cret";
        Assert.NotNull(await account.AuthorizeAsync(null, Cancel));
    }

    private static async Task<SourceFailureException> RefusedAsync(
        HttpAccount account, System.Net.Http.Headers.AuthenticationHeaderValue? sent, SourceFailureKind kind = SourceFailureKind.Refused)
    {
        var failure = await Assert.ThrowsAsync<SourceFailureException>(() => account.AuthorizeAsync(sent, Cancel).AsTask());
        Assert.Equal(kind, failure.Kind);
        return failure;
    }

    private ClientCredentials Token(string? scope = null) => new(http, new Uri("http://localhost/token"), "id", _ => ValueTask.FromResult("s&cret"), scope, time: clock);

    private sealed class Clock : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);

        public override DateTimeOffset GetUtcNow() => Now;
    }

    private sealed class TokenEndpoint : HttpMessageHandler
    {
        public List<string> Asked { get; } = [];

        public HttpStatusCode Status { get; set; } = HttpStatusCode.OK;

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Asked.Add(await request.Content!.ReadAsStringAsync(cancellationToken));
            return new HttpResponseMessage(Status) { Content = new StringContent($$"""{"access_token":"t{{Asked.Count}}","expires_in":3600}""") };
        }
    }
}
