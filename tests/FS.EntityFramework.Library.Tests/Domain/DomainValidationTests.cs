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
        Assert.Equal("Domain validation failed for LedgerAccount (key: new): The name is required.; The balance cannot be negative.", error.Message);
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
}
