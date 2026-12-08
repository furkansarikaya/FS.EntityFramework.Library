# Trimming and native AOT

The packages are built with the trimming and AOT analyzers on (`EnableTrimAnalyzer`, `EnableAotAnalyzer`), and their
public API is annotated so that the analyzers in **your** build report the calls that need attention. The packages are
**not** declared trimmable or AOT compatible (`IsTrimmable`/`IsAotCompatible`), because EF Core itself is only partly
annotated. Treat a trimmed or native AOT application that uses EF Core as something you verify yourself.

## What the annotations mean for you

**Type parameters that reach EF Core** carry `[DynamicallyAccessedMembers]`: entity, aggregate, context, handler,
generator, repository and interceptor types. Calling `GetRepository<Product, int>()` with a concrete type needs nothing.
A generic method of yours that forwards its own `TEntity`/`TAggregate`/`TContext` to the library needs the same
annotation on its type parameter, or the analyzer reports IL2091.

**APIs that reflect over your types or build generic code at run time** carry `[RequiresUnreferencedCode]` and, where
they build generic types or methods, `[RequiresDynamicCode]`. The analyzers report them at your call site (IL2026,
IL3050):

| Area | APIs |
|---|---|
| Assembly scanning | `WithAutoRepositoryDiscovery`, `WithAutoHandlerDiscovery…`, `WithAttributeBasedDiscovery`, `WithCustomHandlerDiscovery`, `AddDomainEventHandlersFrom…`, `AddDomainEventHandlers(assembly, filter, lifetime)`, `AddDomainEventHandlersWithDecorator`, `AddDomainRepositoriesFrom…`, `AddDomainValidatorsFromAssembly`, `AddAttributedDomainEventHandlers`, `WithRepositoriesFromAssembly`, `WithRepositories`, `ComplexValueObjectsFromAssembly`, `ConfigureUlidEntities` |
| Dynamic filtering | `ApplyFilter`, `ApplySort`, `FilterExpressionBuilder.BuildFilterExpression`, `GetPagedWithFilterAsync` |
| Keyset paging | `GetKeysetPagedAsync`, `GetKeysetPagedWithFilterAsync`, `FindKeysetPagedAsync` |
| Serialization | `WithChangeHistory()` (values through System.Text.Json reflection), `WithOutbox()` (event payloads) |
| Contexts | the `FSDbContext` constructors (as EF Core's own `DbContext` constructors) |

Each warning names the reason. Alternatives without reflection exist for most of them:

- register handlers and repositories one by one (`WithHandler<TEvent, THandler>()`, `WithPostSaveHandler<,>()`,
  `WithRepository<TAggregate, TKey>()`, `WithCustomRepository<,,>()`) instead of scanning assemblies;
- give the outbox a source-generated `JsonSerializerContext` and suppress the warning at the call, as shown in
  [Transactional outbox](configuration/outbox.md);
- use typed LINQ or specifications instead of `FilterModel` where the fields are known at compile time.

## Implementing or overriding annotated members

A class that implements an annotated interface member or overrides an annotated virtual member must repeat the
attributes, or the compiler reports IL2046/IL3051. This applies to the `GetPagedWithFilterAsync` and
`GetKeysetPaged…Async` overloads of `IRepository`/`BaseRepository`, `FindKeysetPagedAsync` of
`IDomainRepository`/`DomainRepository`, `WithAutoRepositoryDiscovery` of `IDomainConfigurationBuilder`, the
discovery members of `IDomainEventsConfigurationBuilder`, and `WithChangeHistory` of `IAuditConfigurationBuilder`.

## Precompiled queries

With precompiled queries (native AOT, `dotnet ef dbcontext optimize --precompile-queries`) EF Core does not compile
queries at run time, so the library's query-compilation checks do not run either: the multi-tenancy model check and
the rule that a set-based update must not write `TenantId`. See
[Multi-tenancy](configuration/multi-tenancy.md#compiled-models) and
[Set-based operations](configuration/soft-delete.md#set-based-repository-operations).
