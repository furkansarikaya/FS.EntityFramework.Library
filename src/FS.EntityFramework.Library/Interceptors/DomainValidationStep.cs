using System.Diagnostics.CodeAnalysis;
using System.Runtime.CompilerServices;
using FS.EntityFramework.Library.Audit;
using FS.EntityFramework.Library.Common;
using FS.EntityFramework.Library.Domain;
using FS.EntityFramework.Library.Outbox;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.ChangeTracking;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;

namespace FS.EntityFramework.Library.Interceptors;

/// <summary>
/// Save-time domain validation (<c>WithDomainValidation()</c>/<c>AddDomainValidation()</c>). Created by
/// <see cref="ScopedSaveChangesInterceptor"/> for one call, with the services of the context's scope. Checks every
/// Added or Modified entry (owned entries included) whose entity implements <see cref="IValidatableEntity"/> or has an
/// <see cref="IDomainValidator{TEntity}"/> registered for its CLR type or one of its base classes, and throws
/// <see cref="DomainValidationException"/> for the first entry with broken rules, before anything is written.
/// Deleted entries, soft-deleted entities (<see cref="ISoftDelete.IsDeleted"/>) and the library's own rows
/// (<see cref="AuditTrailEntry"/>, <see cref="OutboxMessage"/>) are skipped. The bridge does not run it for the change
/// history key fix-up save.
/// </summary>
internal sealed class DomainValidationStep(IServiceProvider services) : ISaveChangesInterceptor
{
    private static readonly ConditionalWeakTable<Type, ValidatorSet> Sets = new();

    public InterceptionResult<int> SavingChanges(DbContextEventData eventData, InterceptionResult<int> result)
    {
        if (eventData.Context == null) return result;
        foreach (var entry in Candidates(eventData.Context))
        {
            var broken = Invariants(entry.Entity);
            foreach (var (serviceType, invoker) in ValidatorSet.For(entry.Entity.GetType()).Validators)
            foreach (var validator in Resolve(serviceType))
                if (validator != null)
                    AddBroken(ref broken, invoker.Validate(validator, entry.Entity));
            ThrowIfBroken(entry, broken);
        }

        return result;
    }

    public async ValueTask<InterceptionResult<int>> SavingChangesAsync(DbContextEventData eventData,
        InterceptionResult<int> result, CancellationToken cancellationToken = default)
    {
        if (eventData.Context == null) return result;
        foreach (var entry in Candidates(eventData.Context))
        {
            var broken = Invariants(entry.Entity);
            foreach (var (serviceType, invoker) in ValidatorSet.For(entry.Entity.GetType()).Validators)
            foreach (var validator in Resolve(serviceType))
                if (validator != null)
                    AddBroken(ref broken, await invoker.ValidateAsync(validator, entry.Entity, cancellationToken).ConfigureAwait(false));
            ThrowIfBroken(entry, broken);
        }

        return result;
    }

    [UnconditionalSuppressMessage("AOT", "IL3050", Justification = "The service type is IDomainValidator<T> over the CLR type of a tracked entity (a reference type), so the enumerable over it shares canonical code; the validators are resolved from the container, which keeps their constructors. EF Core (DbContext) is itself not trim or AOT compatible, so applications using this library already accept run-time generic instantiation.")]
    private IEnumerable<object?> Resolve(Type serviceType) => services.GetServices(serviceType);

    /// <summary>
    /// The entries to validate, as a list: a validator may query (and so track entities) while the loop runs.
    /// </summary>
    private static List<EntityEntry> Candidates(DbContext context)
    {
        var candidates = new List<EntityEntry>();
        foreach (var entry in context.ChangeTracker.Entries())
        {
            if (entry.State is not (EntityState.Added or EntityState.Modified) ||
                entry.Entity is ISoftDelete { IsDeleted: true } or AuditTrailEntry or OutboxMessage)
                continue;
            candidates.Add(entry);
        }

        return candidates;
    }

    private static List<IBusinessRule>? Invariants(object entity)
    {
        List<IBusinessRule>? broken = null;
        if (entity is IValidatableEntity validatable)
            AddBroken(ref broken, validatable.GetInvariants());
        return broken;
    }

