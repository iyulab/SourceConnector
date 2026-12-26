# Changelog

## 0.1.0 (2026-12-27)

- `SourceConnector`: the contract every source is read through (`ISource`, `IFollowedSource`), and accounts for sources read over HTTP: a user name
  and a password, a key, and OAuth 2.0 client credentials. A failure tells a value that does not fit its column from a column that cannot be compared.
- `SourceConnector.OData`: an OData 4 service, with keys of several columns, look-ups, and change tracking in the forms of 4.0 and 4.01.
