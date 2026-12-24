# SourceConnector

One read-only contract for the systems a business keeps its data in, whatever they speak: a protocol, a database, a commercial product's own
interface. Code that reads business data is written once, against `ISource`, and a source is chosen by the package that speaks to it.

SourceConnector is a library, not a service. It runs in your process, keeps no copy and no state on disk, and never writes to a source.

| Package | Reads |
|---|---|
| `SourceConnector` | The contract, and accounts and requests for sources read over HTTP |
| `SourceConnector.OData` | An OData 4 service, with change tracking where the service offers it |

More sources are on their way: databases first, then commercial products. A package is listed here once it can be used.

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

`ListSetsAsync` and `DescribeAsync` tell what a source has: its sets, and the key, the columns and the types of each.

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

## What an OData service has to answer

The reads use `$select`, `$filter`, `$orderby` and `$top`, and page with `gt` on the key. A service that does not compare its key that way, text keys
included, fails the read past the first page; it is not read in part.

## What a source promises

- **A read that ends is complete.** Anything that keeps rows from being read is a `SourceFailureException`, never a shorter answer.
- **Rows do not hide one another.** Pages go on from the last key and not from a number of rows, so a row deleted meanwhile does not push
  another out of sight.
- **A value is only a value.** What a condition compares with is written as a value of the column's type, or refused before anything is sent.
- **`Equal` is to the letter,** also where the source compares without regard to case.
- **Failures have a kind.** `Down`, `Refused`, `Limited`, `Unexpected`, `Undeclared`, `ValueDoesNotFit` and `PositionLost` mean the same for every
  source. Messages hold neither credentials nor values of rows.
- **A refused account is left alone for a while,** so that retries do not lock it at the source.

## Developing

The .NET SDK that `global.json` names is all it takes.

```
dotnet test --solution SourceConnector.slnx
dotnet format SourceConnector.slnx --verify-no-changes
```

## Licence

MIT. See [LICENSE](LICENSE).
