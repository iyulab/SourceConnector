using System.Net;
using SourceConnector.Http;
using Xunit;

namespace SourceConnector.OData.Tests;

public sealed class ODataSourceTests : IDisposable
{
    private static readonly DateTimeOffset T0 = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
    private static readonly SourceRead Orders = new("Orders", ["Title"]);
    private static readonly SourceRead Followed = Orders with { Follow = true };

    private readonly FakeODataService service = new();
    private readonly HttpClient http;

    public ODataSourceTests() => http = service.Client();

    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    public void Dispose()
    {
        http.Dispose();
        service.Dispose();
    }

    [Fact]
    public async Task A_set_is_read_to_its_end_even_when_the_source_answers_with_less_than_was_asked()
    {
        Fill(7);
        service.Cap = 2;

        Assert.Equal(["k0", "k1", "k2", "k3", "k4", "k5", "k6"], await KeysAsync(Source(pageSize: 5).ReadAsync(Orders, Cancel)));
    }

    [Fact]
    public async Task A_row_deleted_while_reading_does_not_hide_another()
    {
        Fill(6);
        service.BeforeRows = answer =>
        {
            if (answer == 2)
            {
                service.Orders.Delete("k0");
            }

            return null;
        };

        Assert.Equal(["k0", "k1", "k2", "k3", "k4", "k5"], await KeysAsync(Source(pageSize: 2).ReadAsync(Orders, Cancel)));
    }

    [Fact]
    public async Task Rows_with_a_key_of_several_columns_are_each_read_once()
    {
        foreach (var (order, no) in new[] { ("a", 1), ("a", 2), ("a", 10), ("b", 1), ("c", 1), ("c", 2) })
        {
            service.Lines.Put(order, no, "item");
        }

        Assert.Equal(["a, 1", "a, 2", "a, 10", "b, 1", "c, 1", "c, 2"], await KeysAsync(Source(pageSize: 1).ReadAsync(new("Lines", ["Item"]), Cancel)));
    }

    [Fact]
    public async Task Rows_that_share_a_key_of_the_callers_are_all_given_and_those_without_it_are_not()
    {
        service.Orders.Put("k1", "same");
        service.Orders.Put("k2", "same");
        service.Orders.Put("k3");
        service.Orders.Put("k4", "other");

        var rows = await RowsAsync(Source(pageSize: 1).ReadAsync(new("Orders", ["Id"]) { Key = ["Title"] }, Cancel));

        Assert.Equal([("other", "k4"), ("same", "k1"), ("same", "k2")], rows.Select(r => (r.Key.ToString(), r.Text("Id")!)));
    }

    [Fact]
    public async Task Changes_are_read_from_a_time_on_across_pages_that_share_one_stamp()
    {
        Fill(5);
        var stamp = T0.AddHours(1).AddTicks(1_234_560);
        foreach (var id in new[] { "k1", "k2", "k3" })
        {
            service.Orders.Put(id, "changed", stamp);
        }

        Assert.Equal(["k1", "k2", "k3"], await KeysAsync(Source(pageSize: 1).ReadAsync(Orders with { Where = [SourceCondition.AtLeast("UpdatedAt", stamp)] }, Cancel)));
    }

    [Fact]
    public async Task The_newest_value_is_given_as_the_source_writes_it_and_begins_the_next_read()
    {
        Fill(3);
        service.Orders.Put("k9", "no stamp");
        service.Clock = () => T0.AddDays(1);
        var source = Source();

        var newest = await source.ReadNewestAsync("Orders", "UpdatedAt", cancellationToken: Cancel);

        Assert.Equal(T0.AddDays(1), newest.AnsweredAt);
        Assert.Equal(["k2"], await KeysAsync(source.ReadAsync(Orders with { Where = [SourceCondition.AtLeast("UpdatedAt", newest.Value!)] }, Cancel)));
        Assert.Null((await source.ReadNewestAsync("Lines", "No", cancellationToken: Cancel)).Value);
        Assert.Equal("2026-01-01T00:00:00+00:00", (await source.ReadNewestAsync("Orders", "UpdatedAt", [SourceCondition.Equal("Id", "k0")], Cancel)).Value);
    }

    [Fact]
    public async Task A_value_names_a_row_to_the_letter_however_loosely_the_source_compares()
    {
        service.Orders.Put("k1", "ABC");
        service.Orders.Put("k2", "abc");
        service.Loose = true;

        Assert.Equal(["k2"], await KeysAsync(Source().ReadAsync(Orders with { Where = [SourceCondition.Equal("Title", "abc")] }, Cancel)));
    }

