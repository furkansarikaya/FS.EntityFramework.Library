using FS.EntityFramework.Library.Common;
using FS.EntityFramework.Library.Audit;
using FS.EntityFramework.Library.Domain;
using FS.EntityFramework.Library.Events;
using FS.EntityFramework.Library.Extensions;
using FS.EntityFramework.Library.FluentConfiguration;
using FS.EntityFramework.Library.Outbox;
using FS.EntityFramework.Library.Tests.Outbox;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;

namespace FS.EntityFramework.Library.Tests.Domain;

/// <summary>
/// Aggregate roots linked many-to-many (a join entity without navigations of its own). Outside the Infrastructure
/// namespace: repository scanning tests count the aggregate roots there.
/// </summary>
public class DvTagged : AggregateRoot<int>
{
    public string Name { get; set; } = string.Empty;
    public List<DvLabel> Labels { get; set; } = [];
}

public class DvLabel : AggregateRoot<int>
{
    public string Name { get; set; } = string.Empty;
    public List<DvTagged> Items { get; set; } = [];
}

/// <summary>A scoped service a validator depends on: one instance per request scope.</summary>
public sealed class AccountPolicy
{
    public int MaxBalance { get; set; } = int.MaxValue;
}

public sealed class MaxBalanceValidator(AccountPolicy policy) : IDomainValidator<LedgerAccount>
{
    public IEnumerable<IBusinessRule> Validate(LedgerAccount entity) =>
        [new TestRule(entity.Balance > policy.MaxBalance, "account.max", "The balance is above the limit.")];
}

public sealed class SavingsRateValidator : IDomainValidator<SavingsLedgerAccount>
{
    public IEnumerable<IBusinessRule> Validate(SavingsLedgerAccount entity) =>
        [new TestRule(entity.Rate > 10, "savings.rate", "The rate is too high.")];
}

/// <summary>Records which member the save called; returns no rule, a null rule and (async) null.</summary>
public sealed class CallRecordingValidator(EventLog log) : IDomainValidator<LedgerAccount>
{
    public IEnumerable<IBusinessRule> Validate(LedgerAccount entity)
    {
        log.Add("sync:" + entity.Name);
        return [null!];
    }

    public ValueTask<IEnumerable<IBusinessRule>> ValidateAsync(LedgerAccount entity, CancellationToken cancellationToken)
    {
        log.Add("async:" + entity.Name);
        return new ValueTask<IEnumerable<IBusinessRule>>((IEnumerable<IBusinessRule>)null!);
    }
}

public sealed class TrailEntryValidator(EventLog log) : IDomainValidator<AuditTrailEntry>
{
    public IEnumerable<IBusinessRule> Validate(AuditTrailEntry entity)
    {
        log.Add("trail");
        return [];
    }
}

public sealed class OutboxMessageValidator(EventLog log) : IDomainValidator<OutboxMessage>
{
    public IEnumerable<IBusinessRule> Validate(OutboxMessage entity)
    {
        log.Add("outbox");
        return [];
    }
}

/// <summary>Not registered by assembly scanning: open generic.</summary>
public sealed class OpenGenericValidator<T> : IDomainValidator<T>
{
    public IEnumerable<IBusinessRule> Validate(T entity) => [];
}

/// <summary>Not registered by assembly scanning: abstract.</summary>
public abstract class AbstractAccountValidator : IDomainValidator<LedgerAccount>
{
    public abstract IEnumerable<IBusinessRule> Validate(LedgerAccount entity);
}

/// <summary>An event of these tests only (other tests enumerate the handlers of the shared events).</summary>
public sealed class LedgerEntryRequested() : DomainEvent(TestHost.Start.UtcDateTime);

/// <summary>Adds an invalid ledger entry to the saving context.</summary>
public sealed class InvalidLedgerEntryAddingHandler(OutboxDbContext db) : IDomainEventHandler<LedgerEntryRequested>
{
    public Task Handle(LedgerEntryRequested domainEvent, CancellationToken cancellationToken = default)
    {
        db.LedgerEntries.Add(new LedgerEntry { Text = "" });
        return Task.CompletedTask;
    }
}

public sealed class LedgerEntryTextValidator : IDomainValidator<LedgerEntry>
{
    public IEnumerable<IBusinessRule> Validate(LedgerEntry entity) =>
        [new TestRule(entity.Text.Length == 0, "ledger.text", "The text is required.")];
}

/// <summary>Root rule that depends on the owned limit: the balance must not exceed the limit.</summary>
public sealed class BalanceWithinLimitValidator : IDomainValidator<LedgerAccount>
{
    public IEnumerable<IBusinessRule> Validate(LedgerAccount entity) =>
        [new TestRule(entity.Balance > entity.Limit.Max, "account.over", "Balance over limit.")];
}

/// <summary>Records every check of an order.</summary>
public sealed class OrderRecordingValidator(EventLog log) : IDomainValidator<Order>
{
    public IEnumerable<IBusinessRule> Validate(Order entity)
    {
        log.Add("order:" + entity.Number);
        return [];
    }
}

