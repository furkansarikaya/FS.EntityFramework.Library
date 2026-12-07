# Security Policy

## Supported versions

| Version | Target framework | Security fixes |
|---|---|---|
| 11.x | `net11.0` | ✅ |
| 10.x | `net10.0` | ✅ security fixes only, on `release/10.x` |
| 9.x and earlier | `net9.0` / older | ❌ — upgrade to 11.x |

The latest 11.x release receives all fixes; 10.x receives security fixes only. The packages build on EF Core 11 and the .NET 11 shared framework, so
runtime and framework vulnerabilities are fixed by updating .NET and EF Core themselves.

## Reporting a vulnerability

**Please do not open a public issue, discussion or pull request for a security problem.**

Report it privately through GitHub:
[Security → Report a vulnerability](https://github.com/furkansarikaya/FS.EntityFramework.Library/security/advisories/new).

Include what you can of:

- the affected package and version, and the .NET and EF Core versions,
- a description of the issue and its impact,
- steps or a minimal project that reproduces it,
- a suggested fix, if you have one.

## What to expect

- An acknowledgement within **5 working days**.
- An assessment (accepted / not a vulnerability / needs more information) within **14 days**.
- For accepted reports: a fix in a patch release, a GitHub security advisory, and credit in the advisory unless you
  prefer to stay anonymous.

Please give us a reasonable time to release a fix before disclosing the issue publicly.

## Scope

In scope: the `FS.EntityFramework.Library`, `FS.EntityFramework.Library.GuidV7`, `FS.EntityFramework.Library.UlidGenerator`
and `FS.EntityFramework.Library.AspNetCore` NuGet packages and the code in this repository (for example filter
expression handling, soft-delete / audit interceptors and repository query construction).

Out of scope: vulnerabilities in your own entities, specifications, handlers or configuration, in .NET, EF Core or your
database provider, or in third-party packages your application uses alongside this library — report those to their
maintainers.
