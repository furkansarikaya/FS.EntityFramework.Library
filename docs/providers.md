# Database providers

## Provider-agnostic by design

The core package references only `Microsoft.EntityFrameworkCore`. It does not reference
`Microsoft.EntityFrameworkCore.Relational` or any provider, and everything it does goes through EF Core abstractions:
interceptors, model conventions, value generators, named query filters and LINQ. Pick any EF Core 11 provider for your
application; the library does not need to know which one.

Two test suites check this:

| Suite | Database | Runs |
|---|---|---|
| `tests/FS.EntityFramework.Library.Tests` | SQLite in-memory | every build (fast, deterministic) |
| `tests/FS.EntityFramework.Library.IntegrationTests` | PostgreSQL 17 (`postgres:17.6`) and SQL Server 2022 (`mssql/server:2022-CU21`) in Docker via Testcontainers | a separate CI job |

Every integration scenario runs against both servers. Where the result legitimately differs, the difference is a
property of the server, not of the library, and the test pins it per provider. Those differences are listed below so
you can expect them in your application.

## String comparison and ordering

| | PostgreSQL (default deterministic collation) | SQL Server (`SQL_Latin1_General_CP1_CI_AS`) |
|---|---|---|
| `equals`, `contains`, `startswith`, `endswith` filters, `SearchTerm` | **case-sensitive**: `"al"` does not match `"Alpha"` | **case-insensitive** |
| `ORDER BY` a string | `en_US.utf8` (glibc): case is a secondary difference; spaces and punctuation are ignored at the first level | case-insensitive; `%` sorts before digits |
| String cursors (`GetCursorPagedAsync<string>`) | follow the server order, no gaps or repeats | same |

The library translates these filters to plain SQL comparisons (`=`, `LIKE`), so they follow the column collation. If
you need case-insensitive matching on PostgreSQL, use a case-insensitive collation or `citext` for the column. Specification
search (`ApplySearch`) lowercases both sides and is case-insensitive everywhere.

## Dates and times

| | PostgreSQL | SQL Server |
|---|---|---|
| `DateTime` column type (EF Core default) | `timestamp with time zone` | `datetime2` |
| Precision | microseconds (the 100 ns digit is dropped) | 100 ns (every tick kept) |
| `Kind` when read back | `Utc` | `Unspecified` |
| Accepts `Kind = Local`/`Unspecified` parameters | no (Npgsql rejects them for `timestamptz`) | yes |

The library writes audit timestamps as `TimeProvider.GetUtcNow().UtcDateTime` (`Kind = Utc`) and parses `DateTime`
filter values as UTC, so both work on both servers. `DateTimeOffset` filter values are normalized to offset 0 before
binding because Npgsql writes only UTC `DateTimeOffset` values to `timestamptz`.

Known limitation (provider constraint, not changed by the library): a `DateTime` property that you map to PostgreSQL
`timestamp without time zone` rejects `Kind = Utc` parameters, so `DateTime` filter values (always UTC) fail against
such a column. Keep EF Core's default `timestamp with time zone`, or map such columns to `DateTimeOffset`/convert them
yourself. This case is not part of the integration suite.

When comparing values read back in tests, round to the provider's precision (microseconds on PostgreSQL).

## GUID ordering

| | PostgreSQL `uuid` | SQL Server `uniqueidentifier` |
|---|---|---|
| Byte comparison order | RFC 4122 / string order | bytes 10–15 first, then 8–9, 6–7, 4–5, 0–3 (`SqlGuid` order) |
| `ORDER BY` a GUID v7 key | follows creation time | **does not** follow creation time (bytes 10–15 of a v7 GUID are random) |

Do not rely on `ORDER BY Id` for creation order on SQL Server; sort by `CreatedAt` or another timestamp. ULID keys are
stored as 26-character strings (`character varying(26)` / `nvarchar(26)`) and sort by creation time on both servers.

## Other provider behavior verified by the integration suite

- **Named query filters** (`"FS.SoftDelete"` plus an application `"Tenant"` filter) combine on both servers;
  `IncludeDeleted()` keeps the tenant filter.
- **Filter values are parameters** on both servers: `in`/`notin` use a collection parameter; `%` and `_` in `LIKE`
  values are matched literally; `notin` keeps `NULL` rows like LINQ.
- **Nested paths** (with the opt-in) translate to `LEFT JOIN`s.
- **Split queries** (`EnableSplitQuery()`) send one command per collection include.
- **Optimistic concurrency**: the provider's native row version (SQL Server `rowversion`, PostgreSQL `xmin`) and
  `AggregateRoot.Version` mapped as a concurrency token both detect a lost update through the repository.
- **Transactions**: commit, rollback and `ExecuteInTransactionAsync` behave the same; domain events are dispatched
  inside the save, before the rows are visible to other connections. Under SQL Server's default `READ COMMITTED`
  (locking), reading uncommitted rows from another connection blocks until the transaction ends.

## SQLite

The main test suite runs on the SQLite in-memory provider. The library needs nothing provider-specific there either;
SQLite's own translation limits (for example around `DateTimeOffset` and `decimal`) are described in EF Core's SQLite
provider documentation.
