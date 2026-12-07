using FS.EntityFramework.Library.Common;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.ChangeTracking;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Metadata;

namespace FS.EntityFramework.Library.Interceptors;

/// <summary>
/// <c>WithOptimisticConcurrency()</c>: every aggregate root written by a save (modified, soft-deleted, deleted, or
/// unchanged with a changed owned entity) gets <see cref="IAggregateRoot.Version"/> = the version it was loaded with
/// plus one, and that loaded version as the concurrency check. Run by <see cref="ScopedSaveChangesInterceptor"/>;
/// stateless, one shared instance.
/// </summary>
/// <remarks>
/// <para>
/// The loaded version is the current version minus the <c>IncrementVersion()</c> calls no save accounted for yet
/// (<see cref="IUnsavedVersionIncrements"/>), when the difference between the current and the original version can
/// be explained by them: attached before the increments (original = loaded), attached after them (a disconnected
/// <c>Update</c>/<c>Attach</c>/<c>Entry().State = Modified</c>, original = current), or partly both. Otherwise the
/// application set the original version itself (the client's token in a disconnected update) and it is kept.
/// </para>
/// <para>
/// Once applied, the increments are cleared and the original version is the loaded one, so a retried save (after a
/// failure, or a save that is repeated) computes the same version again instead of counting attempts. After a
/// conflict, refreshing the original values from the database (<c>entry.OriginalValues.SetValues(...)</c>) makes the
/// retry write the database version plus one.
/// </para>
/// </remarks>
internal sealed class AggregateVersionInterceptor : ISaveChangesInterceptor
{
    /// <summary>The shared instance.</summary>
    public static readonly AggregateVersionInterceptor Instance = new();

    /// <inheritdoc />
    public InterceptionResult<int> SavingChanges(DbContextEventData eventData, InterceptionResult<int> result)
    {
        Apply(eventData.Context);
        return result;
    }