    private static void AddBroken(ref List<IBusinessRule>? broken, IEnumerable<IBusinessRule>? rules)
    {
        if (rules == null) return;
        foreach (var rule in rules)
            if (rule != null && rule.IsBroken())
                (broken ??= []).Add(rule);
    }

    private static void ThrowIfBroken(EntityEntry entry, List<IBusinessRule>? broken)
    {
        if (broken == null) return;
        throw new DomainValidationException(broken, entry.Metadata.ClrType, KeyOf(entry));
    }

    /// <summary>The key as text, or <see langword="null"/> when it is not known yet (temporary or no key).</summary>
    private static string? KeyOf(EntityEntry entry)
    {
        var key = entry.Metadata.FindPrimaryKey();
        if (key == null) return null;
        var values = new List<string?>(key.Properties.Count);
        foreach (var property in key.Properties)
        {
            var value = entry.Property(property);
            if (value.IsTemporary || value.CurrentValue == null) return null;
            values.Add(Convert.ToString(value.CurrentValue, System.Globalization.CultureInfo.InvariantCulture));
        }

        return string.Join(",", values);
    }

    /// <summary>
    /// The <c>IDomainValidator&lt;T&gt;</c> service types of an entity CLR type (the type itself first, then its base
    /// classes), each with a typed invoker. Built once per type.
    /// </summary>
    private sealed class ValidatorSet((Type ServiceType, ValidatorInvoker Invoker)[] validators)
    {
        public (Type ServiceType, ValidatorInvoker Invoker)[] Validators { get; } = validators;

        public static ValidatorSet For(Type entityType) => Sets.GetValue(entityType, static type => Create(type));

        [UnconditionalSuppressMessage("AOT", "IL3050", Justification = "The type is the CLR type of a tracked entity (a reference type), so the generic instantiations over it share canonical code; the validators are resolved from the container, which keeps their constructors. EF Core (DbContext) is itself not trim or AOT compatible, so applications using this library already accept run-time generic instantiation.")]
        [UnconditionalSuppressMessage("Trimming", "IL2060", Justification = "The type is the CLR type of a tracked entity (a reference type), so the generic instantiations over it share canonical code; the validators are resolved from the container, which keeps their constructors. EF Core (DbContext) is itself not trim or AOT compatible, so applications using this library already accept run-time generic instantiation.")]
        private static ValidatorSet Create(Type entityType)
        {
            var validators = new List<(Type, ValidatorInvoker)>();
            var factory = typeof(ValidatorSet).GetMethod(nameof(CreateInvoker),
                System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static)!;
            for (var current = entityType; current != null && current != typeof(object); current = current.BaseType)
            {
                if (current.IsValueType || current.ContainsGenericParameters) continue;
                var invoker = factory.MakeGenericMethod(current).CreateDelegate<Func<ValidatorInvoker>>()();
                validators.Add((typeof(IDomainValidator<>).MakeGenericType(current), invoker));
            }

            return new ValidatorSet(validators.ToArray());
        }

        private static ValidatorInvoker CreateInvoker<TEntity>() where TEntity : class => new ValidatorInvoker<TEntity>();
    }

    /// <summary>Calls an <see cref="IDomainValidator{TEntity}"/> without reflection per call.</summary>
    private abstract class ValidatorInvoker
    {
        public abstract IEnumerable<IBusinessRule> Validate(object validator, object entity);

        public abstract ValueTask<IEnumerable<IBusinessRule>> ValidateAsync(object validator, object entity, CancellationToken cancellationToken);
    }

    private sealed class ValidatorInvoker<TEntity> : ValidatorInvoker where TEntity : class
    {
        public override IEnumerable<IBusinessRule> Validate(object validator, object entity) =>
            ((IDomainValidator<TEntity>)validator).Validate((TEntity)entity);

        public override ValueTask<IEnumerable<IBusinessRule>> ValidateAsync(object validator, object entity, CancellationToken cancellationToken) =>
            ((IDomainValidator<TEntity>)validator).ValidateAsync((TEntity)entity, cancellationToken);
    }
}
