# Contributing to FS.EntityFramework.Library

Thanks for helping! Bug reports, documentation fixes and pull requests are all welcome.

## Before you start

- **Bugs:** open an issue with the bug report template. A minimal reproduction (entities, `DbContext`, the
  `AddFSEntityFramework` chain and the failing call, plus the provider) makes a fix much faster.
- **Features:** open an issue first so we can agree on the design before you write code. The core package depends on
  `Microsoft.EntityFrameworkCore` only, and we want to keep it that way.
- **Security problems:** do not open an issue, follow [SECURITY.md](SECURITY.md).

Please follow the [code of conduct](CODE_OF_CONDUCT.md).

## Development setup

You need the .NET 11 SDK (the exact version is pinned in [`global.json`](global.json), which also opts `dotnet test`
into Microsoft.Testing.Platform as xunit v3 requires), Python 3 for the coverage report and, only for the integration
suite, Docker.

```bash
git clone https://github.com/furkansarikaya/FS.EntityFramework.Library.git
cd FS.EntityFramework.Library
dotnet build -c Release
dotnet test --project tests/FS.EntityFramework.Library.Tests -c Release
```

Useful commands:

```bash
# one test class / test method (xunit v3 on Microsoft.Testing.Platform)
dotnet test --project tests/FS.EntityFramework.Library.Tests -- --filter-class "FS.EntityFramework.Library.Tests.SoftDelete.SoftDeleteTests"
dotnet test --project tests/FS.EntityFramework.Library.Tests -- --filter-method "*Restore*"

# the build as CI runs it: warnings are errors, a missing XML doc fails
GITHUB_ACTIONS=true dotnet build -c Release --no-incremental

# coverage with the same gates as CI (CI runs it with TZ=Asia/Kathmandu)
rm -rf TestResults && TZ=Asia/Kathmandu dotnet test --project tests/FS.EntityFramework.Library.Tests -c Release \
  --results-directory $PWD/TestResults -- --coverage --coverage-output-format cobertura \
  --coverage-output coverage.cobertura.xml --coverage-settings $PWD/tests/coverage.runsettings
git fetch origin main   # the diff gate compares with origin/main, as CI does
python3 tests/coverage_report.py TestResults/coverage.cobertura.xml --files --min-line 90 --min-branch 85 \
  --diff-base origin/main --min-diff-line 90

# vulnerable packages (CI fails on any)
dotnet list package --vulnerable --include-transitive

# Testcontainers suite: PostgreSQL + SQL Server (needs Docker; no coverage gates)
dotnet test --project tests/FS.EntityFramework.Library.IntegrationTests -c Release
FSEF_SQLSERVER=skip dotnet test --project tests/FS.EntityFramework.Library.IntegrationTests -c Release   # local only

# packages (all projects under src/)
for p in src/*/*.csproj; do dotnet pack "$p" -c Release -o artifacts; done
```

The SQL Server image is linux/amd64 only. On Apple Silicon it runs under Rosetta or is skipped with a reason;
`FSEF_SQLSERVER=skip` skips it explicitly and is ignored in CI.

## Branches and versions

- `main` holds the current major version (11.x, `net11.0` only).
- `release/10.x` (`net10.0`) receives security fixes only. 9.x and older are not maintained.
- The package's major version follows the .NET version it targets. Please do not add other target frameworks.
- The version of every package is set once, in [`Directory.Build.props`](Directory.Build.props).
- [`Directory.Build.targets`](Directory.Build.targets) makes the packages depend on each other as `[11.0.0, 12.0.0)`; `dotnet pack` fails if that hook stops running, and CI checks the ranges in the packed .nuspec files.

Create your branch from `main` and open the pull request against `main`.

## Code guidelines

- **Stay provider-agnostic.** No project under `src/` may reference a database provider package or
  `Microsoft.EntityFrameworkCore.Relational`. Work through EF Core abstractions (interceptors, conventions, value
  generators, named query filters, LINQ). Provider packages belong in test projects; provider behavior is verified by
  the integration suite.
