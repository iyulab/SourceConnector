# Changelog

## 0.3.0 (2026-12-30)

- A wrong password or key is presented once, also when many reads begin together: they wait for the first answer. Before, each presented it, which
  could lock the account at a source that counts failed sign-ins.
- `HttpAccount.SendAsync` sends a request with the account, renews a token once, and tells the account what the source answered.

## 0.2.0 (2026-12-28)

- Conditions can be alternatives: `SourceFilter.Any`, with `SourceFilter.All` inside it. `SourceRead.Where` and `ISource.ReadNewestAsync` take
  `SourceFilter`, of which `SourceCondition` is one. To move: write `new SourceCondition(…)` where a condition was a bare `new(…)` in `Where`, and take the
  wider type in an `ISource` of your own.
- `AtMost` and `Less` bound a column from above.

## 0.1.0 (2026-12-27)

- `SourceConnector`: the contract every source is read through (`ISource`, `IFollowedSource`), and accounts for sources read over HTTP: a user name
  and a password, a key, and OAuth 2.0 client credentials. A failure tells a value that does not fit its column from a column that cannot be compared.
- `SourceConnector.OData`: an OData 4 service, with keys of several columns, look-ups, and change tracking in the forms of 4.0 and 4.01.