    /// <inheritdoc />
    public ValueTask<InterceptionResult<int>> SavingChangesAsync(
        DbContextEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
    {
        Apply(eventData.Context);
        return ValueTask.FromResult(result);
    }

    private static void Apply(DbContext? context)
    {
        if (context == null)
            return;

        var entries = context.ChangeTracker.Entries().ToList();
        var written = new HashSet<EntityEntry>(ReferenceEqualityComparer.Instance);
        OwnerIndex? owners = null;
        foreach (var entry in entries)
        {
            switch (entry.State)
            {
                case EntityState.Modified or EntityState.Deleted when entry.Entity is IAggregateRoot:
                    written.Add(entry);
                    break;
                case EntityState.Added when entry.Entity is IUnsavedVersionIncrements inserted:
                    // An insert writes the in-memory version as it is: its increments are accounted for. Safe before
                    // the save succeeds: a retried insert writes the same version, and inserts are not checked.
                    inserted.ClearUnsavedVersionIncrements();
                    break;
                case EntityState.Added or EntityState.Modified or EntityState.Deleted when entry.Metadata.IsOwned():
                    owners ??= new OwnerIndex(entries);
                    if (owners.FindRoot(entry) is { Entity: IAggregateRoot, State: EntityState.Unchanged or EntityState.Modified } root)
                        written.Add(root);
                    break;
            }
        }

        foreach (var entry in written)
        {
            // Unmapped (Ignore): nothing to version. A store-generated Version is written too; EF Core ignores client
            // values for it on update (AfterSaveBehavior.Ignore) and reads the database's back.
            var property = entry.Metadata.FindProperty(nameof(IAggregateRoot.Version));
            if (property == null)
                continue;

            var version = entry.Property(property);
            var current = (long)version.CurrentValue!;
            var original = (long)version.OriginalValue!;
            var unsaved = entry.Entity is IUnsavedVersionIncrements tracking ? tracking.UnsavedVersionIncrements : 0;
            var loaded = current - original >= 0 && current - original <= unsaved ? current - unsaved : original;

            // Setting a value that differs from the other one marks the property modified (an unchanged root whose owned
            // entity changed included), also with automatic change detection off
            version.OriginalValue = loaded;
            version.CurrentValue = loaded + 1;
            (entry.Entity as IUnsavedVersionIncrements)?.ClearUnsavedVersionIncrements();
        }
    }

    /// <summary>
    /// The tracked entries by entity type and primary key, built once per save (only when an owned entity changed), so
    /// finding the root of every changed owned entity is linear in the number of tracked entries.
    /// </summary>
    /// <remarks>
    /// Starting from the roots and walking their owned navigations would not find removed owned entities (no longer
    /// referenced); the ownership foreign key of an owned entry is its owner's primary key, also when it is deleted.
    /// </remarks>
    private sealed class OwnerIndex
    {
        private readonly Dictionary<(IEntityType, KeyValues), EntityEntry> _byKey = [];

        public OwnerIndex(List<EntityEntry> entries)
        {
            foreach (var entry in entries)
            {
                if (entry.Metadata.FindPrimaryKey() is { } key)
                    _byKey[(entry.Metadata.GetRootType(), new KeyValues(key.Properties, key.Properties.Select(p => entry.Property(p).CurrentValue).ToArray()))] = entry;
            }
        }

        /// <summary>The entry at the top of <paramref name="owned"/>'s ownership chain, if it is tracked.</summary>
        public EntityEntry? FindRoot(EntityEntry owned)
        {
            var current = owned;
            while (current.Metadata.FindOwnership() is { } ownership)
            {
                var values = new KeyValues(ownership.PrincipalKey.Properties, ownership.Properties.Select(p => current.Property(p).CurrentValue).ToArray());
                if (!_byKey.TryGetValue((ownership.PrincipalEntityType.GetRootType(), values), out var owner))
                    return null;
                current = owner;
            }

            return current;
        }
    }

    /// <summary>
    /// Key values compared element by element with the key properties' key value comparers (as EF Core compares keys:
    /// byte arrays by content, converted types by their comparer).
    /// </summary>
    private readonly struct KeyValues(IReadOnlyList<IProperty> properties, object?[] values) : IEquatable<KeyValues>
    {
        private readonly object?[] _values = values;

        public bool Equals(KeyValues other)
        {
            if (_values.Length != other._values.Length)
                return false;
            for (var i = 0; i < _values.Length; i++)
            {
                if (!properties[i].GetKeyValueComparer().Equals(_values[i], other._values[i]))
                    return false;
            }

            return true;
        }

        public override bool Equals(object? obj) => obj is KeyValues other && Equals(other);

        public override int GetHashCode()
        {
            var hash = new HashCode();
            for (var i = 0; i < _values.Length; i++)
                hash.Add(_values[i] is { } value ? properties[i].GetKeyValueComparer().GetHashCode(value) : 0);
            return hash.ToHashCode();
        }
    }

    /// <summary>
    /// The <see cref="Domain.ConcurrencyConflictException"/> for a concurrency failure that involves an aggregate root,
    /// or <see langword="null"/> when none of its entries is one (EF Core's exception is then left alone).
    /// </summary>
    public static Domain.ConcurrencyConflictException? Translate(ConcurrencyExceptionEventData eventData)
    {
        var entry = eventData.Exception.Entries.FirstOrDefault(e => e.Entity is IAggregateRoot);
        if (entry == null)
            return null;

        var key = entry.Metadata.FindPrimaryKey();
        var id = key is { Properties.Count: 1 } ? entry.Property(key.Properties[0].Name).CurrentValue : null;
        return new Domain.ConcurrencyConflictException(entry.Metadata.ClrType, id, eventData.Exception);
    }
}

/// <summary>
/// <c>WithOptimisticConcurrency()</c> translation: throws <see cref="Domain.ConcurrencyConflictException"/> in place of
/// EF Core's <see cref="DbUpdateConcurrencyException"/> when the conflict involves an aggregate root and no earlier
/// interceptor suppressed it. Added to the options after the library's bridge (so scoped and transient
/// <c>WithInterceptor&lt;T&gt;()</c> interceptors run first) and after the singleton <c>WithInterceptor&lt;T&gt;()</c>
/// interceptors; interceptors added in <c>OnConfiguring</c> come after it and see the translated exception thrown
/// before they run, so they cannot suppress an aggregate conflict. Stateless, one shared instance.
/// </summary>
/// <remarks>
/// EF Core calls <c>ThrowingConcurrencyException</c> inside the command batch, just before it would throw. The batch
/// wraps exceptions that are not a <see cref="DbUpdateException"/> into a new <see cref="DbUpdateException"/>; the
/// translated exception is a <see cref="DbUpdateConcurrencyException"/>, so it propagates unchanged. The batch
/// executor then rolls the save back (its own transaction, or the savepoint inside the application's transaction), and
/// <c>DbContext.SaveChanges</c> handles it as a concurrency failure (metrics, the <c>DbContext.SaveChangesFailed</c>
/// event; the interceptors' <c>SaveChangesFailed</c> is not called for concurrency failures).
/// </remarks>
internal sealed class ConcurrencyTranslationInterceptor : ISaveChangesInterceptor
{
    /// <summary>The shared instance.</summary>
    public static readonly ConcurrencyTranslationInterceptor Instance = new();

    /// <inheritdoc />
    public InterceptionResult ThrowingConcurrencyException(ConcurrencyExceptionEventData eventData, InterceptionResult result)
    {
        ThrowTranslated(eventData, result);
        return result;
    }

    /// <inheritdoc />
    public ValueTask<InterceptionResult> ThrowingConcurrencyExceptionAsync(
        ConcurrencyExceptionEventData eventData, InterceptionResult result, CancellationToken cancellationToken = default)
    {
        ThrowTranslated(eventData, result);
        return ValueTask.FromResult(result);
    }

    private static void ThrowTranslated(ConcurrencyExceptionEventData eventData, InterceptionResult result)
    {
        if (!result.IsSuppressed && AggregateVersionInterceptor.Translate(eventData) is { } translated)
            throw translated;
    }
}