/// <summary>Aggregate rule over a child collection: at most one note.</summary>
public sealed class OneNoteValidator : IDomainValidator<Order>
{
    public IEnumerable<IBusinessRule> Validate(Order entity) =>
        [new TestRule(entity.Notes.Count > 1, "order.notes", "Too many notes.")];
}

/// <summary>Logs each construction (registered as transient).</summary>
public sealed class ConstructionCountingValidator : IDomainValidator<LedgerAccount>
{
    public ConstructionCountingValidator(EventLog log) => log.Add("constructed");

    public IEnumerable<IBusinessRule> Validate(LedgerAccount entity) => [];
}

public sealed class LoopNodeValidator(EventLog log) : IDomainValidator<LoopNode>
{
    public IEnumerable<IBusinessRule> Validate(LoopNode entity)
    {
        log.Add("loop:" + entity.Name);
        return [];
    }
}

/// <summary>Queries the saving context while validating (async and sync).</summary>
public sealed class UniqueNameValidator(TestDbContext db) : IDomainValidator<LedgerAccount>
{
    public IEnumerable<IBusinessRule> Validate(LedgerAccount entity) =>
        [new TestRule(db.LedgerAccounts.Any(a => a.Name == entity.Name && a.Id != entity.Id), "account.unique", "dup")];

    public async ValueTask<IEnumerable<IBusinessRule>> ValidateAsync(LedgerAccount entity, CancellationToken cancellationToken) =>
        [new TestRule(await db.LedgerAccounts.AnyAsync(a => a.Name == entity.Name && a.Id != entity.Id, cancellationToken), "account.unique", "dup")];
}

public sealed class AccountNameValidator : IDomainValidator<Account>
{
    public IEnumerable<IBusinessRule> Validate(Account entity) =>
        [new TestRule(entity.Name == "bad", "account.name", "bad name")];
}

public sealed class TouchOtherAccountsRequested() : DomainEvent(TestHost.Start.UtcDateTime);

/// <summary>Changes the other tracked accounts (a change inside the context).</summary>
public sealed class TouchOtherAccountsHandler(OutboxDbContext db) : IDomainEventHandler<TouchOtherAccountsRequested>
{
    public Task Handle(TouchOtherAccountsRequested domainEvent, CancellationToken cancellationToken = default)
    {
        foreach (var other in db.Accounts.Local.Where(a => a.Name == "other"))
            other.Balance += 1;
        return Task.CompletedTask;
    }
}

public sealed class AtLeastOneNoteValidator : IDomainValidator<Order>
{
    public IEnumerable<IBusinessRule> Validate(Order entity) =>
        [new TestRule(entity.Notes.Count < 1, "order.min", "An order needs a note.")];
}

/// <summary>Records every check of a warehouse.</summary>
public sealed class WarehouseRecordingValidator(EventLog log) : IDomainValidator<Warehouse>
{
    public IEnumerable<IBusinessRule> Validate(Warehouse entity)
    {
        log.Add("warehouse:" + entity.Code);
        return [new TestRule(entity.Code == "broken", "warehouse", "Warehouse broken.")];
    }
}

public sealed class LabelRecordingValidator(EventLog log) : IDomainValidator<DvLabel>
{
    public IEnumerable<IBusinessRule> Validate(DvLabel entity)
    {
        log.Add("label:" + entity.Name);
        return [];
    }
}

public sealed class TaggedRecordingValidator(EventLog log) : IDomainValidator<DvTagged>
{
    public IEnumerable<IBusinessRule> Validate(DvTagged entity)
    {
        log.Add("tagged:" + entity.Name);
        return [];
    }
}

/// <summary>Save-time domain validation: <c>WithDomainValidation()</c> / <c>AddDomainValidation()</c>.</summary>
public sealed class DomainValidationTests
{
    private static TestHarness Host(Action<IFSEntityFrameworkBuilder>? configure = null, Action<IServiceCollection>? services = null) =>
        TestHost.Build(b =>
        {
            b.WithDomainDrivenDesign().WithDomainValidation().Complete();
            configure?.Invoke(b);
        }, services);

