## What and why

<!-- What does this change, and why? Link the issue: Fixes #123 -->

## Checklist

- [ ] Tests cover the change; a bug fix has a regression test that fails without it
- [ ] Tests use a fake `TimeProvider` (no real `Task.Delay`, `Thread.Sleep` or real-time timeouts)
- [ ] The main suite passes (`TZ=Asia/Kathmandu dotnet test --project tests/FS.EntityFramework.Library.Tests -c Release`) and the coverage gates pass locally (see CONTRIBUTING.md)
- [ ] Public API has XML documentation; trim/AOT annotations (`[DynamicallyAccessedMembers]`, `[RequiresUnreferencedCode]`) are added where needed
- [ ] `GITHUB_ACTIONS=true dotnet build -c Release --no-incremental` has 0 warnings
- [ ] README, `docs/` and CHANGELOG.md are updated if behavior or public API changed; breaking changes are also in `docs/migration/upgrading.md`
- [ ] No database provider package (Npgsql, SqlServer, Sqlite, Relational, ...) added to any `src/` project
- [ ] No new `Microsoft.Extensions.*` PackageReference that the .NET 11 shared framework already provides
