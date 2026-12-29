# SourceConnector

Reads whole sets of records out of business systems from .NET: a read is complete or it fails. Today it reads OData 4 services;
what a complete read asks of one is said [below](#what-an-odata-service-has-to-answer).

SourceConnector is a library, not a service. It runs in your process, keeps no copy and no state on disk, and asks a source for nothing but reads.

| Package | Reads |
|---|---|
| `SourceConnector` | The contract, and accounts and requests for sources read over HTTP |
| `SourceConnector.OData` | An OData 4 service, with change tracking where the service offers it |

A source gets a package of its own when no library reads it well enough already. For a relational database that is seldom so: its ADO.NET driver, or a
library such as linq2db over it, is the better start.

## Installing

```
dotnet add package SourceConnector.OData
```

The packages target .NET 10 and have no dependencies outside .NET.

## Reading a set

<!-- snippet: compile packages="SourceConnector.OData" -->
```csharp
using SourceConnector;
using SourceConnector.Http;
using SourceConnector.OData;

using var http = SourceHttp.CreateClient();
var account = HttpAccount.Basic("reader", _ => ValueTask.FromResult(Environment.GetEnvironmentVariable("SOURCE_PASSWORD")!));
ISource source = new ODataSource(http, new Uri("https://erp.example/odata/"), account);

var read = new SourceRead("Orders", ["Title", "Status", "UpdatedAt"])
{
    Where = [SourceCondition.Contains("Title", "pump"), SourceCondition.AtLeast("UpdatedAt", DateTimeOffset.UtcNow.AddDays(-7))],
};

await foreach (var page in source.ReadAsync(read))
{
    foreach (var row in page.Rows)
    {
        Console.WriteLine($"{row.Key}: {row.Text("Title")}");
    }
}
```

`Orders`, `Title` and the rest are the source's own names; the address is the service root, the one that `$metadata` is below. A service that asks for no
account is read without one: leave `account` out.

500 rows are asked for at a time. A service that allows fewer answers `400` to every read: give `ODataSource` a smaller `pageSize`.

`ListSetsAsync` and `DescribeAsync` tell what a source has: its sets, and the key, the columns and the types of each. Both
ask the source each time; `DescribeAsync` takes a `maxAge` for a caller that asks often.

## Conditions

| Condition | Rows it gives | Columns it takes |
|---|---|---|
| `Equal` | hold that value, to the letter | any but `Other` |
| `AtLeast` | hold that value or a greater one, in the source's order | any but `Other` and `Boolean` |
| `AtMost` | hold that value or a smaller one, in the source's order | any but `Other` and `Boolean` |
| `Less` | hold a smaller value, in the source's order | any but `Other` and `Boolean` |
| `Contains` | have those words in the text, letter case aside | `Text` |
| `Empty` | hold nothing | any |

`Other` is what `DescribeAsync` calls a structure, a collection, binary data, a duration or a place. A row that holds nothing in the column meets `Empty` alone. `Limit` ends a read after so many rows.

Every condition in `Where` has to be met. `SourceFilter.Any` makes alternatives of several, and `SourceFilter.All` puts some of them together
inside it. It is one read all the same: a row that moves from one alternative to another meanwhile is not lost between two.

<!-- snippet: compile packages="SourceConnector.OData" -->
```csharp
using SourceConnector;

var today = new DateTimeOffset(DateTime.UtcNow.Date, TimeSpan.Zero);

// finished last week
var lastWeek = new SourceRead("Orders", ["Title"])
{
    Where = [SourceCondition.AtLeast("FinishedAt", today.AddDays(-7)), SourceCondition.Less("FinishedAt", today)],
};

// not finished, or finished in the last 30 days
var recent = new SourceRead("Orders", ["Title"])
{
    Where = [SourceFilter.Any(SourceCondition.Empty("FinishedAt"), SourceCondition.AtLeast("FinishedAt", today.AddDays(-30)))],
};
```

## Following what changes

Some sources keep a record of what changed. Read the set once with `Follow`, keep the position the last page ends with, and go on from there.
Rows that were deleted are named too.

<!-- snippet: compile packages="SourceConnector.OData" -->
```csharp
using SourceConnector;
using SourceConnector.Http;
using SourceConnector.OData;

using var http = SourceHttp.CreateClient();
IFollowedSource source = new ODataSource(http, new Uri("https://erp.example/odata/"));
var read = new SourceRead("Orders", ["Title", "Status"]) { Follow = true };

string? position = null;
await foreach (var page in source.ReadAsync(read))
{
    position = page.Next ?? position;
}

// later; null when the source keeps no record of this set
if (position is not null)
{
    await foreach (var page in source.ReadAfterAsync(read, position))
    {
        Console.WriteLine($"{page.Rows.Count} changed, {page.Removed.Count} left");
        position = page.Next ?? position;
    }
}
```

Where there is no such record, a column the source sets on every change does for additions and changes, though not for deletions:
`ReadNewestAsync` gives its greatest value, and `SourceCondition.AtLeast` begins the next read there.

A page's `CaughtUpTo` tells how far the record of changes had come, for a service that says so in the response header `Iyu-Caught-Up-To`. The OData
standard has no word for it. For other services it is null, and `AskedAt`, the time the page was asked for, is the closest there is.

## What an OData service has to answer

The reads use `$select`, `$filter`, `$orderby` and `$top`, and page with `gt` on the key. A service that does not compare its key that way, text keys
included, fails the read past the first page; it is not read in part.

A service that gives fewer rows than it was asked for, though there are more, has to say so with a link to the next page, as the standard wants. A read
of a whole set or of all rows from a value on does not rely on it: it goes on until a page is empty. A look-up, a read with `Equal` or `Contains`, does
rely on it, and saves that last request. Alternatives are a look-up when each of them is one.

A service answers `403` when the account may not read one set, as HTTP wants: that read fails, and the others go on. `401` says that the account itself
is not let in. After one new token, where the account has them, every read with that account is then left alone for a while, whatever set it is of.

## What a source promises

- **A read that ends is complete,** from a service that answers as the section above says. Anything that keeps rows from being read is a `SourceFailureException`, never a shorter answer.
- **Rows do not hide one another.** Pages go on from the last key and not from a number of rows, so a row deleted meanwhile does not push
  another out of sight.
- **A value is only a value.** What a condition compares with is written as a value of the column's type, or refused before anything is sent.
- **`Equal` is to the letter,** also where the source compares without regard to case. One case is left: as an alternative beside `AtLeast`, `AtMost`
  or `Less`, it may bring rows that the source matched loosely, since only the source can say which of the two let them in.
- **Failures have a kind,** which means the same for every source. Messages hold neither credentials nor values of rows.
- **A refused account is left alone for a while,** so that retries do not lock it at the source. A password or a key the source has not answered yet
  is presented by one read, and those that begin with it wait for that answer: a wrong one is a single failed sign-in.

## When a read fails

`SourceFailureException` says why in `Kind`, what it is about in `Subject`, and how long to leave the source alone in `RetryAfter` when that is known.

| `Kind` | What happened | What helps |
|---|---|---|
| `Down` | The source did not answer, broke off, or says it is broken | Ask again later |
| `Limited` | It asked for fewer requests | Wait for `RetryAfter` |
| `Refused` | It does not let the account in, or not to this set | Change the account or its rights |
| `Undeclared` | It has no such set or column | Change the name |
| `ValueDoesNotFit` | The value is none of the column's type | Ask with another value |
| `NotComparable` | The column cannot be compared or ordered that way, whatever the value | Name another column |
| `PositionLost` | It no longer reads changes from that position | Read the set whole again |
| `Unexpected` | Its answer is not understood, so nothing is concluded from it | Look at the source: it may not be an OData 4 service, not do what is asked, or, when it answered `400`, want a smaller `pageSize` |

## Developing

The .NET SDK that `global.json` names is all it takes.

```
dotnet test --solution SourceConnector.slnx
dotnet format SourceConnector.slnx --verify-no-changes
```

## Licence

MIT. See [LICENSE](LICENSE).