- **No shared-framework `Microsoft.Extensions.*` PackageReferences** (NU1510). ASP.NET Core stays out of the core
  package: HTTP-context features live in `FS.EntityFramework.Library.AspNetCore`.
- **Time is injected.** In library code never call `DateTime.Now`/`UtcNow`, `DateTimeOffset.UtcNow`, `Stopwatch`,
  `Task.Delay(TimeSpan)` or `CancelAfter`. Resolve `TimeProvider` from DI (default `TimeProvider.System`).
- **Static caches keyed by `Type` or instances use `ConditionalWeakTable`**, never `ConcurrentDictionary` or strong
  lists, so collectible assemblies can unload and contexts can be collected.
- **Locks are `System.Threading.Lock`**, not `object`.
- **New constructor parameters are optional and trailing**, so existing registrations and subclasses keep compiling.
- **Trim/AOT annotations stay honest.** Type parameters that reach EF Core carry `[DynamicallyAccessedMembers]`; code
  that reflects over user types or builds generic code at run time carries `[RequiresUnreferencedCode]`/
  `[RequiresDynamicCode]`, also on interface members and overrides. Suppress a warning only with a justification.
- **Public API needs XML documentation.** Locally a missing doc is a warning; CI fails on it.

## Tests

Every change needs tests, and every bug fix needs a regression test that fails without the fix.

The test rules are strict because the suite has to stay fast and stable:

- **As fast as possible, and constant.** A test's duration must not vary between runs.
- **No real waiting.** No `Task.Delay`, `Thread.Sleep`, real-time timeouts or polling. Where code would wait, drive
  time with `FakeTimeProvider` and advance it; coordinate concurrency with `TaskCompletionSource` gates.
- **A flaky test is a bug.** Do not re-run CI hoping it passes; stop, find the root cause and fix it.
- **Main suite** (`tests/FS.EntityFramework.Library.Tests`): xunit v3 on Microsoft.Testing.Platform with SQLite
  in-memory. `TestHost.Build(...)` gives each test its own container, `FakeTimeProvider` and SQLite connection; nothing
  is shared between tests. Use `TestContext.Current.CancellationToken`. Date tests that depend on the local time zone
  run in the `LocalTimeZone` collection.
- **Integration suite** (`tests/FS.EntityFramework.Library.IntegrationTests`): Testcontainers PostgreSQL and SQL
  Server. Classes are named `Postgres*`/`SqlServer*` and share scenarios through `ProviderTest`. Pin provider
  differences per provider (and in [`docs/providers.md`](docs/providers.md)); do not paper over them. Real databases
  never go into the main suite.

CI fails a pull request when project line coverage is below 90%, branch coverage below 85%, or less than 90% of the
changed lines are covered.

## Documentation

Every API, option, metric name and code sample in `README.md` and `docs/` must exist in the current source. When
behavior or public API changes, update the docs and add an entry to [CHANGELOG.md](CHANGELOG.md); breaking changes also
go into [docs/migration/upgrading.md](docs/migration/upgrading.md). `README.md` is also the NuGet package readme: keep
its links absolute (`https://github.com/furkansarikaya/FS.EntityFramework.Library/blob/main/...`).

## Commits and pull requests

- Commit messages use a gitmoji and a conventional type: `🐛 fix(scope): …`, `✨ feat: …`, `✅ test: …`, `📝 docs: …`,
  `⚡ perf: …`, `♻️ refactor: …`. Explain the *why* in a bullet body. Optional trailers (`Constraint:`, `Rejected:`,
  `Confidence:`, `Scope-risk:`, `Not-tested:`) record decisions worth keeping.
- Keep pull requests focused: one change per pull request is easier to review.

By contributing you agree that your contributions are licensed under the [MIT License](LICENSE).