    [Theory]
    [InlineData(1)]
    [InlineData(500)]
    public async Task A_limit_counts_the_rows_given_and_not_those_the_source_matched_too_loosely(int pageSize)
    {
        service.Orders.Put("k1", "ABC");
        service.Orders.Put("k2", "abc");
        service.Orders.Put("k3", "abc");
        service.Loose = true;

        Assert.Equal(["k2"], await KeysAsync(Source(pageSize).ReadAsync(Orders with { Where = [SourceCondition.Equal("Title", "abc")], Limit = 1 }, Cancel)));
    }

    [Fact]
    public async Task Words_are_found_in_any_case_and_are_no_pattern()
    {
        service.Orders.Put("k1", "Main PUMP seal");
        service.Orders.Put("k2", "100% cotton, it's");
        service.Orders.Put("k3", "100 cotton");
        service.Orders.Put("k4");
        var source = Source();

        Assert.Equal(["k1"], await KeysAsync(source.ReadAsync(Orders with { Where = [SourceCondition.Contains("Title", "Pump")] }, Cancel)));
        Assert.Equal(["k2"], await KeysAsync(source.ReadAsync(Orders with { Where = [SourceCondition.Contains("Title", "0% COTTON, IT'S")] }, Cancel)));
    }

    [Fact]
    public async Task Every_condition_has_to_be_met()
    {
        service.Orders.Put("k1", "pump", null, 1);
        service.Orders.Put("k2", "pump", null, 2);
        service.Orders.Put("k3", "seal", null, 2);

        Assert.Equal(["k2"], await KeysAsync(Source().ReadAsync(Orders with { Where = [SourceCondition.Contains("Title", "pump"), SourceCondition.Equal("Priority", "2")] }, Cancel)));
    }

    [Fact]
    public async Task A_period_begins_with_its_first_moment_and_ends_before_or_with_its_last()
    {
        Fill(5);
        service.Orders.Put("k9", "no stamp");
        var (first, last) = (T0.AddMinutes(1), T0.AddMinutes(3));
        var source = Source(pageSize: 1);

        Assert.Equal(["k1", "k2"], await KeysAsync(source.ReadAsync(Orders with { Where = [SourceCondition.AtLeast("UpdatedAt", first), SourceCondition.Less("UpdatedAt", last)] }, Cancel)));
        Assert.Equal(["k1", "k2", "k3"], await KeysAsync(source.ReadAsync(Orders with { Where = [SourceCondition.AtLeast("UpdatedAt", first), SourceCondition.AtMost("UpdatedAt", last)] }, Cancel)));
    }

    [Fact]
    public async Task Alternatives_are_read_in_one_read_beside_what_every_row_has_to_meet()
    {
        service.Orders.Put("k1", "coat", T0, 1);
        service.Orders.Put("k2", "coat", T0.AddDays(40), 1);
        service.Orders.Put("k3", "coat", null, 1);
        service.Orders.Put("k4", "coat", null, 2);
        service.Orders.Put("k5", "seal", null, 1);
        var open = SourceFilter.Any(SourceCondition.Empty("UpdatedAt"), SourceCondition.AtLeast("UpdatedAt", T0.AddDays(30)));

        Assert.Equal(["k2", "k3"], await KeysAsync(Source(pageSize: 1).ReadAsync(Orders with { Where = [SourceCondition.Equal("Title", "coat"), open, SourceCondition.Equal("Priority", "1")] }, Cancel)));
        Assert.Equal(["k1", "k4"], await KeysAsync(Source(pageSize: 1).ReadAsync(
            Orders with { Where = [SourceFilter.Any(SourceCondition.Equal("Id", "k1"), SourceFilter.All(SourceCondition.Empty("UpdatedAt"), SourceCondition.Equal("Priority", "2")))] }, Cancel)));
        Assert.Equal("2026-02-10T00:00:00+00:00", (await Source().ReadNewestAsync("Orders", "UpdatedAt", [open], Cancel)).Value);
    }

    [Fact]
    public async Task Of_alternatives_that_name_values_each_is_meant_to_the_letter()
    {
        service.Orders.Put("k1", "ABC");
        service.Orders.Put("k2", "abc");
        service.Orders.Put("k3", "DEF");
        service.Loose = true;

        Assert.Equal(["k2", "k3"], await KeysAsync(Source().ReadAsync(Orders with { Where = [SourceFilter.Any(SourceCondition.Equal("Title", "abc"), SourceCondition.Equal("Title", "DEF"))] }, Cancel)));
    }

    [Fact]
    public async Task A_key_of_the_callers_that_an_alternative_lets_be_empty_still_keys_no_row()
    {
        service.Orders.Put("k1", "coat", null, 1);
        service.Orders.Put("k2", null, null, 1);

        var rows = await RowsAsync(Source().ReadAsync(
            new("Orders", ["Id"]) { Key = ["Title"], Where = [SourceFilter.Any(SourceCondition.Equal("Title", "coat"), SourceCondition.Equal("Priority", "1"))] }, Cancel));

        Assert.Equal(["k1"], rows.Select(r => r.Text("Id")));
    }

