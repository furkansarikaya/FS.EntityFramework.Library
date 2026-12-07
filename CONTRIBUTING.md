# Contributing to FS.EntityFramework.Library

Thanks for helping! Bug reports, documentation fixes and pull requests are all welcome.

## Before you start

- **Bugs:** open an issue with the bug report template; a minimal reproduction makes a fix much faster.
- **Features:** open an issue first so we can agree on the design before you write code.
- **Security problems:** do not open an issue — follow [SECURITY.md](SECURITY.md).

## Development setup

You need the .NET 11 SDK (the exact version is pinned in [`global.json`](global.json)), Python 3 for the coverage report
and, only for the integration suite, Docker.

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
dotnet test --project tests/FS.EntityFramework.Library.Tests -- --filter-method "*Soft_delete*"

# coverage with the same gates as CI (CI runs it with TZ=Asia/Kathmandu)
rm -rf TestResults && TZ=Asia/Kathmandu dotnet test --project tests/FS.EntityFramework.Library.Tests -c Release \
  --results-directory $PWD/TestResults -- --coverage --coverage-output-format cobertura \
  --coverage-output coverage.cobertura.xml --coverage-settings $PWD/tests/coverage.runsettings
git fetch origin main   # the diff gate compares with origin/main, as CI does
python3 tests/coverage_report.py TestResults/coverage.cobertura.xml --files --min-line 90 --min-branch 85 \
  --diff-base origin/main --min-diff-line 90

# Testcontainers suite (PostgreSQL + SQL Server, needs Docker; no coverage gates)
dotnet test --project tests/FS.EntityFramework.Library.IntegrationTests -c Release

# packages (all projects under src/)
for p in src/*/*.csproj; do dotnet pack "$p" -c Release -o artifacts; done
```

## Branches and versions

- `main` holds the current major version (11.x, `net11.0` only).
- The package's major version follows the .NET version it targets. Please do not add other target frameworks.
- The version of every package is set once, in [`Directory.Build.props`](Directory.Build.props).

Create your branch from `main` and open the pull request against `main`.

## Code guidelines

- **Stay provider-agnostic.** No project under `src/` may reference a database provider package (Npgsql, SqlServer,
  Sqlite, `Microsoft.EntityFrameworkCore.Relational`, ...). Only `Microsoft.EntityFrameworkCore` is allowed. Provider
  packages belong in test projects only. Provider-specific behavior must be reachable through EF Core abstractions.
- **Time is injected.** In library code never call `DateTime.UtcNow` / `DateTime.Now`, `DateTimeOffset.UtcNow`,
  `Stopwatch`, `Task.Delay(TimeSpan)` or `CancelAfter` directly. Take an optional `TimeProvider? timeProvider = null`
  (default `TimeProvider.System`) and use it.
- **New constructor parameters are optional**, so existing registrations keep working.
- **Static caches keyed by `Type`** use `ConditionalWeakTable`, not `ConcurrentDictionary`, so collectible assemblies can unload.
- **No `Microsoft.Extensions.*` PackageReferences** that the .NET 11 shared framework already ships (NU1510).
- **ASP.NET Core stays out of the core package.** HTTP-context features live in `FS.EntityFramework.Library.AspNetCore`.
- **Public API needs XML documentation** (the build generates the documentation file). Locally a missing doc is a
  warning; CI (`TreatWarningsAsErrors` when `GITHUB_ACTIONS=true`) fails on it. Reproduce with
  `GITHUB_ACTIONS=true dotnet build -c Release --no-incremental`.
- **Breaking changes** (allowed in a major version) must be listed in CHANGELOG.md and `docs/migration/upgrading.md`.

## Tests

Every change needs tests, and every bug fix needs a regression test that fails without the fix.

The test rules are strict because the suite has to stay fast and stable:

- **As fast as possible, and constant.** A test's duration must not vary between runs.
- **No real waiting.** No `Task.Delay`, `Thread.Sleep` or real-time timeouts. Where code would wait, drive time with a
  fake `TimeProvider` (`Microsoft.Extensions.TimeProvider.Testing`'s `FakeTimeProvider`) and advance it.
- **A flaky test is a bug.** Do not re-run hoping it passes; stop, find the root cause and fix it.
- **Main suite:** xunit v3 on Microsoft.Testing.Platform with the SQLite in-memory provider, deterministic.
- **Testcontainers (PostgreSQL + SQL Server)** live only in `tests/FS.EntityFramework.Library.IntegrationTests`, which has
  its own CI job. Do not use real databases in the main suite.

CI fails a pull request when project line coverage is below 90%, branch coverage below 85%, or less than 90% of the
changed lines are covered.

## Commits and pull requests

- Commit messages use a gitmoji and a conventional type: `🐛 fix: …`, `✨ feat: …`, `✅ test: …`, `📝 docs: …`,
  `⚡ perf: …`, `♻️ refactor: …`. Explain the *why* in the body.
- Update the documentation and README when behavior or public API changes, and add an entry to
  [CHANGELOG.md](CHANGELOG.md).
- Keep pull requests focused: one change per pull request is easier to review.

By contributing you agree that your contributions are licensed under the [MIT License](LICENSE).