    private static Task<int> Save(TestDbContext db, bool sync) =>
        sync ? Task.FromResult(db.SaveChanges()) : db.SaveChangesAsync(Ct);

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task An_invalid_new_entity_fails_the_save_with_all_broken_rules_and_writes_nothing(bool sync)
    {
        using var host = Host();
        host.Db.LedgerAccounts.Add(new LedgerAccount { Name = "", Balance = -1 });
        host.Db.Orders.Add(new Order { Number = "V-1" }); // valid, not written either

        var error = await Assert.ThrowsAsync<DomainValidationException>(() => Save(host.Db, sync));

        Assert.Equal(["account.name", "account.balance"], error.BrokenRules.Select(r => r.ErrorCode));
        Assert.Equal("account.name", error.ErrorCode);
        Assert.Same(error.BrokenRules[0], error.BrokenRule);
        Assert.Equal(typeof(LedgerAccount), error.EntityType);
        Assert.Null(error.EntityKey); // store-generated key, not known yet
        Assert.Equal("The name is required.; The balance cannot be negative.", error.Message); // no type or key: may be shown to a client
        Assert.Equal(true, error.Data["ExposeMessage"]);
        Assert.Equal(0, await host.FreshContext().LedgerAccounts.CountAsync(Ct));
        Assert.Equal(0, await host.FreshContext().Orders.CountAsync(Ct));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_valid_entity_is_saved(bool sync)
    {
        using var host = Host();
        host.Db.LedgerAccounts.Add(new LedgerAccount { Name = "a", Balance = 0 });

        await Save(host.Db, sync);

        Assert.Equal(1, await host.FreshContext().LedgerAccounts.CountAsync(Ct));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_modified_entity_is_validated(bool sync)
    {
        using var host = Host();
        var account = new LedgerAccount { Name = "a" };
        host.Db.LedgerAccounts.Add(account);
        await host.Db.SaveChangesAsync(Ct);

        account.Balance = -5;
        var error = await Assert.ThrowsAsync<DomainValidationException>(() => Save(host.Db, sync));

        Assert.Equal("account.balance", Assert.Single(error.BrokenRules).ErrorCode);
        Assert.Equal(account.Id.ToString(System.Globalization.CultureInfo.InvariantCulture), error.EntityKey);
        Assert.Equal(0, (await host.FreshContext().LedgerAccounts.SingleAsync(Ct)).Balance);
    }

    [Fact]
    public async Task A_deleted_entity_is_not_validated()
    {
        using var host = Host(); // no soft delete: Remove deletes the row
        var account = new LedgerAccount { Name = "a" };
        host.Db.LedgerAccounts.Add(account);
        await host.Db.SaveChangesAsync(Ct);

        account.Name = "";
        host.Db.LedgerAccounts.Remove(account);
        await host.Db.SaveChangesAsync(Ct);

        Assert.Equal(0, await host.FreshContext().LedgerAccounts.IgnoreQueryFilters().CountAsync(Ct));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_soft_deleted_entity_is_not_validated(bool sync)
    {
        using var host = Host(b => b.WithSoftDelete());
        var account = new LedgerAccount { Name = "a" };
        host.Db.LedgerAccounts.Add(account);
        await host.Db.SaveChangesAsync(Ct);

        account.Name = ""; // invalid, but deleted
        host.Db.LedgerAccounts.Remove(account); // converted to an update setting IsDeleted
        await Save(host.Db, sync);

        var stored = await host.FreshContext().LedgerAccounts.IgnoreQueryFilters().SingleAsync(Ct);
        Assert.True(stored.IsDeleted);
        Assert.Equal("a", stored.Name); // a soft delete writes only the deletion columns
    }

    [Fact]
    public async Task An_owned_entity_is_validated_when_only_it_changed()
    {
        using var host = Host();
        var account = new LedgerAccount { Name = "a" };
        host.Db.LedgerAccounts.Add(account);
        await host.Db.SaveChangesAsync(Ct);

        account.Limit.Max = -1; // the owner's entry stays Unchanged
        var error = await Assert.ThrowsAsync<DomainValidationException>(() => host.Db.SaveChangesAsync(Ct));

        Assert.Equal(typeof(AccountLimit), error.EntityType);
        Assert.Equal("limit.max", Assert.Single(error.BrokenRules).ErrorCode);
        Assert.Equal(100, (await host.FreshContext().LedgerAccounts.SingleAsync(Ct)).Limit.Max);
    }

    [Fact]
    public async Task Validators_come_from_the_scope_of_the_context()
    {
        using var host = Host(services: s => s.AddScoped<AccountPolicy>().AddScoped<IDomainValidator<LedgerAccount>, MaxBalanceValidator>());
        host.Services.GetRequiredService<AccountPolicy>().MaxBalance = 10; // this request's policy

        host.Db.LedgerAccounts.Add(new LedgerAccount { Name = "a", Balance = 50 });
        var error = await Assert.ThrowsAsync<DomainValidationException>(() => host.Db.SaveChangesAsync(Ct));
        Assert.Equal("account.max", Assert.Single(error.BrokenRules).ErrorCode);

        // Another scope has its own policy (no limit)
        var other = host.FreshContext();
        other.LedgerAccounts.Add(new LedgerAccount { Name = "b", Balance = 50 });
        await other.SaveChangesAsync(Ct);
        Assert.Equal(1, await host.FreshContext().LedgerAccounts.CountAsync(Ct));
    }

    [Fact]
    public async Task Validators_of_base_classes_apply_after_those_of_the_entity_type()
    {
        using var host = Host(services: s => s.AddScoped<AccountPolicy>()
            .AddScoped<IDomainValidator<LedgerAccount>, MaxBalanceValidator>()
            .AddScoped<IDomainValidator<SavingsLedgerAccount>, SavingsRateValidator>());
        host.Services.GetRequiredService<AccountPolicy>().MaxBalance = 10;
        host.Db.LedgerAccounts.Add(new SavingsLedgerAccount { Name = "", Balance = 50, Rate = 20 });

        var error = await Assert.ThrowsAsync<DomainValidationException>(() => host.Db.SaveChangesAsync(Ct));

        Assert.Equal(["account.name", "savings.rate", "account.max"], error.BrokenRules.Select(r => r.ErrorCode));
        Assert.Equal(typeof(SavingsLedgerAccount), error.EntityType);
    }

    [Fact]
    public async Task Asynchronous_saves_call_ValidateAsync_and_synchronous_saves_Validate()
    {
        using var host = Host(services: s => s.AddScoped<IDomainValidator<LedgerAccount>, CallRecordingValidator>());

        host.Db.LedgerAccounts.Add(new LedgerAccount { Name = "a" });
        await host.Db.SaveChangesAsync(Ct);
        host.Db.LedgerAccounts.Add(new LedgerAccount { Name = "b" });
        host.Db.SaveChanges();

        Assert.Equal(["async:a", "sync:b"], host.Events.Entries);
        Assert.Equal(2, await host.FreshContext().LedgerAccounts.CountAsync(Ct));
    }

    [Fact]
    public async Task Without_opt_in_nothing_is_validated()
    {
        using var host = TestHost.Build(services: s => s.AddScoped<IDomainValidator<LedgerAccount>, CallRecordingValidator>());
        host.Db.LedgerAccounts.Add(new LedgerAccount { Name = "", Balance = -1 });

        await host.Db.SaveChangesAsync(Ct);

        Assert.Empty(host.Events.Entries);
        Assert.Equal(1, await host.FreshContext().LedgerAccounts.CountAsync(Ct));
    }

    [Fact]
    public async Task An_invalid_entity_added_by_a_domain_event_handler_fails_the_save()
    {
        using var host = OutboxTestHost.Build(b => b.WithDomainDrivenDesign().WithDomainValidation().Complete()
                .WithDomainEvents().UsingDefaultDispatcher().WithHandler<LedgerEntryRequested, InvalidLedgerEntryAddingHandler>().Complete(),
            s => s.AddScoped<IDomainValidator<LedgerEntry>, LedgerEntryTextValidator>());
        var account = new Account { Name = "h" };
        account.Raise(new LedgerEntryRequested());
        host.Db.Accounts.Add(account);

        var error = await Assert.ThrowsAsync<DomainValidationException>(() => host.Db.SaveChangesAsync(Ct));

        Assert.Equal(typeof(LedgerEntry), error.EntityType);
        Assert.Equal(0, await host.FreshContext().Accounts.CountAsync(Ct));
        Assert.Equal(0, await host.FreshContext().LedgerEntries.CountAsync(Ct));
    }

    [Fact]
    public async Task Change_history_rows_and_the_key_fix_up_save_are_not_validated()
    {
        using var host = Host(b => b.WithAudit().WithChangeHistory().UsingStaticUser("u"),
            s => s.AddScoped<IDomainValidator<LedgerAccount>, CallRecordingValidator>()
                .AddScoped<IDomainValidator<AuditTrailEntry>, TrailEntryValidator>());
        host.Db.LedgerAccounts.Add(new LedgerAccount { Name = "a" }); // store-generated key: the trail is fixed up after the save

        await host.Db.SaveChangesAsync(Ct);

        Assert.Equal(["async:a"], host.Events.Entries);
        var trail = Assert.Single(await host.FreshContext().Set<AuditTrailEntry>().ToListAsync(Ct));
        Assert.EndsWith(nameof(LedgerAccount), trail.EntityType);
        Assert.Equal("{\"Id\":1}", trail.EntityKey); // fixed up by the second save
    }

    [Fact]
    public async Task Outbox_rows_are_not_validated()
    {
        using var host = OutboxTestHost.Build(b => b.WithDomainDrivenDesign().WithDomainValidation().Complete(),
            s => s.AddScoped<IDomainValidator<OutboxMessage>, OutboxMessageValidator>());
        var account = new Account { Name = "o" };
        account.Open();
        host.Db.Accounts.Add(account);

        await host.Db.SaveChangesAsync(Ct);

        Assert.DoesNotContain("outbox", host.Events.Entries);
        Assert.Single(await host.MessagesAsync());
    }

    [Fact]
    public async Task AddDomainValidation_enables_validation_without_the_fluent_builder()
    {
        using var host = TestHost.Build(services: s => s.AddDomainValidation().AddDomainValidation());
        host.Db.LedgerAccounts.Add(new LedgerAccount { Name = "" });

        await Assert.ThrowsAsync<DomainValidationException>(() => host.Db.SaveChangesAsync(Ct));
    }

    [Fact]
    public void AddDomainValidation_registers_one_marker()
    {
        var services = new ServiceCollection().AddDomainValidation().AddDomainValidation();
        Assert.Single(services);
        Assert.Throws<ArgumentNullException>(() => ((IServiceCollection)null!).AddDomainValidation());
    }

    [Fact]
    public void AddDomainValidatorsFromAssembly_registers_each_concrete_validator_once()
    {
        var services = new ServiceCollection();
        services.AddDomainValidatorsFromAssembly(typeof(DomainValidationTests).Assembly);
        var count = services.Count;
        services.AddDomainValidatorsFromAssembly(typeof(DomainValidationTests).Assembly);

        Assert.Equal(count, services.Count);
        Assert.Contains(services, d => d.ServiceType == typeof(IDomainValidator<LedgerAccount>) &&
                                       d.ImplementationType == typeof(MaxBalanceValidator) && d.Lifetime == ServiceLifetime.Scoped);
        Assert.Contains(services, d => d.ServiceType == typeof(IDomainValidator<SavingsLedgerAccount>) &&
                                       d.ImplementationType == typeof(SavingsRateValidator));
        Assert.DoesNotContain(services, d => d.ImplementationType == typeof(AbstractAccountValidator) ||
                                            d.ImplementationType?.IsGenericType == true);

        var transient = new ServiceCollection().AddDomainValidatorsFromAssembly(typeof(DomainValidationTests).Assembly, ServiceLifetime.Transient);
        Assert.All(transient, d => Assert.Equal(ServiceLifetime.Transient, d.Lifetime));
        Assert.Throws<ArgumentNullException>(() => new ServiceCollection().AddDomainValidatorsFromAssembly(null!));
    }

    [Fact]
    public async Task Scanned_validators_run_on_save()
    {
        using var host = Host(services: s => s.AddScoped<AccountPolicy>().AddDomainValidatorsFromAssembly(typeof(DomainValidationTests).Assembly));
        host.Services.GetRequiredService<AccountPolicy>().MaxBalance = 10;
        host.Db.LedgerAccounts.Add(new LedgerAccount { Name = "a", Balance = 50 });

        var error = await Assert.ThrowsAsync<DomainValidationException>(() => host.Db.SaveChangesAsync(Ct));

        Assert.Equal("account.max", Assert.Single(error.BrokenRules).ErrorCode);
    }

    [Fact]
    public async Task A_pooled_context_validates_with_the_services_of_each_lease()
    {
        using var connection = new SqliteConnection("DataSource=:memory:");
        await connection.OpenAsync(Ct);
        var services = new ServiceCollection();
        services.AddSingleton<TimeProvider>(new FakeTimeProvider(TestHost.Start));
        services.AddScoped<AccountPolicy>();
        services.AddScoped<IDomainValidator<LedgerAccount>, MaxBalanceValidator>();
        services.AddDbContextPool<TestDbContext>(o => o.UseSqlite(connection), poolSize: 1);
        services.AddFSEntityFramework<TestDbContext>().WithDomainDrivenDesign().WithDomainValidation().Complete().Build();
        await using var provider = services.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true });

        TestDbContext first;
        await using (var scope = provider.CreateAsyncScope())
        {
            first = scope.ServiceProvider.GetRequiredService<TestDbContext>();
            await first.Database.EnsureCreatedAsync(Ct);
            first.LedgerAccounts.Add(new LedgerAccount { Name = "a", Balance = 50 });
            await first.SaveChangesAsync(Ct); // no limit in this scope
        }

        await using (var scope = provider.CreateAsyncScope())
        {
            scope.ServiceProvider.GetRequiredService<AccountPolicy>().MaxBalance = 10;
            var second = scope.ServiceProvider.GetRequiredService<TestDbContext>();
            Assert.Same(first, second); // the pool lease
            second.LedgerAccounts.Add(new LedgerAccount { Name = "b", Balance = 50 });
            await Assert.ThrowsAsync<DomainValidationException>(() => second.SaveChangesAsync(Ct));
        }
    }

    [Fact]
    public void Removing_the_library_options_is_detected_when_only_domain_validation_is_configured()
    {
        using var connection = new SqliteConnection("DataSource=:memory:");
        var services = new ServiceCollection();
        services.AddDbContext<TestDbContext>(o => o.UseSqlite(connection));
        services.AddFSEntityFramework<TestDbContext>().Build();
        services.AddDomainValidation();
        services.RemoveDbContext<TestDbContext>(removeConfigurationOnly: true);
        using var provider = services.BuildServiceProvider();
        using var scope = provider.CreateScope();

        var error = Assert.Throws<InvalidOperationException>(() => scope.ServiceProvider.GetRequiredService<TestDbContext>());
        Assert.Contains("domain validation", error.Message);
    }

    [Fact]
    public void The_exception_requires_a_broken_rule()
    {
        Assert.Throws<ArgumentException>(() => new DomainValidationException([], typeof(LedgerAccount), null));
        Assert.Throws<ArgumentNullException>(() => new DomainValidationException(null!, typeof(LedgerAccount), null));
    }

    // ===== aggregates: owners and roots of changed entities =====

    private static async Task<Exception?> TrySave(TestDbContext db, bool sync)
    {
        try
        {
            await Save(db, sync);
            return null;
        }
        catch (Exception ex)
        {
            return ex;
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task The_owner_is_validated_when_only_its_owned_entity_changed(bool sync)
    {
        using var host = Host(services: s => s.AddScoped<IDomainValidator<LedgerAccount>, BalanceWithinLimitValidator>());
        var account = new LedgerAccount { Name = "a", Balance = 50 };
        host.Db.LedgerAccounts.Add(account);
        await host.Db.SaveChangesAsync(Ct);

        account.Limit.Max = 10; // owned entry Modified, owner Unchanged; the owner's rule is broken now

        var error = Assert.IsType<DomainValidationException>(await TrySave(host.Db, sync));
        Assert.Equal(typeof(LedgerAccount), error.EntityType);
        Assert.Equal("account.over", error.ErrorCode);
    }

    private static async Task<TestHarness> OrderHost(Action<IFSEntityFrameworkBuilder>? configure = null)
    {
        var host = Host(configure, s => s.AddScoped<IDomainValidator<Order>, OrderRecordingValidator>());
        Seed.Products(host.FreshContext());
        var order = new Order { Number = "R" };
        order.Notes.Add(new OrderNote { Text = "1" });
        order.Lines.Add(new OrderLine { ProductId = 1, Quantity = 1 });
        host.Db.Orders.Add(order);
        await host.Db.SaveChangesAsync(Ct);
        Assert.Equal(["order:R"], host.Events.Entries);
        return host;
    }

    [Fact]
    public async Task The_root_is_validated_when_a_child_is_added()
    {
        using var host = Host(services: s => s.AddScoped<IDomainValidator<Order>, OneNoteValidator>());
        var order = new Order { Number = "N" };
        order.Notes.Add(new OrderNote { Text = "1" });
        host.Db.Orders.Add(order);
        await host.Db.SaveChangesAsync(Ct);

        order.Notes.Add(new OrderNote { Text = "2" }); // child Added, root Unchanged

        var error = await Assert.ThrowsAsync<DomainValidationException>(() => host.Db.SaveChangesAsync(Ct));
        Assert.Equal("order.notes", error.ErrorCode);
        Assert.Equal(1, await host.FreshContext().Set<OrderNote>().CountAsync(Ct));
    }

    [Fact]
    public async Task The_root_is_validated_when_a_child_changes_or_is_removed()
    {
        using var host = await OrderHost();
        var order = host.Db.Orders.Local.Single();

        order.Notes[0].Text = "changed";
        await host.Db.SaveChangesAsync(Ct);
        host.Db.Remove(order.Notes[0]);
        await host.Db.SaveChangesAsync(Ct);

        Assert.Equal(["order:R", "order:R", "order:R"], host.Events.Entries);
    }

    [Fact]
    public async Task Moving_a_child_validates_the_old_and_the_new_root()
    {
        using var host = await OrderHost();
        var from = host.Db.Orders.Local.Single();
        var to = new Order(Guid.Parse("00000000-0000-7000-8000-0000000000e2")) { Number = "S" };
        host.Db.Orders.Add(to);
        await host.Db.SaveChangesAsync(Ct);

        from.Notes[0].OrderId = to.Id; // only the foreign key changes: the old root is found through its original value

        await host.Db.SaveChangesAsync(Ct);
        Assert.Equal(["order:R", "order:S", "order:S", "order:R"], host.Events.Entries);
    }

    [Fact]
    public async Task The_root_is_validated_when_a_grandchild_is_added()
    {
        using var host = await OrderHost();
        var order = host.Db.Orders.Local.Single();

        order.Lines[0].Tags.Add(new LineTag { Label = "t" }); // LineTag -> OrderLine -> Order

        await host.Db.SaveChangesAsync(Ct);
        Assert.Equal(["order:R", "order:R"], host.Events.Entries);
    }

    [Fact]
    public async Task A_deleted_root_is_not_validated_for_its_deleted_children()
    {
        using var host = await OrderHost();
        var order = host.Db.Orders.Local.Single();

        host.Db.RemoveRange(order.Notes);
        host.Db.RemoveRange(order.Lines);
        host.Db.Orders.Remove(order); // no soft delete here: a physical delete

        await host.Db.SaveChangesAsync(Ct);
        Assert.Equal(["order:R"], host.Events.Entries);
    }

    [Fact]
    public async Task A_root_this_save_soft_deletes_is_not_validated_for_its_changed_children()
    {
        using var host = await OrderHost(b => b.WithSoftDelete());
        var order = host.Db.Orders.Local.Single();

        order.Notes[0].Text = "changed";
        host.Db.Orders.Remove(order); // converted to a soft delete

        await host.Db.SaveChangesAsync(Ct);
        Assert.Equal(["order:R"], host.Events.Entries);
    }

    [Fact]
    public async Task Removing_the_last_child_through_the_navigation_fails_an_at_least_one_rule()
    {
        using var host = Host(services: s => s.AddScoped<IDomainValidator<Order>, AtLeastOneNoteValidator>());
        var order = new Order { Number = "M" };
        order.Notes.Add(new OrderNote { Text = "a" });
        host.Db.Orders.Add(order);
        await host.Db.SaveChangesAsync(Ct);

        order.Notes.RemoveAt(0); // documented way: the collection no longer holds it

        Assert.Equal("order.min", (await Assert.ThrowsAsync<DomainValidationException>(() => host.Db.SaveChangesAsync(Ct))).ErrorCode);
        Assert.Equal(1, await host.FreshContext().Set<OrderNote>().CountAsync(Ct));
    }

    [Fact]
    public async Task A_reference_to_another_aggregate_does_not_validate_that_aggregate()
    {
        using var host = Host(services: s => s.AddScoped<IDomainValidator<Warehouse>, WarehouseRecordingValidator>()
            .AddScoped<IDomainValidator<Order>, OrderRecordingValidator>());
        var warehouse = new Warehouse { Code = "ok" };
        var order = new Order { Number = "W" };
        host.Db.AddRange(warehouse, order);
        await host.Db.SaveChangesAsync(Ct);
        warehouse.Code = "broken";
        host.Db.Entry(warehouse).State = EntityState.Unchanged; // broken in memory (data the rule rejects), not changed

        var note = new OrderNote { Text = "x" };
        order.Notes.Add(note);
        host.Db.Entry(note).Property("WarehouseId").CurrentValue = warehouse.Id; // the note references the warehouse

        await host.Db.SaveChangesAsync(Ct); // the order (Notes) is checked, the referenced warehouse is not
        Assert.Equal(["warehouse:ok", "order:W", "order:W"], host.Events.Entries);
    }

    [Fact]
    public async Task A_many_to_many_link_does_not_validate_the_linked_roots()
    {
        using var host = Host(services: s => s.AddScoped<IDomainValidator<DvLabel>, LabelRecordingValidator>()
            .AddScoped<IDomainValidator<DvTagged>, TaggedRecordingValidator>());
        var label = new DvLabel { Name = "l" };
        var tagged = new DvTagged { Name = "t" };
        host.Db.AddRange(label, tagged);
        await host.Db.SaveChangesAsync(Ct);

        tagged.Labels.Add(label); // only the join row is Added

        await host.Db.SaveChangesAsync(Ct);
        Assert.Equal(["label:l", "tagged:t"], host.Events.Entries);
        Assert.Single((await host.FreshContext().Set<DvTagged>().Include(t => t.Labels).SingleAsync(Ct)).Labels);
    }

    [Fact(Timeout = 60_000)] // guards against a hang only: without the visited set the walk would never end
    public async Task A_cycle_of_foreign_keys_without_a_root_ends()
    {
        using var host = Host(services: s => s.AddScoped<IDomainValidator<LoopNode>, LoopNodeValidator>());
        var a = new LoopNode { Name = "a" };
        var b = new LoopNode { Name = "b" };
        host.Db.AddRange(a, b);
        await host.Db.SaveChangesAsync(TestContext.Current.CancellationToken);
        a.Next = b;
        await host.Db.SaveChangesAsync(TestContext.Current.CancellationToken);
        b.Next = a; // a -> b -> a

        await host.Db.SaveChangesAsync(TestContext.Current.CancellationToken);

        Assert.Equal(["loop:a", "loop:b", "loop:a", "loop:b"], host.Events.Entries);
    }

    [Fact]
    public async Task A_row_soft_deleted_earlier_is_validated_when_changed_and_when_restored()
    {
        using var host = Host(b => b.WithSoftDelete());
        var account = new LedgerAccount { Name = "a" };
        host.Db.LedgerAccounts.Add(account);
        await host.Db.SaveChangesAsync(Ct);
        host.Db.LedgerAccounts.Remove(account);
        await host.Db.SaveChangesAsync(Ct);

        account.Balance = -100; // still deleted, invalid
        await Assert.ThrowsAsync<DomainValidationException>(() => host.Db.SaveChangesAsync(Ct));

        account.Balance = 0;
        account.IsDeleted = false;
        account.Name = "";
        await Assert.ThrowsAsync<DomainValidationException>(() => host.Db.SaveChangesAsync(Ct));
        Assert.True((await host.FreshContext().LedgerAccounts.IgnoreQueryFilters().SingleAsync(Ct)).IsDeleted);
    }

    [Fact]
    public async Task Validators_are_resolved_once_per_save()
    {
        using var host = Host(services: s => s.AddTransient<IDomainValidator<LedgerAccount>, ConstructionCountingValidator>());
        host.Db.LedgerAccounts.AddRange(new LedgerAccount { Name = "a" }, new LedgerAccount { Name = "b" }, new SavingsLedgerAccount { Name = "c" });

        await host.Db.SaveChangesAsync(Ct);

        Assert.Equal(["constructed"], host.Events.Entries);
    }

    // ===== behavior around a failed save =====

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_validator_may_query_the_saving_context(bool sync)
    {
        using var host = Host(services: s => s.AddScoped<IDomainValidator<LedgerAccount>, UniqueNameValidator>());
        host.Db.LedgerAccounts.Add(new LedgerAccount { Name = "a" });
        await host.Db.SaveChangesAsync(Ct);

        host.Db.LedgerAccounts.Add(new LedgerAccount { Name = "a" });

        Assert.Equal("account.unique", Assert.IsType<DomainValidationException>(await TrySave(host.Db, sync)).ErrorCode);
    }

    [Fact]
    public async Task A_retry_after_a_failure_writes_one_outbox_row()
    {
        using var host = OutboxTestHost.Build(b => b.WithDomainDrivenDesign().WithDomainValidation().Complete(),
            s => s.AddScoped<IDomainValidator<Account>, AccountNameValidator>());
        var account = new Account { Name = "bad" };
        account.Open();
        host.Db.Accounts.Add(account);
        await Assert.ThrowsAsync<DomainValidationException>(() => host.Db.SaveChangesAsync(Ct));
        Assert.Empty(await host.MessagesAsync());

        account.Name = "good";
        await host.Db.SaveChangesAsync(Ct);

        Assert.Single(await host.MessagesAsync());
        Assert.Equal(1, await host.FreshContext().Accounts.CountAsync(Ct));
    }

    [Fact]
    public async Task Giving_up_the_invalid_entity_does_not_write_its_outbox_row()
    {
        using var host = OutboxTestHost.Build(b => b.WithDomainDrivenDesign().WithDomainValidation().Complete(),
            s => s.AddScoped<IDomainValidator<Account>, AccountNameValidator>());
        var account = new Account { Name = "bad" };
        account.Open();
        host.Db.Accounts.Add(account);
        await Assert.ThrowsAsync<DomainValidationException>(() => host.Db.SaveChangesAsync(Ct));

        host.Db.Entry(account).State = EntityState.Detached;
        host.Db.Accounts.Add(new Account { Name = "unrelated" });
        await host.Db.SaveChangesAsync(Ct);

        Assert.Empty(await host.MessagesAsync());
    }

    [Fact]
    public async Task Handler_changes_of_a_rejected_save_stay_in_the_context()
    {
        // Documented: a failed save keeps every change, the handlers' included; the next save writes them
        using var host = OutboxTestHost.Build(b => b.WithDomainDrivenDesign().WithDomainValidation().Complete()
                .WithDomainEvents().UsingDefaultDispatcher().WithHandler<TouchOtherAccountsRequested, TouchOtherAccountsHandler>().Complete(),
            s => s.AddScoped<IDomainValidator<Account>, AccountNameValidator>());
        host.Db.Accounts.Add(new Account { Name = "other" });
        await host.Db.SaveChangesAsync(Ct);

        var bad = new Account { Name = "bad" };
        bad.Raise(new TouchOtherAccountsRequested());
        host.Db.Accounts.Add(bad);
        await Assert.ThrowsAsync<DomainValidationException>(() => host.Db.SaveChangesAsync(Ct));
        Assert.Equal(0m, (await host.FreshContext().Accounts.SingleAsync(a => a.Name == "other", Ct)).Balance);

        host.Db.Entry(bad).State = EntityState.Detached;
        await host.Db.SaveChangesAsync(Ct);

        Assert.Equal(1m, (await host.FreshContext().Accounts.SingleAsync(a => a.Name == "other", Ct)).Balance);
    }

    [Fact]
    public async Task A_retry_after_a_failure_records_one_trail_row()
    {
        using var host = Host(b => b.WithAudit().WithChangeHistory().UsingStaticUser("u"));
        var account = new LedgerAccount { Name = "a" };
        host.Db.LedgerAccounts.Add(account);
        await host.Db.SaveChangesAsync(Ct);

        account.Balance = -1;
        await Assert.ThrowsAsync<DomainValidationException>(() => host.Db.SaveChangesAsync(Ct));
        account.Balance = 5;
        await host.Db.SaveChangesAsync(Ct);

        Assert.Equal(2, await host.FreshContext().Set<AuditTrailEntry>().CountAsync(Ct));
    }

    [Fact]
    public async Task AddDomainValidation_after_Build_with_nothing_else_configured_validates()
    {
        using var connection = new SqliteConnection("DataSource=:memory:");
        await connection.OpenAsync(Ct);
        var services = new ServiceCollection();
        services.AddSingleton<TimeProvider>(new FakeTimeProvider(TestHost.Start));
        services.AddDbContext<TestDbContext>(o => o.UseSqlite(connection));
        services.AddFSEntityFramework<TestDbContext>().Build();
        services.AddDomainValidation();
        await using var provider = services.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true });
        await using var scope = provider.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<TestDbContext>();
        await db.Database.EnsureCreatedAsync(Ct);

        db.LedgerAccounts.Add(new LedgerAccount { Name = "" });
        await Assert.ThrowsAsync<DomainValidationException>(() => db.SaveChangesAsync(Ct));
        db.ChangeTracker.Clear();
        db.LedgerAccounts.Add(new LedgerAccount { Name = "" });
        Assert.Throws<DomainValidationException>(() => db.SaveChanges());
    }
}