    [Fact]
    public async Task Alternatives_that_do_not_all_name_values_are_read_until_a_page_is_empty()
    {
        Fill(3);
        service.Cap = 2;
        SourceFilter named = SourceCondition.Equal("Id", "k0"), from = SourceCondition.AtLeast("UpdatedAt", T0);

        Assert.Equal(["k0", "k1", "k2"], await KeysAsync(Source(pageSize: 5).ReadAsync(Orders with { Where = [SourceFilter.Any(named, from)] }, Cancel)));
    }

    [Theory]
    [InlineData("Priority", SourceComparison.Equal, "1 or 1 eq 1", SourceFailureKind.ValueDoesNotFit)]
    [InlineData("Status", SourceComparison.Equal, "lost", SourceFailureKind.ValueDoesNotFit)]
    [InlineData("Priority", SourceComparison.Contains, "1", SourceFailureKind.NotComparable)]
    [InlineData("Status", SourceComparison.Contains, "lost", SourceFailureKind.NotComparable)]
    [InlineData("Tags", SourceComparison.Equal, "a", SourceFailureKind.NotComparable)]
    [InlineData("Tags", SourceComparison.AtLeast, "a", SourceFailureKind.NotComparable)]
    [InlineData("Urgent", SourceComparison.AtLeast, "true", SourceFailureKind.NotComparable)]
    [InlineData("Urgent", SourceComparison.AtMost, "true", SourceFailureKind.NotComparable)]
    [InlineData("Tags", SourceComparison.Less, "a", SourceFailureKind.NotComparable)]
    [InlineData("Priority", SourceComparison.Less, "1 or 1 eq 1", SourceFailureKind.ValueDoesNotFit)]
    public async Task A_value_that_does_not_fit_is_told_from_a_column_no_value_fits_and_neither_is_sent(
        string column, SourceComparison comparison, string value, SourceFailureKind kind)
    {
        var failure = await Assert.ThrowsAsync<SourceFailureException>(() => KeysAsync(Source().ReadAsync(Orders with { Where = [new SourceCondition(column, comparison, value)] }, Cancel)));

        var inside = await Assert.ThrowsAsync<SourceFailureException>(() =>
            KeysAsync(Source().ReadAsync(Orders with { Where = [SourceFilter.Any(SourceCondition.Equal("Id", "k1"), new SourceCondition(column, comparison, value))] }, Cancel)));

        Assert.All([failure, inside], f => Assert.Equal((kind, column), (f.Kind, f.Subject)));
        Assert.All(service.Requests, r => Assert.Equal("/odata/$metadata", r));
    }

    [Fact]
    public async Task A_column_that_cannot_be_ordered_by_neither_keys_a_read_nor_has_a_newest_value()
    {
        var keyed = await Assert.ThrowsAsync<SourceFailureException>(() => KeysAsync(Source().ReadAsync(Orders with { Key = ["Tags"] }, Cancel)));
        var newest = await Assert.ThrowsAsync<SourceFailureException>(() => Source().ReadNewestAsync("Orders", "Tags", cancellationToken: Cancel));

        Assert.All([keyed, newest], f => Assert.Equal((SourceFailureKind.NotComparable, "Tags"), (f.Kind, f.Subject)));
        Assert.All(service.Requests, r => Assert.Equal("/odata/$metadata", r));
    }

