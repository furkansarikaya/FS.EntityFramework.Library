using FS.EntityFramework.Library.Extensions;
using FS.EntityFramework.Library.FluentConfiguration;
using FS.EntityFramework.Library.GuidV7.Extensions;
using FS.EntityFramework.Library.Models;
using Microsoft.EntityFrameworkCore;

[assembly: AssemblyFixture(typeof(FS.EntityFramework.Library.Tests.Infrastructure.AssemblyWarmUp))]

namespace FS.EntityFramework.Library.Tests.Infrastructure;

/// <summary>
/// Runs once before any test: builds the EF Core model of <see cref="TestDbContext"/> and JITs the main code paths
/// (SQLite, query compilation, interceptors), so the first tests do not carry that one-time cost in their timings.
/// It asserts nothing and shares no state with the tests.
/// </summary>
public sealed class AssemblyWarmUp : IAsyncLifetime
{
    public async ValueTask InitializeAsync()
    {
        using var host = TestHost.Build(b => b
            .WithAudit().UsingStaticUser("warm-up")
            .WithGuidV7()
            .WithDomainEvents().UsingDefaultDispatcher().WithHandler<OrderPlaced, OrderPlacedHandler>().Complete()
            .WithDomainDrivenDesign().WithRepository<Order, Guid>().Complete());
        var db = host.Db;
        Seed.Products(db);
        var order = new Order { Number = "W-1" };
        order.Place();
        order.AddLine(1, 1);
        db.Orders.Add(order);
        await db.SaveChangesAsync();

        var products = host.UnitOfWork.GetRepository<Product, int>();
        await products.GetPagedAsync(0, 2);
        await products.GetCursorPagedAsync<int>(2, 0, 0, p => p.Id);
        await db.Products.ApplyFilter(FilterBuilder<Product>.Create().WhereGreaterThan(p => p.Stock, 1).Build()).ToListAsync();
        await db.Orders.Include(o => o.Lines).AsSplitQuery().ToListAsync();
        await products.DeleteAsync(1, saveChanges: true);
    }

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;
}
