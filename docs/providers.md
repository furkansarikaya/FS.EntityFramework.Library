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
| String cursors (`GetCursorPagedAsync<string>`) and string keyset keys (`GetKeysetPagedAsync`) | follow the server order, no gaps or repeats | same |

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

PostgreSQL `timestamp without time zone`: Npgsql rejects `Kind = Utc` parameters for such columns, so with the default
`FilterOptions.DateTimeKind` (`Utc`) every `DateTime` filter on such a column fails with `InvalidCastException`. This
is a change from 10.x, which bound values without designator as `Unspecified`. For legacy schemas (or
`Npgsql.EnableLegacyTimestampBehavior`) set `new FilterOptions { DateTimeKind = DateTimeKind.Unspecified }`: the value
is still parsed as a UTC instant and bound with the same wall-clock time and `Kind = Unspecified`. The setting is
container-wide when registered with `WithFilterOptions()`; with both column types in one application, pass options
per query. The integration suite covers both settings on a `timestamp without time zone` column.

When comparing values read back in tests, round to the provider's precision (microseconds on PostgreSQL).

## GUID ordering

| | PostgreSQL `uuid` | SQL Server `uniqueidentifier` |
|---|---|---|
| Byte comparison order | RFC 4122 / string order | bytes 10–15 first, then 8–9, 6–7, 4–5, 0–3 (`SqlGuid` order) |
| `ORDER BY` a GUID v7 key | follows creation time | **does not** follow creation time (bytes 10–15 of a v7 GUID are random) |

Cursor and keyset paging by a `Guid` key compare in SQL (`CompareTo` is translated to `>`/`<`), so a walk follows the
server's `ORDER BY` on both servers, without gaps or repeats; on SQL Server that order is not the .NET `Guid` order
(the integration suite pins both). Do not compare the order of pages with a list sorted in memory.

Do not rely on `ORDER BY Id` for creation order on SQL Server; sort by `CreatedAt` or another timestamp. ULID keys are
stored as 26-character strings (`character varying(26)` / `nvarchar(26)`) and sort by creation time on both servers,
to the millisecond: keys from the same millisecond are in random order among themselves (GUID v7 too, unless
`WithGuidV7(new GuidV7Options { Monotonic = true })` is used, which orders them per generator instance; on SQL Server
that still does not make `ORDER BY` follow creation time).

The [transactional outbox](configuration/outbox.md) therefore orders messages by `OccurredAt`, which it keeps strictly
increasing (whole microseconds) per process, and uses the GUID only as a tie-break; the integration suite checks that
the write order is kept on both servers. Across processes the order follows the servers' clocks, so clock skew can
reorder messages written by different machines.

## Other provider behavior verified by the integration suite

- **Named query filters** (`"FS.SoftDelete"` plus an application `"Tenant"` filter) combine on both servers;
  `IncludeDeleted()` keeps the tenant filter.
- **Multi-tenancy** (`WithMultiTenancy()`): the `"FS.Tenant"` filter sends the tenant as a parameter (the same SQL
  text for every tenant) and combines with `"FS.SoftDelete"` on both servers. The filter and the `TenantId`
  concurrency token are SQL equality, so they follow the column collation. With SQL Server's default collation
  (case-insensitive, trailing blanks ignored) a request whose tenant is `TENANT-ALPHA` **reads** `tenant-alpha`'s rows
  and **writes** them through a disconnected `Update()` that claims `TenantId = "TENANT-ALPHA"` (the ordinal write
  check passes for the request's own spelling, and `WHERE TenantId = 'TENANT-ALPHA'` matches); on PostgreSQL it reads
  none and the write affects no row (`DbUpdateConcurrencyException`). Both are pinned. On SQL Server
  `TenantOptions.NormalizeTenantId` or a binary collation on `TenantId` is therefore required; with normalization the
  forged spelling is rejected by the write check on both servers, and the library logs a warning when neither is
  configured. Tenant identifiers with leading/trailing blanks are invalid. A disconnected update of another tenant's
  row under a different identifier affects no row on both servers.
- **Filter values are parameters** on both servers: `in`/`notin` use a collection parameter; `%` and `_` in `LIKE`
  values are matched literally; `notin` keeps `NULL` rows like LINQ.
- **Nested paths** (with the opt-in) translate to `LEFT JOIN`s.
- **Split queries** (`EnableSplitQuery()`) send one command per collection include.
- **Optimistic concurrency**: the provider's native row version (SQL Server `rowversion`, PostgreSQL `xmin`) and
  `AggregateRoot.Version` mapped as a concurrency token both detect a lost update through the repository.
- **Transactions**: commit, rollback and `ExecuteInTransactionAsync` behave the same; domain events are dispatched
  inside the save, before the rows are visible to other connections. Under SQL Server's default `READ COMMITTED`
  (locking), reading uncommitted rows from another connection blocks until the transaction ends.
- **Parallel domain event handlers** (`RunHandlersInParallel = true`) that query the shared context collide on both
  providers: EF Core rejects the second query ("A second operation was started on this context instance"), so the
  default runs handlers one after another (pinned in the integration suite).

## SQLite

The main test suite runs on the SQLite in-memory provider. The library needs nothing provider-specific there either;
SQLite's own translation limits (for example around `DateTimeOffset` and `decimal`) are described in EF Core's SQLite
provider documentation.