    [Fact]
    public async Task Rows_that_hold_nothing_in_a_column_are_found()
    {
        Fill(3);
        service.Orders.Put("k8", "no stamp");
        service.Orders.Put("k9", "no stamp");

        Assert.Equal(["k8", "k9"], await KeysAsync(Source(pageSize: 1).ReadAsync(Orders with { Where = [SourceCondition.Empty("UpdatedAt")] }, Cancel)));
        Assert.Equal(["k8"], await KeysAsync(Source().ReadAsync(Orders with { Where = [SourceCondition.Empty("UpdatedAt")], Limit = 1 }, Cancel)));
        Assert.Contains("$top=1&", service.Requests[^1], StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_look_up_with_a_limit_asks_for_no_more_than_that_and_goes_on_by_whole_pages_when_not_all_was_meant()
    {
        service.Orders.Put("k1", "ABC");
        service.Orders.Put("k2", "abc");
        service.Orders.Put("k3", "abc");
        service.Loose = true;

        Assert.Equal(["k2", "k3"], await KeysAsync(Source(pageSize: 5).ReadAsync(Orders with { Where = [SourceCondition.Equal("Title", "abc")], Limit = 2 }, Cancel)));
        Assert.Equal(["2", "5"], service.Requests.Where(r => r.Contains("$top=", StringComparison.Ordinal)).Select(r => r.Split("$top=")[1].Split('&')[0]));
    }

    [Theory]
    [InlineData(0, 0)]
    [InlineData(3, 2)]
    [InlineData(9, 3)]
    public async Task A_limit_ends_the_read_without_asking_for_more_than_it(int limit, int asked)
    {
        Fill(5);

        Assert.Equal(Math.Min(limit, 5), (await KeysAsync(Source(pageSize: 2).ReadAsync(Orders with { Limit = limit }, Cancel))).Count);
        Assert.Equal(asked + (limit > 5 ? 1 : 0), service.Prefers.Count);
    }

    [Fact]
    public async Task Only_what_is_named_is_asked_for_and_given()
    {
        service.Orders.Put("k1", "t", T0, 7);

        var row = Assert.Single(await RowsAsync(Source().ReadAsync(new("Orders", ["Priority", "Status"]), Cancel)));

        Assert.All(service.Requests.Skip(1), r => Assert.Equal("$select=Id,Priority,Status", r.Split('?')[1].Split('&')[0]));
        Assert.Equal(["Priority", "Status"], row.Values.Keys);
        Assert.Equal("7", row.Text("Priority"));
        Assert.Null(row.Text("Status"));
    }

    [Fact]
    public async Task A_quote_in_a_text_key_stays_inside_the_literal()
    {
        service.Orders.Put("a' or 'b", "t");
        service.Orders.Put("c", "t");

        Assert.Equal(["a' or 'b", "c"], await KeysAsync(Source(pageSize: 1).ReadAsync(Orders, Cancel)));
        Assert.Contains(service.Requests, r => r.Contains("Id gt 'a'' or ''b'", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("""{"value":[],"@odata.nextLink":"x"}""")]
    [InlineData("""{"value":[],"@nextLink":"x"}""")]
    [InlineData("""{"value":[{"Id":"a","Title":"t"}]}""")] // the same row again and again: the filter is ignored
    [InlineData("""{"value":[{"Id":"a"}]}""")]
    [InlineData("""{"value":[{"Id":null,"Title":"t"}]}""")]
    [InlineData("""{"error":"x"}""")]
    [InlineData("""{"value":[],"error":{"code":"x"}}""")]
    [InlineData("""{"value":[],"@odata.error":{"code":"x"}}""")]
    [InlineData("<html>")]
    public async Task An_answer_nothing_may_be_concluded_from_is_not_an_end(string answer)
    {
        service.BeforeRows = _ => FakeODataService.Json(answer);

        await FailsAsync(SourceFailureKind.Unexpected);
    }

    [Theory]
    [InlineData(HttpStatusCode.Forbidden, SourceFailureKind.Refused)]
    [InlineData(HttpStatusCode.TooManyRequests, SourceFailureKind.Limited)]
    [InlineData(HttpStatusCode.BadGateway, SourceFailureKind.Down)]
    [InlineData(HttpStatusCode.NotFound, SourceFailureKind.Unexpected)]
    [InlineData(HttpStatusCode.Redirect, SourceFailureKind.Unexpected)]
    public async Task Ways_of_not_answering_are_told_apart(HttpStatusCode status, SourceFailureKind kind)
    {
        service.BeforeRows = _ => new HttpResponseMessage(status);

        await FailsAsync(kind);
    }

    [Fact]
    public async Task A_lost_connection_is_the_source_being_down()
    {
        service.BeforeRows = _ => throw new HttpRequestException("gone");

        await FailsAsync(SourceFailureKind.Down);
    }

    [Fact]
    public async Task A_token_refused_early_is_renewed_once()
    {
        Fill(1);
        service.RequiredToken = "second";
        service.TokensToIssue.Enqueue("first");
        service.TokensToIssue.Enqueue("second");

        Assert.Equal(["k0"], await KeysAsync(Source(account: Token()).ReadAsync(Orders, Cancel)));
        Assert.Equal(2, service.Requests.Count(r => r == "/token"));
    }

    [Fact]
    public async Task A_token_withdrawn_again_and_again_after_it_was_let_in_is_renewed_each_time()
    {
        Fill(1);
        var source = Source(account: Token());
        foreach (var token in new[] { "first", "second", "third", "fourth" })
        {
            service.TokensToIssue.Enqueue(token);
            service.RequiredToken = token;
            Assert.Equal(["k0"], await KeysAsync(source.ReadAsync(Orders, Cancel)));
        }

        Assert.Equal(4, service.Requests.Count(r => r == "/token"));
    }

    [Fact]
    public async Task A_second_refusal_is_a_refusal()
    {
        service.RequiredToken = "never";
        service.TokensToIssue.Enqueue("first");
        service.TokensToIssue.Enqueue("second");

        await FailsAsync(SourceFailureKind.Refused, Token());
    }

    [Theory]
    [InlineData("same", "same")]
    [InlineData("first", "second")]
    public async Task An_account_that_gets_tokens_the_service_refuses_is_left_alone_for_longer_each_time(string first, string second)
    {
        service.RequiredToken = "right";
        var clock = new Clock();
        var source = Source(account: new ClientCredentials(http, new Uri("http://localhost/token"), "id", _ => ValueTask.FromResult("secret"), time: clock));
        foreach (var token in new[] { first, second, first, second, "right" })
        {
            service.TokensToIssue.Enqueue(token);
        }

        for (var cycle = 1; cycle <= 2; cycle++)
        {
            var failures = await Task.WhenAll(Enumerable.Range(0, 5).Select(_ => Assert.ThrowsAsync<SourceFailureException>(() => source.DescribeAsync("Orders", cancellationToken: Cancel))));

            Assert.All(failures, f => Assert.Equal((SourceFailureKind.Refused, TimeSpan.FromSeconds(30 * cycle)), (f.Kind, f.RetryAfter)));
            Assert.Equal(2 * cycle, service.Requests.Count(r => r == "/token"));
            clock.Now += TimeSpan.FromSeconds(30 * cycle);
        }

        Assert.Equal("Orders", (await source.DescribeAsync("Orders", cancellationToken: Cancel)).Name);
    }

    [Fact]
    public async Task Reads_that_begin_together_present_a_refused_account_once()
    {
        var source = Source(account: Token());

        await Task.WhenAll(Enumerable.Range(0, 11).Select(_ => Assert.ThrowsAsync<SourceFailureException>(() => source.DescribeAsync("Orders", cancellationToken: Cancel))));

        Assert.Equal(["/token"], service.Requests);
    }

    [Fact]
    public async Task Reads_that_begin_together_present_a_wrong_key_once_and_a_changed_one_once_more()
    {
        service.RequiredToken = "right";
        var (key, clock) = ("wrong", new Clock());
        var source = Source(account: HttpAccount.Bearer(_ => ValueTask.FromResult(key), time: clock));

        async Task<int> PresentedAsync()
        {
            var before = service.Requests.Count;
            var failures = await Task.WhenAll(Enumerable.Range(0, 11).Select(_ => Assert.ThrowsAsync<SourceFailureException>(() => source.DescribeAsync("Orders", cancellationToken: Cancel))));
            Assert.All(failures, f => Assert.Equal(SourceFailureKind.Refused, f.Kind));
            return service.Requests.Count - before;
        }

        Assert.Equal(1, await PresentedAsync());
        clock.Now += TimeSpan.FromSeconds(30);
        key = "right";
        await Task.WhenAll(Enumerable.Range(0, 11).Select(_ => source.DescribeAsync("Orders", cancellationToken: Cancel)));

        // one that was let in says nothing of the one that took its place
        key = "mistyped";
        Assert.Equal(1, await PresentedAsync());
    }

    [Fact]
    public async Task A_key_the_service_refuses_is_known_at_sign_in_and_not_presented_again()
    {
        service.RequiredToken = "right";
        var wrong = Source(account: HttpAccount.Bearer(_ => ValueTask.FromResult("wrong")));

        Assert.Equal(SourceFailureKind.Refused, (await Assert.ThrowsAsync<SourceFailureException>(() => wrong.SignInAsync(Cancel))).Kind);
        await Assert.ThrowsAsync<SourceFailureException>(() => wrong.SignInAsync(Cancel));
        Assert.Single(service.Requests);

        await Source(account: HttpAccount.Bearer(_ => ValueTask.FromResult("right"))).SignInAsync(Cancel);
    }

    [Fact]
    public async Task A_set_is_described_as_the_service_declares_it()
    {
        var source = Source();

        var set = await source.DescribeAsync("Orders", cancellationToken: Cancel);

        Assert.Equal(["Lines", "Orders"], await source.ListSetsAsync(Cancel));
        Assert.Equal(["Id"], set.Key);
        Assert.Equal(["Order", "No"], (await source.DescribeAsync("Lines", cancellationToken: Cancel)).Key);
        Assert.Equal(new SourceColumn("UpdatedAt", SourceType.Timestamp, "Edm.DateTimeOffset"), set.Columns["UpdatedAt"]);
        Assert.Equal(
            [SourceType.Text, SourceType.WholeNumber, SourceType.Choice, SourceType.Other],
            new[] { "Title", "Priority", "Status", "Tags" }.Select(c => set.Columns[c].Type));
    }

    [Fact]
    public async Task A_description_is_asked_for_now_unless_an_older_one_will_do()
    {
        var clock = new Clock();
        var source = new ODataSource(http, new Uri(FakeODataService.Root), time: clock);
        var minute = TimeSpan.FromMinutes(1);

        await source.DescribeAsync("Orders", minute, Cancel);
        clock.Now += TimeSpan.FromSeconds(59);
        await source.DescribeAsync("Orders", minute, Cancel);
        Assert.Single(service.Requests);

        await source.DescribeAsync("Orders", cancellationToken: Cancel);
        clock.Now += minute;
        await source.DescribeAsync("Orders", minute, Cancel);
        Assert.Equal(3, service.Requests.Count);

        await Assert.ThrowsAsync<SourceFailureException>(() => source.DescribeAsync("Lost", minute, Cancel));
        Assert.Equal(4, service.Requests.Count);
    }

    [Theory]
    [InlineData("Order", "Title", "Order")]
    [InlineData("Orders", "Titel", "Titel")]
    public async Task What_the_source_does_not_have_is_named(string set, string column, string subject)
    {
        var failure = await Assert.ThrowsAsync<SourceFailureException>(() => KeysAsync(Source().ReadAsync(new(set, [column]), Cancel)));

        Assert.Equal((SourceFailureKind.Undeclared, subject), (failure.Kind, failure.Subject));
    }

    [Fact]
    public async Task The_metadata_is_read_again_for_a_name_it_did_not_hold_but_not_for_every_one()
    {
        var clock = new Clock();
        var source = new ODataSource(http, new Uri(FakeODataService.Root), time: clock);
        var read = new SourceRead("Orders", ["Added"]);
        await KeysAsync(source.ReadAsync(Orders, Cancel));
        service.Orders.Columns["Added"] = "Edm.String";

        await Assert.ThrowsAsync<SourceFailureException>(() => KeysAsync(source.ReadAsync(read, Cancel)));
        Assert.Single(service.Requests, r => r == "/odata/$metadata");

        clock.Now += TimeSpan.FromMinutes(2);
        Assert.Empty(await KeysAsync(source.ReadAsync(read, Cancel)));
        Assert.Equal(2, service.Requests.Count(r => r == "/odata/$metadata"));
    }

    [Fact]
    public async Task A_followed_set_is_read_by_the_services_own_pages_and_ends_with_where_its_changes_go_on_from()
    {
        Fill(5);
        service.Tracks = true;

        var pages = await PagesAsync(Source(pageSize: 2).ReadAsync(Followed, Cancel));

        Assert.Equal(["k0", "k1", "k2", "k3", "k4"], Keys(pages));
        Assert.All(pages[..^1], p => Assert.Null(p.Next));
        Assert.StartsWith("Orders?", pages[^1].Next);

        // only $select may go with a tracked read, and the service's pages carry on from where they are
        Assert.All(service.Requests, r => Assert.DoesNotContain("$orderby", r, StringComparison.Ordinal));
        Assert.All(service.Requests, r => Assert.DoesNotContain("$filter", r, StringComparison.Ordinal));
    }

    [Fact]
    public async Task What_changed_after_a_position_names_the_rows_that_left_and_how_far_the_source_caught_up()
    {
        Fill(5);
        service.Tracks = true;
        var source = Source(pageSize: 2);
        var position = (await PagesAsync(source.ReadAsync(Followed, Cancel)))[^1].Next!;
        service.Orders.Put("k1", "changed", T0.AddHours(1));
        service.Orders.Delete("k2");
        service.Orders.Delete("k3");
        service.CaughtUpTo = T0.AddHours(2);

        var pages = await PagesAsync(source.ReadAfterAsync(Followed, position, Cancel));

        Assert.Equal("changed", pages.SelectMany(p => p.Rows).Single().Text("Title"));
        Assert.Equal(["k2", "k3"], pages.SelectMany(p => p.Removed).Select(k => k.ToString()));
        Assert.Equal(T0.AddHours(2), pages[^1].CaughtUpTo);
        Assert.NotEqual(position, pages[^1].Next);
        Assert.Empty(await KeysAsync(source.ReadAfterAsync(Followed, pages[^1].Next!, Cancel)));
    }

    [Theory]
    [InlineData(DeltaWriting.PrefixedRemoved)]
    [InlineData(DeltaWriting.V40)]
    [InlineData(DeltaWriting.V401)]
    [InlineData(DeltaWriting.V401IdOnly)]
    public async Task A_delta_is_read_whichever_way_OData_4_lets_it_be_written(DeltaWriting writing)
    {
        const string awkward = "k9 (it's)/Orders('x')%2F+ü, a=b";
        service.Orders.Put("k1", "t");
        service.Orders.Put(awkward, "t");
        service.Lines.Put(awkward, 3, "t");
        service.Tracks = true;
        service.Writing = writing;
        var source = Source();
        var lines = new SourceRead("Lines", ["Item"]) { Follow = true };
        var (ofOrders, ofLines) = ((await PagesAsync(source.ReadAsync(Followed, Cancel)))[^1].Next!, (await PagesAsync(source.ReadAsync(lines, Cancel)))[^1].Next!);
        service.Orders.Put("k1", "changed");
        service.Orders.Delete(awkward);
        service.Lines.Delete(awkward, "3");

        var pages = await PagesAsync(source.ReadAfterAsync(Followed, ofOrders, Cancel));

        Assert.Equal(["k1"], Keys(pages));
        Assert.Equal([new SourceKey(awkward)], pages.SelectMany(p => p.Removed));
        Assert.Equal([new SourceKey(awkward, "3")], (await PagesAsync(source.ReadAfterAsync(lines, ofLines, Cancel))).SelectMany(p => p.Removed));
    }

    [Theory]
    [InlineData("""{"@odata.context":"#Orders/$deletedEntity","id":"Orders(Id='k1')"}""", "k1")]
    // a 4.0 deleted entity's id is a URL, also where the key is a column of that very name
    [InlineData("""{"@context":"#Orders/$deletedEntity","id":"Orders('k1')","Id":"no key"}""", "k1")]
    [InlineData("""{"@context":"#Others/$deletedEntity","id":"Others('k1')"}""", null)]
    [InlineData("""{"@context":"#Orders/$deletedEntity","id":"urn:row:k1"}""", null)]
    [InlineData("""{"@context":"#Orders/$deletedEntity","id":"k1"}""", null)]
    [InlineData("""{"@context":"#Orders/$deletedEntity","id":"Orders('it's')"}""", null)]
    [InlineData("""{"@context":"#Orders/$deletedEntity","id":"Orders(1)"}""", null)]
    [InlineData("""{"@context":"#Orders/$deletedEntity","id":"Orders('k1','k2')"}""", null)]
    [InlineData("""{"@context":"#Orders/$deletedEntity"}""", null)]
    [InlineData("""{"@removed":{}}""", null)]
    public async Task A_row_that_left_is_named_by_its_key_or_the_read_fails(string row, string? key)
    {
        service.BeforeRows = _ => FakeODataService.Json($$"""{"value":[{{row}}],"@odata.deltaLink":"Orders?$deltatoken=x"}""");

        var read = () => PagesAsync(Source().ReadAfterAsync(Followed, "Orders?$deltatoken=w", Cancel));

        if (key is null)
        {
            Assert.Equal(SourceFailureKind.Unexpected, (await Assert.ThrowsAsync<SourceFailureException>(read)).Kind);
        }
        else
        {
            Assert.Equal([new SourceKey(key)], (await read()).SelectMany(p => p.Removed));
        }
    }

    [Theory]
    [InlineData("Edm.Guid", "2e451703-c686-e711-80e5-00155db19e6d")]
    [InlineData("Edm.Int64", "42")]
    public async Task A_deleted_entity_whose_id_is_the_key_alone_is_read_where_its_type_says_so(string type, string id)
    {
        service.KeyOrdersBy(type);
        service.BeforeRows = _ => FakeODataService.Json($$"""{"value":[{"@odata.context":"#Orders/$deletedEntity","id":"{{id}}","reason":"deleted"}],"@odata.deltaLink":"Orders?$deltatoken=x"}""");

        Assert.Equal([new SourceKey(id)], (await PagesAsync(Source().ReadAfterAsync(Followed, "Orders?$deltatoken=w", Cancel))).SelectMany(p => p.Removed));
    }

    [Fact]
    public async Task A_page_of_changes_without_rows_may_go_on_but_not_to_itself()
    {
        service.BeforeRows = answer => FakeODataService.Json(answer == 1
            ? """{"value":[],"@odata.nextLink":"Orders?$skiptoken=a"}"""
            : """{"value":[],"@odata.deltaLink":"Orders?$deltatoken=b"}""");
        Assert.EndsWith("$deltatoken=b", (await PagesAsync(Source().ReadAfterAsync(Followed, "Orders?$deltatoken=a", Cancel)))[^1].Next);

        service.BeforeRows = _ => FakeODataService.Json("""{"value":[],"@odata.nextLink":"Orders?$skiptoken=a"}""");
        await Assert.ThrowsAsync<SourceFailureException>(() => PagesAsync(Source().ReadAfterAsync(Followed, "Orders?$deltatoken=a", Cancel)));
    }

    [Fact]
    public async Task Every_request_says_which_version_of_OData_it_can_be_answered_in()
    {
        Fill(1);

        await KeysAsync(Source().ReadAsync(Orders, Cancel));

        Assert.Equal(["4.0"], service.MaxVersions.Distinct());
    }

    [Fact]
    public async Task A_position_the_source_let_go_of_or_no_longer_reads_is_lost()
    {
        Fill(2);
        service.Tracks = true;
        var position = (await PagesAsync(Source().ReadAsync(Followed, Cancel)))[^1].Next!;
        var read = () => KeysAsync(Source().ReadAfterAsync(Followed, position, Cancel));
        service.Orders.Put("k0", "changed");

        service.Purged = service.Orders.Changes.Count;
        Assert.Equal(SourceFailureKind.PositionLost, (await Assert.ThrowsAsync<SourceFailureException>(read)).Kind);

        service.Purged = 0;
        service.Tracks = false;
        Assert.Equal(SourceFailureKind.PositionLost, (await Assert.ThrowsAsync<SourceFailureException>(read)).Kind);
    }

    [Fact]
    public async Task A_set_the_service_does_not_track_is_read_by_key_after_one_row_that_told_so()
    {
        Fill(3);

        var pages = await PagesAsync(Source(pageSize: 2).ReadAsync(Followed, Cancel));

        Assert.Equal(["k0", "k1", "k2"], Keys(pages));
        Assert.All(pages, p => Assert.Null(p.Next));
        Assert.Contains("maxpagesize=1", service.Prefers[0]);
        Assert.Equal([2, 1], pages.Select(p => p.Requests));
    }

    [Fact]
    public async Task A_part_of_a_set_is_not_followed()
    {
        service.Tracks = true;

        await Assert.ThrowsAsync<ArgumentException>(() => KeysAsync(Source().ReadAsync(Followed with { Where = [SourceCondition.Equal("Title", "t")] }, Cancel)));
        await Assert.ThrowsAsync<ArgumentException>(() => KeysAsync(Source().ReadAsync(Followed with { Limit = 1 }, Cancel)));
        await KeysAsync(Source().ReadAsync(Orders, Cancel));
        Assert.DoesNotContain(service.Prefers, p => p.Contains("track-changes", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_link_that_leads_outside_the_service_is_not_followed()
    {
        service.BeforeRows = _ =>
        {
            var answer = FakeODataService.Json("""{"value":[{"Id":"k0","Title":"t"}],"@odata.nextLink":"http://elsewhere/odata/Orders?$deltatoken=x"}""");
            answer.Headers.Add("Preference-Applied", "odata.track-changes");
            return answer;
        };

        var failure = await Assert.ThrowsAsync<SourceFailureException>(() => KeysAsync(Source().ReadAsync(Followed, Cancel)));

        Assert.Equal(SourceFailureKind.Unexpected, failure.Kind);
        Assert.Single(service.Prefers);
    }

    [Fact]
    public async Task An_answer_that_did_not_apply_tracking_is_not_followed_wherever_it_links()
    {
        Fill(3);
        service.BeforeRows = answer => answer == 1 ? FakeODataService.Json("""{"value":[{"Id":"k0"}],"@odata.nextLink":"http://elsewhere/odata/Orders?$skip=1"}""") : null;

        Assert.Equal(["k0", "k1", "k2"], await KeysAsync(Source().ReadAsync(Followed, Cancel)));
    }

    [Theory]
    [InlineData("/odata")]
    [InlineData("http://user:secret@localhost/odata")]
    [InlineData("http://localhost/odata?key=secret")]
    public void A_service_root_that_is_none_or_holds_a_credential_is_refused(string root) =>
        Assert.Throws<ArgumentException>(() => new ODataSource(http, new Uri(root, UriKind.RelativeOrAbsolute)));

    private static async Task<List<SourcePage>> PagesAsync(IAsyncEnumerable<SourcePage> pages) => await pages.ToListAsync(Cancel);

    private static List<string> Keys(IEnumerable<SourcePage> pages) => [.. pages.SelectMany(p => p.Rows).Select(r => r.Key.ToString())];

    private static async Task<List<string>> KeysAsync(IAsyncEnumerable<SourcePage> pages) => Keys(await PagesAsync(pages));

    private static async Task<List<SourceRow>> RowsAsync(IAsyncEnumerable<SourcePage> pages) => [.. (await PagesAsync(pages)).SelectMany(p => p.Rows)];

    private void Fill(int count)
    {
        for (var i = 0; i < count; i++)
        {
            service.Orders.Put($"k{i}", "t", T0.AddMinutes(i));
        }
    }

    private ODataSource Source(int pageSize = 500, HttpAccount? account = null) => new(http, new Uri(FakeODataService.Root), account, pageSize);

    private ClientCredentials Token() => new(http, new Uri("http://localhost/token"), "id", _ => ValueTask.FromResult("secret"));

    private async Task FailsAsync(SourceFailureKind kind, HttpAccount? account = null) =>
        Assert.Equal(kind, (await Assert.ThrowsAsync<SourceFailureException>(() => KeysAsync(Source(account: account).ReadAsync(Orders, Cancel)))).Kind);

    private sealed class Clock : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = T0;

        public override DateTimeOffset GetUtcNow() => Now;
    }
}
