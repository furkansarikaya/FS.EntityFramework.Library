using System.Diagnostics.CodeAnalysis;
using System.Runtime.CompilerServices;
using FS.EntityFramework.Library.Audit;
using FS.EntityFramework.Library.Common;
using FS.EntityFramework.Library.Domain;
using FS.EntityFramework.Library.Outbox;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.ChangeTracking;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Metadata;
using Microsoft.Extensions.DependencyInjection;

namespace FS.EntityFramework.Library.Interceptors;

/// <summary>
/// Save-time domain validation (<c>WithDomainValidation()</c>/<c>AddDomainValidation()</c>). Created by
/// <see cref="ScopedSaveChangesInterceptor"/> for one call, with the services of the context's scope. Checks every
/// Added or Modified entry (owned entries included), the owner of every changed owned entry and the aggregate root of
/// every changed (also deleted) entity of an aggregate (see <see cref="Candidates"/>), through
/// <see cref="IValidatableEntity"/> and the <see cref="IDomainValidator{TEntity}"/>s of the CLR type and its base
/// classes, and throws <see cref="DomainValidationException"/> for the first entity with broken rules, before anything
/// is written. Deleted entries, entities this save soft-deletes and the library's own rows
/// (<see cref="AuditTrailEntry"/>, <see cref="OutboxMessage"/>) are not checked. The bridge does not run it for the
/// change history key fix-up save.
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

    /// <summary>The validators of each service type, resolved once per save.</summary>
    private readonly Dictionary<Type, object?[]> _resolved = [];

    [UnconditionalSuppressMessage("AOT", "IL3050", Justification = "The service type is IDomainValidator<T> over the CLR type of a tracked entity (a reference type), so the enumerable over it shares canonical code; the validators are resolved from the container, which keeps their constructors. EF Core (DbContext) is itself not trim or AOT compatible, so applications using this library already accept run-time generic instantiation.")]
    private object?[] Resolve(Type serviceType)
    {
        if (!_resolved.TryGetValue(serviceType, out var validators))
            _resolved[serviceType] = validators = services.GetServices(serviceType).ToArray();
        return validators;
    }

    /// <summary>
    /// The entries to validate, as a list (a validator may query, and so track entities, while the loop runs), each
    /// entity once: every Added or Modified entry, then the entries whose aggregate a change belongs to: the top owner
    /// of a changed owned entry, and the tracked <see cref="IAggregateRoot"/> principals a changed (also deleted)
    /// non-root entity belongs to (foreign keys whose principal navigates to it), up to the root.
    /// </summary>
    private static List<EntityEntry> Candidates(DbContext context)
    {
        var entries = context.ChangeTracker.Entries().ToList();
        var candidates = new List<EntityEntry>();
        var seen = new HashSet<object>(ReferenceEqualityComparer.Instance);
        var graph = new AggregateGraph(entries);

        foreach (var entry in entries)
        {
            if (entry.State is EntityState.Added or EntityState.Modified && IsValidated(entry) && seen.Add(entry.Entity))
                candidates.Add(entry);
        }

        foreach (var entry in entries)
        {
            if (entry.State is not (EntityState.Added or EntityState.Modified or EntityState.Deleted) ||
                entry.Entity is AuditTrailEntry or OutboxMessage)
                continue;

            var changed = entry;
            if (entry.Metadata.IsOwned())
            {
                // The owned entity is part of its owner: the owner's rules may depend on it
                if (graph.Owners.FindRoot(entry) is not { } owner || owner.State == EntityState.Deleted)
                    continue;
                if (IsValidated(owner) && seen.Add(owner.Entity))
                    candidates.Add(owner);
                changed = owner;
            }

            if (changed.Entity is IAggregateRoot)
                continue;
            foreach (var root in graph.RootsOf(changed))
            {
                if (IsValidated(root) && seen.Add(root.Entity))
                    candidates.Add(root);
            }
        }

        return candidates;
    }

    /// <summary>
    /// Whether an entry is checked: not deleted, not soft-deleted by this save (a soft-deleted row changed later is
    /// checked), not one of the library's own rows.
    /// </summary>
    private static bool IsValidated(EntityEntry entry) =>
        entry.State != EntityState.Deleted && entry.Entity is not (AuditTrailEntry or OutboxMessage) && !IsBeingSoftDeleted(entry);

    private static bool IsBeingSoftDeleted(EntityEntry entry) =>
        entry.Entity is ISoftDelete { IsDeleted: true } && entry.State != EntityState.Added &&
        entry.Metadata.FindProperty(nameof(ISoftDelete.IsDeleted)) is { } property &&
        entry.Property(property).OriginalValue is false;

    /// <summary>
    /// Finds the owners and the aggregate roots of changed entries among the tracked ones. The indexes are built only
    /// when needed.
    /// </summary>
    private sealed class AggregateGraph(List<EntityEntry> entries)
    {
        private readonly Dictionary<IKey, Dictionary<KeyValues, EntityEntry>> _byKey = [];
        private OwnerIndex? _owners;

        public OwnerIndex Owners => _owners ??= new OwnerIndex(entries);

        /// <summary>
        /// The tracked <see cref="IAggregateRoot"/> entries whose aggregate <paramref name="dependent"/> belongs to:
        /// the principals of its foreign keys that have a navigation to it (original values too, so a deleted or moved
        /// entity still finds its root), followed through non-root principals. Each entity is visited once (no endless
        /// walk over cycles).
        /// </summary>
        public List<EntityEntry> RootsOf(EntityEntry dependent)
        {
            var roots = new List<EntityEntry>();
            var visited = new HashSet<object>(ReferenceEqualityComparer.Instance) { dependent.Entity };
            var pending = new Stack<EntityEntry>();
            pending.Push(dependent);
            while (pending.Count > 0)
            {
                var current = pending.Pop();
                foreach (var foreignKey in current.Metadata.GetForeignKeys())
                {
                    // Only relationships the principal navigates to (Order.Lines): a plain reference to another
                    // aggregate (OrderLine.ProductId) or a many-to-many join row does not make its principal's
                    // aggregate changed
                    if (foreignKey.IsOwnership || foreignKey.PrincipalToDependent == null)
                        continue;
                    foreach (var principal in Principals(current, foreignKey))
                    {
                        if (!visited.Add(principal.Entity))
                            continue;
                        if (principal.Entity is IAggregateRoot)
                            roots.Add(principal);
                        else
                            pending.Push(principal);
                    }
                }
            }

            return roots;
        }

        private IEnumerable<EntityEntry> Principals(EntityEntry dependent, IForeignKey foreignKey)
        {
            if (Find(foreignKey, dependent, original: false) is { } current)
                yield return current;
            if (dependent.State is not (EntityState.Modified or EntityState.Deleted))
                yield break;
            if (Find(foreignKey, dependent, original: true) is { } original)
                yield return original;
        }

        private EntityEntry? Find(IForeignKey foreignKey, EntityEntry dependent, bool original)
        {
            var values = new object?[foreignKey.Properties.Count];
            for (var i = 0; i < values.Length; i++)
            {
                var property = dependent.Property(foreignKey.Properties[i]);
                if ((values[i] = original ? property.OriginalValue : property.CurrentValue) == null)
                    return null;
            }

            var key = foreignKey.PrincipalKey;
            if (!_byKey.TryGetValue(key, out var index))
            {
                _byKey[key] = index = [];
                foreach (var entry in entries)
                {
                    if (!key.DeclaringEntityType.IsAssignableFrom(entry.Metadata))
                        continue;
                    index[new KeyValues(key.Properties, key.Properties.Select(p => entry.Property(p).CurrentValue).ToArray())] = entry;
                }
            }

            return index.TryGetValue(new KeyValues(key.Properties, values), out var principal) ? principal : null;
        }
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
