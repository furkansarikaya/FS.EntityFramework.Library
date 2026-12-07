using FS.EntityFramework.Library.Infrastructure;
using Microsoft.EntityFrameworkCore;

namespace FS.EntityFramework.Library.Tests.Configuration;

/// <summary>
/// The table that records which DI scope resolved each context (lock free: a slot per context, written with
/// compare-and-swap). Concurrency is coordinated with a start gate, never with waits.
/// </summary>
public sealed class DbContextServiceScopesTests
{
    private sealed class Scope : IServiceProvider
    {
        public object? GetService(Type serviceType) => null;
    }

    private static DbContext NewContext() => new(new DbContextOptionsBuilder().Options);

    [Fact]
    public void A_scope_that_ends_detaches_only_while_it_is_still_the_attached_one()
    {
        using var context = NewContext();
        var first = new Scope();
        var second = new Scope();

        Assert.Null(DbContextServiceScopes.Find(context));
        DbContextServiceScopes.Detach(context, first); // nothing attached: no-op
        DbContextServiceScopes.Detach(context);

        DbContextServiceScopes.Attach(context, first);
        Assert.Same(first, DbContextServiceScopes.Find(context));

        // A pooled context leased again by the second scope before the first scope ended
        DbContextServiceScopes.Attach(context, second);
        DbContextServiceScopes.Detach(context, first);
        Assert.Same(second, DbContextServiceScopes.Find(context));

        DbContextServiceScopes.Detach(context, second);
        Assert.Null(DbContextServiceScopes.Find(context));

        // Returned to the pool: removed whoever attached it; a later lease attaches again
        DbContextServiceScopes.Attach(context, first);
        DbContextServiceScopes.Detach(context);
        Assert.Null(DbContextServiceScopes.Find(context));
        DbContextServiceScopes.Attach(context, second);
        Assert.Same(second, DbContextServiceScopes.Find(context));
        Assert.Null(DbContextServiceScopes.Find(null));
    }

    [Fact]
    public async Task Concurrent_leases_and_scope_ends_never_lose_or_mix_up_a_scope()
    {
        const int workers = 16;
        const int rounds = 200;
        var shared = NewContext(); // one pooled context leased by every worker in turn
        var own = Enumerable.Range(0, workers).Select(_ => NewContext()).ToArray();
        var start = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var mixedUp = 0;

        var tasks = Enumerable.Range(0, workers).Select(worker => Task.Run(async () =>
        {
            await start.Task;
            for (var round = 0; round < rounds; round++)
            {
                var scope = new Scope();
                DbContextServiceScopes.Attach(own[worker], scope);
                DbContextServiceScopes.Attach(shared, scope);
                if (!ReferenceEquals(DbContextServiceScopes.Find(own[worker]), scope))
                    Interlocked.Increment(ref mixedUp);
                DbContextServiceScopes.Detach(own[worker], new Scope()); // another scope ending: must not detach
                if (!ReferenceEquals(DbContextServiceScopes.Find(own[worker]), scope))
                    Interlocked.Increment(ref mixedUp);
                DbContextServiceScopes.Detach(shared, scope);
                DbContextServiceScopes.Detach(own[worker], scope);
            }
        }, Ct)).ToArray();

        start.SetResult();
        await Task.WhenAll(tasks);

        Assert.Equal(0, mixedUp);
        Assert.All(own, context => Assert.Null(DbContextServiceScopes.Find(context)));
        // Every lease attached and then detached its own scope: the last one attached is detached by its own end, and
        // a detach of an earlier scope never removes a later one
        Assert.Null(DbContextServiceScopes.Find(shared));
        foreach (var context in own.Append(shared))
            await context.DisposeAsync();
    }
}
