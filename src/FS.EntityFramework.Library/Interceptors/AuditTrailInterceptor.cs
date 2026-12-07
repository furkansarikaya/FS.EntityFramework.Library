using System.Diagnostics.CodeAnalysis;
using System.Diagnostics;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text.Encodings.Web;
using System.Text.Json;
using FS.EntityFramework.Library.Attributes;
using FS.EntityFramework.Library.Audit;
using FS.EntityFramework.Library.Common;
using FS.EntityFramework.Library.Extensions;
using FS.EntityFramework.Library.Infrastructure;
using FS.EntityFramework.Library.GuidV7.Generators;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.ChangeTracking;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Metadata;

namespace FS.EntityFramework.Library.Interceptors;

/// <summary>
/// Captures opt-in entity change history (<c>WithChangeHistory()</c>). Run by the save bridge after audit stamping,
/// soft-delete conversion, domain events, aggregate versions and ID generation, so it sees the final state of the save.
/// </summary>
/// <remarks>
/// <para>
/// One row per changed aggregate of the save: owned entities are written into their root's row
/// (<c>ShippingAddress.City</c>, <c>Stops[3].Name</c>), filtered and ignored through the root type and the owned
/// navigation, like complex properties.
/// </para>
/// <para>
/// Values that are still temporary when the save starts (store-generated keys and foreign keys to them) are written
/// as <c>&lt;generated&gt;</c>; <c>SavedChanges</c> replaces them and writes the affected rows with a second save that
/// runs only this interceptor (<see cref="IsFixing"/>).
/// </para>
/// </remarks>
[UnconditionalSuppressMessage("Trimming", "IL2026", Justification = "Change history is opt-in through WithChangeHistory(), which is annotated. The values written are database provider values (strings, numbers, Guid, dates, byte[]) and dictionaries of JsonElement, which the reflection-based System.Text.Json serializer handles without trimmed members. It needs JsonSerializerIsReflectionEnabledByDefault, which the annotated opt-in documents; the type's static initialization does not use the serializer.")]
[UnconditionalSuppressMessage("AOT", "IL3050", Justification = "Change history is opt-in through WithChangeHistory(), which is annotated. The values written are database provider values (strings, numbers, Guid, dates, byte[]) and dictionaries of JsonElement, which the reflection-based System.Text.Json serializer handles without trimmed members. It needs JsonSerializerIsReflectionEnabledByDefault, which the annotated opt-in documents; the type's static initialization does not use the serializer.")]
internal sealed class AuditTrailInterceptor : SaveChangesInterceptor
{
    internal const string GeneratedPlaceholder = "<generated>";
    internal const string MaskedValue = "***";
    internal const string UnserializableValue = "<unserializable>";

    /// <summary>
    /// JSON for storage, not for HTML: only the characters JSON requires are escaped, so non-ASCII text and
    /// <c>&lt;generated&gt;</c> stay readable in the column.
    /// </summary>
    private static readonly JsonSerializerOptions Json = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    // Parsed, not serialized: this type is initialized by FSContextStateResetter for every pooled context, also without
    // change history, and must not need the reflection serializer (JsonSerializerIsReflectionEnabledByDefault=false)
    private static readonly JsonElement GeneratedJson = ParseString(GeneratedPlaceholder);
    private static readonly JsonElement MaskedJson = ParseString(MaskedValue);

    private static JsonElement ParseString(string value) => JsonDocument.Parse("\"" + value + "\"").RootElement.Clone();

    /// <summary>
    /// Pending state per context, in its own type so that <see cref="Reset"/> touches no other static state. One entry
    /// per save in progress, innermost last: a save run while another one is still completing (by an interceptor of the
    /// application, between the outer save's capture and its <c>SavedChanges</c>) has its own entry and leaves the
    /// outer one intact.
    /// </summary>
    private static class PendingStore
    {
        internal static readonly ConditionalWeakTable<DbContext, List<PendingTrailState>> Table = new();

        /// <summary>The state of the innermost save in progress, or <see langword="null"/>.</summary>
        internal static PendingTrailState? Top(DbContext context) =>
            Table.TryGetValue(context, out var stack) && stack.Count > 0 ? stack[^1] : null;

        internal static int Depth(DbContext context) => Table.TryGetValue(context, out var stack) ? stack.Count : 0;

        internal static void Push(DbContext context, PendingTrailState state) =>
            Table.GetValue(context, static _ => []).Add(state);

        internal static void Pop(DbContext context, PendingTrailState state)
        {
            if (!Table.TryGetValue(context, out var stack))
                return;
            var index = stack.LastIndexOf(state);
            if (index >= 0)
                stack.RemoveAt(index);
            if (stack.Count == 0)
                Table.Remove(context);
        }
    }

    // Rows created by this interceptor: rows of an earlier attempt that are still Added are dropped before a new capture
    private static readonly ConditionalWeakTable<AuditTrailEntry, object> Generated = new();
    private static readonly object Marker = new();

    private static readonly ConditionalWeakTable<IReadOnlyPropertyBase, StrongBox<bool>> IgnoredByAttribute = new();

    // One monotonic generator per clock: trail ids sort in write order across scopes and contexts of the process.
    private static readonly ConditionalWeakTable<TimeProvider, GuidV7Generator> Generators = new();

    private readonly AuditTrailOptions _options;
    private readonly IAuditUserAccessor? _user;
    private readonly TimeProvider _timeProvider;
    private readonly GuidV7Generator _ids;
    private readonly IAuditTrailSink? _sink;

    /// <summary>Creates a trail interceptor.</summary>
    /// <param name="options">Trail options.</param>
    /// <param name="timeProvider">The clock for <see cref="AuditTrailEntry.At"/> and the GUID v7 ids.</param>
    /// <param name="sink">Optional persistence sink; by default entries are added to the context being saved.</param>
    /// <param name="user">Optional current-user accessor.</param>
    public AuditTrailInterceptor(AuditTrailOptions options, TimeProvider timeProvider, IAuditTrailSink? sink = null, IAuditUserAccessor? user = null)
    {
        _options = options;
        _timeProvider = timeProvider;
        _ids = Generators.GetValue(timeProvider, static clock => new GuidV7Generator(clock, monotonic: true));
        _sink = sink;
        _user = user;
    }

    /// <summary>
    /// Whether <paramref name="context"/> is running the key fix-up save: the bridge then runs only this interceptor.
    /// </summary>
    internal static bool IsFixing(DbContext? context) =>
        context != null && PendingStore.Top(context) is { Fixing: true };

    /// <inheritdoc />
    public override InterceptionResult<int> SavingChanges(DbContextEventData eventData, InterceptionResult<int> result)
    {
        var context = eventData.Context;
        if (context == null || IsFixing(context)) return result;
        var state = Begin(context);
        if (state == null) return result;

        var write = _sink == null ? AddToContext(state.Entries, context) : _sink.WriteAsync(state.Entries, context, CancellationToken.None);
        // A custom sink should complete synchronously for synchronous saves; otherwise this blocks.
        if (!write.IsCompletedSuccessfully) write.AsTask().GetAwaiter().GetResult();
        return result;
    }

    /// <inheritdoc />
    public override async ValueTask<InterceptionResult<int>> SavingChangesAsync(DbContextEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
    {
        var context = eventData.Context;
        if (context == null || IsFixing(context)) return result;
        var state = Begin(context);
        if (state == null) return result;

        if (_sink == null) await AddToContext(state.Entries, context).ConfigureAwait(false);
        else await _sink.WriteAsync(state.Entries, context, cancellationToken).ConfigureAwait(false);
        return result;
    }

    /// <inheritdoc />
    public override int SavedChanges(SaveChangesCompletedEventData eventData, int result)
    {
        var context = eventData.Context;
        if (context == null || PendingStore.Top(context) is not { Fixing: false } state) return result;
        result = WithoutTrailRows(context, state, result);
        try
        {
            if (FinishDeferred(context, state)) context.SaveChanges();
        }
        finally { PendingStore.Pop(context, state); }
        return result;
    }

    /// <inheritdoc />
    public override async ValueTask<int> SavedChangesAsync(SaveChangesCompletedEventData eventData, int result, CancellationToken cancellationToken = default)
    {
        var context = eventData.Context;
        if (context == null || PendingStore.Top(context) is not { Fixing: false } state) return result;
        result = WithoutTrailRows(context, state, result);
        try
        {
            if (FinishDeferred(context, state)) await context.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        }
        finally { PendingStore.Pop(context, state); }
        return result;
    }

    /// <inheritdoc />
    public override void SaveChangesFailed(DbContextErrorEventData eventData) => Clear(eventData.Context);

    /// <inheritdoc />
    public override Task SaveChangesFailedAsync(DbContextErrorEventData eventData, CancellationToken cancellationToken = default)
    {
        Clear(eventData.Context);
        return Task.CompletedTask;
    }

    /// <inheritdoc />
    public override void SaveChangesCanceled(DbContextEventData eventData) => Clear(eventData.Context);

    /// <inheritdoc />
    public override Task SaveChangesCanceledAsync(DbContextEventData eventData, CancellationToken cancellationToken = default)
    {
        Clear(eventData.Context);
        return Task.CompletedTask;
    }

    /// <summary>
    /// A concurrency conflict fails the save without <c>SaveChangesFailed</c>: unless it is suppressed, the save's state
    /// is marked failed, so the next capture drops it (its rows are detached there as stale rows). Nothing is removed
    /// here: an interceptor that runs later may still suppress the conflict and the save then completes.
    /// </summary>
    public override InterceptionResult ThrowingConcurrencyException(ConcurrencyExceptionEventData eventData, InterceptionResult result)
    {
        MarkFailed(eventData.Context, result);
        return result;
    }

    /// <inheritdoc cref="ThrowingConcurrencyException(ConcurrencyExceptionEventData, InterceptionResult)" />
    public override ValueTask<InterceptionResult> ThrowingConcurrencyExceptionAsync(
        ConcurrencyExceptionEventData eventData, InterceptionResult result, CancellationToken cancellationToken = default)
    {
        MarkFailed(eventData.Context, result);
        return ValueTask.FromResult(result);
    }

    private static void MarkFailed(DbContext? context, InterceptionResult result)
    {
        if (context != null && !result.IsSuppressed && PendingStore.Top(context) is { Fixing: false } state)
            state.Failed = true;
    }

    /// <summary>Clears per-context state (pool reset).</summary>
    internal static void Reset(DbContext? context)
    {
        if (context == null) return;
        while (PendingStore.Top(context) is { Fixing: false }) Clear(context);
        PendingStore.Table.Remove(context);
    }

    /// <summary>The number of saves of <paramref name="context"/> with pending trail state (see <see cref="Unwind"/>).</summary>
    internal static int Depth(DbContext context) => PendingStore.Depth(context);

    /// <summary>
    /// A save threw while saving, after its capture (EF Core calls no failure callback then): clears the state of the
    /// saves above <paramref name="depth"/> as <c>SaveChangesFailed</c> would.
    /// </summary>
    internal static void Unwind(DbContext context, int depth)
    {
        while (PendingStore.Depth(context) > depth && PendingStore.Top(context) is { Fixing: false })
            Clear(context);
    }

    // ===== capture =====

    private PendingTrailState? Begin(DbContext context)
    {
        var entries = context.ChangeTracker.Entries().ToList();
        DetachStaleRows(entries);
        DropStaleStates(context);
        var state = Capture(context, entries);
        // Pushed also without rows: this save's SavedChanges or failure then finds its own entry, never an outer one
        PendingStore.Push(context, state ?? new PendingTrailState([], trackable: false));
        return state;
    }

    /// <summary>
    /// Drops the state of saves that ended without completion or failure callback (a concurrency conflict, an
    /// interceptor that threw after the capture): marked failed, or tracked rows that are all detached (by
    /// <see cref="DetachStaleRows"/>, which runs first). The state of a save still completing keeps its rows tracked.
    /// </summary>
    private static void DropStaleStates(DbContext context)
    {
        if (!PendingStore.Table.TryGetValue(context, out var stack)) return;
        stack.RemoveAll(state => !state.Fixing &&
            (state.Failed || (state.Trackable && state.Rows.TrueForAll(r => context.Entry(r.Entry).State == EntityState.Detached))));
        if (stack.Count == 0) PendingStore.Table.Remove(context);
    }

    private PendingTrailState? Capture(DbContext context, List<EntityEntry> entries)
    {
        var rows = new Dictionary<object, RowBuilder>(ReferenceEqualityComparer.Instance);
        OwnerIndex? owners = null;
        foreach (var entry in entries)
        {
            if (entry.State is not (EntityState.Added or EntityState.Modified or EntityState.Deleted)) continue;
            if (entry.Metadata.ClrType == typeof(AuditTrailEntry)) continue;
            if (entry.Metadata.ClrType == typeof(Outbox.OutboxMessage)) continue; // infrastructure: written, claimed, completed

            var root = entry;
            NamePath? path = null;
            if (entry.Metadata.IsOwned())
            {
                owners ??= new OwnerIndex(entries);
                if (!TryGetOwnedPath(entry, owners, out root, out path)) continue;
            }

            if (root.Metadata.ClrType == typeof(AuditTrailEntry)) continue;
            if (_options.Include is not null && !_options.Include(root.Metadata)) continue;
            if (_options.Exclude?.Invoke(root.Metadata) == true) continue;

            if (!rows.TryGetValue(root.Entity, out var row))
                rows[root.Entity] = row = new RowBuilder(root);
            row.Parts.Add((entry, path));
        }

        if (rows.Count == 0) return null;

        var user = _user?.CurrentUser;
        // WithMultiTenancy(): rows of entities that are not tenant entities belong to the current tenant
        string? currentTenant;
        using (var services = DbContextServiceScopes.Acquire(context))
            currentTenant = DbContextTenantExtensions.Read(services.Services, out _, out _);
        var at = _timeProvider.GetUtcNow().UtcDateTime;
        var correlationId = GetCorrelationId();
        var built = new List<TrailRow>(rows.Count);
        foreach (var row in rows.Values)
        {
            var action = GetAction(row.Root);
            var changes = new Dictionary<string, Change>(StringComparer.Ordinal);
            foreach (var (entry, path) in row.Parts)
                Collect(entry, entry.Properties, entry.ComplexProperties, path, Mode(action, entry.State), changes);
            if (changes.Count == 0 && action == AuditTrailActions.Modified) continue; // only left-out properties changed

            var trail = new TrailRow(new AuditTrailEntry
            {
                Id = _ids.Generate(),
                EntityType = row.Root.Metadata.Name,
                Action = action,
                UserId = user,
                TenantId = (row.Root.Entity as ITenantEntity)?.TenantId ?? currentTenant ?? string.Empty,
                At = at,
                CorrelationId = correlationId
            }, row.Root, changes, GetKey(row.Root));
            trail.Render(final: false);
            Generated.AddOrUpdate(trail.Entry, Marker);
            built.Add(trail);
        }

        if (built.Count == 0) return null;
        // Rows can only be tracked when the model maps AuditTrailEntry (the default sink requires it; a custom sink may
        // add them to the context itself). Otherwise context.Entry(row) would throw, so the rows are never looked up.
        return new PendingTrailState(built, context.Model.FindEntityType(typeof(AuditTrailEntry)) != null);
    }

    /// <summary>
    /// Rows this interceptor created for an earlier attempt that never completed (a save with
    /// <c>acceptAllChangesOnSuccess: false</c> whose transaction was rolled back, a concurrency failure) are still
    /// Added; a new capture would write them a second time.
    /// </summary>
    private static void DetachStaleRows(List<EntityEntry> entries)
    {
        for (var i = entries.Count - 1; i >= 0; i--)
        {
            var entry = entries[i];
            if (entry is { State: EntityState.Added, Entity: AuditTrailEntry row } && Generated.TryGetValue(row, out _))
            {
                entry.State = EntityState.Detached;
                entries.RemoveAt(i);
            }
        }
    }

    private bool TryGetOwnedPath(EntityEntry owned, OwnerIndex owners, out EntityEntry root, out NamePath? path)
    {
        root = owned;
        path = null;
        var chain = new List<EntityEntry>();
        var current = owned;
        while (current.Metadata.FindOwnership() is { } ownership)
        {
            if (ownership.PrincipalToDependent is not { } navigation || IsIgnored(navigation)) return false;
            chain.Add(current);
            if (owners.FindOwner(current) is not { } owner) return false;
            current = owner;
        }

        root = current;
        for (var i = chain.Count - 1; i >= 0; i--)
        {
            var element = chain[i];
            var ownership = element.Metadata.FindOwnership()!;
            path = ownership.IsUnique
                ? new NamePath(path, ownership.PrincipalToDependent!.Name)
                : new NamePath(path, ownership.PrincipalToDependent!.Name, element,
                    element.Metadata.FindPrimaryKey()!.Properties.Where(p => !ownership.Properties.Contains(p)).ToArray());
        }

        return true;
    }

    private static ValueMode Mode(string rootAction, EntityState state) => rootAction switch
    {
        AuditTrailActions.Added => ValueMode.Current,
        AuditTrailActions.Deleted => ValueMode.Original,
        _ => state switch
        {
            EntityState.Added => ValueMode.DiffFromNothing,
            EntityState.Deleted => ValueMode.DiffToNothing,
            _ => ValueMode.Diff
        }
    };

    private void Collect(EntityEntry entry, IEnumerable<PropertyEntry> properties, IEnumerable<ComplexPropertyEntry> complexProperties,
        NamePath? path, ValueMode mode, Dictionary<string, Change> changes)
    {
        var ownedKey = path != null && entry.Metadata.IsOwned() ? entry.Metadata.FindPrimaryKey() : null;
        var ownershipKey = path != null ? entry.Metadata.FindOwnership()?.Properties : null;
        foreach (var property in properties)
        {
            var metadata = property.Metadata;
            if (IsIgnored(metadata)) continue;
            if (ownedKey != null && ownedKey.Properties.Contains(metadata)) continue; // owned key: in the path
            if (ownershipKey != null && ownershipKey.Contains(metadata)) continue; // the owner's key: the root row's key
            if (!_options.IncludeAuditFieldsInChanges && IsStampField(entry.Entity, metadata.Name)) continue;

            var name = new NamePath(path, metadata.Name);
            var masked = _options.MaskPredicate?.Invoke(metadata) == true;
            switch (mode)
            {
                case ValueMode.Current:
                    changes[name.Render(false)] = Change.Single(name, Current(property, masked));
                    break;
                case ValueMode.Original:
                    changes[name.Render(false)] = Change.Single(name, Value.Of(metadata, property.OriginalValue, masked));
                    break;
                case ValueMode.Diff:
                    if (!property.IsModified || metadata.GetValueComparer().Equals(property.OriginalValue, property.CurrentValue)) continue;
                    changes[name.Render(false)] = Change.Diff(name, Value.Of(metadata, property.OriginalValue, masked), Current(property, masked));
                    break;
                case ValueMode.DiffFromNothing:
                    Merge(changes, name, metadata, newValue: Current(property, masked));
                    break;
                default:
                    Merge(changes, name, metadata, oldValue: Value.Of(metadata, property.OriginalValue, masked));
                    break;
            }
        }

        foreach (var complex in complexProperties)
        {
            if (IsIgnored(complex.Metadata)) continue;
            Collect(entry, complex.Properties, complex.ComplexProperties, new NamePath(path, complex.Metadata.Name), mode, changes);
        }
    }

    /// <summary>
    /// An owned reference that was replaced is a Deleted and an Added entry for the same path: their halves form one
    /// change, dropped when the values are equal.
    /// </summary>
    private static void Merge(Dictionary<string, Change> changes, NamePath name, IProperty property, Value? oldValue = null, Value? newValue = null)
    {
        var key = name.Render(false);
        if (changes.TryGetValue(key, out var existing))
        {
            var merged = Change.Diff(name, oldValue ?? existing.Old, newValue ?? existing.New);
            if (merged.Old.Deferred == null && merged.New.Deferred == null &&
                property.GetValueComparer().Equals(merged.Old.Raw, merged.New.Raw))
                changes.Remove(key);
            else
                changes[key] = merged;
            return;
        }

        changes[key] = Change.Diff(name, oldValue ?? Value.Null, newValue ?? Value.Null);
    }

    private static Value Current(PropertyEntry property, bool masked) =>
        property.IsTemporary && !masked ? Value.Later(property) : Value.Of(property.Metadata, property.CurrentValue, masked);

    private KeyValue[] GetKey(EntityEntry entry)
    {
        var key = entry.Metadata.FindPrimaryKey();
        if (key == null) return [];
        return key.Properties
            .Select(p =>
            {
                var tracked = entry.Property(p);
                var masked = _options.MaskPredicate?.Invoke(p) == true;
                var value = entry.State == EntityState.Deleted
                    ? Value.Of(p, tracked.OriginalValue, masked)
                    : Current(tracked, masked);
                return new KeyValue(p.Name, value);
            })
            .OrderBy(k => k.Name, StringComparer.Ordinal)
            .ToArray();
    }

    private static string GetAction(EntityEntry root)
    {
        switch (root.State)
        {
            case EntityState.Added: return AuditTrailActions.Added;
            case EntityState.Deleted: return AuditTrailActions.Deleted;
            case EntityState.Modified when root.Entity is ISoftDelete && root.Metadata.FindProperty(nameof(ISoftDelete.IsDeleted)) != null:
                var deleted = root.Property(nameof(ISoftDelete.IsDeleted));
                if (deleted.IsModified && deleted.OriginalValue is false && deleted.CurrentValue is true) return AuditTrailActions.SoftDeleted;
                if (deleted.IsModified && deleted.OriginalValue is true && deleted.CurrentValue is false) return AuditTrailActions.Restored;
                return AuditTrailActions.Modified;
            default: return AuditTrailActions.Modified; // Modified, or Unchanged with changed owned entities
        }
    }

    private static bool IsIgnored(IReadOnlyPropertyBase property)
    {
        if (property.FindAnnotation(AuditTrailPropertyExtensions.IgnoreAnnotation)?.Value is true) return true;
        if (property.PropertyInfo == null && property.FieldInfo == null) return false;
        return IgnoredByAttribute.GetValue(property, static p =>
        {
            // Attribute.IsDefined also finds the attribute on the overridden base property (MemberInfo.IsDefined does not)
            MemberInfo member = (MemberInfo?)p.PropertyInfo ?? p.FieldInfo!;
            return new StrongBox<bool>(Attribute.IsDefined(member, typeof(AuditIgnoreAttribute), inherit: true));
        }).Value;
    }

    /// <summary>Audit stamps and the aggregate version: listed only with <c>IncludeAuditFieldsInChanges</c>.</summary>
    private static bool IsStampField(object entity, string name) => name switch
    {
        nameof(ICreationAuditableEntity.CreatedAt) or nameof(ICreationAuditableEntity.CreatedBy) => entity is ICreationAuditableEntity,
        nameof(IModificationAuditableEntity.UpdatedAt) or nameof(IModificationAuditableEntity.UpdatedBy) => entity is IModificationAuditableEntity,
        nameof(ISoftDelete.DeletedAt) or nameof(ISoftDelete.DeletedBy) => entity is ISoftDelete,
        nameof(IAggregateRoot.Version) => entity is IAggregateRoot,
        _ => false
    };

    private static Guid? GetCorrelationId()
    {
        var traceId = Activity.Current?.TraceId;
        return traceId is { } id && id != default && Guid.TryParseExact(id.ToHexString(), "N", out var guid) ? guid : null;
    }

    /// <summary>
    /// The provider value (through the property's value converter) as a JSON element, so values are written as the
    /// database sees them and never through <see cref="object.ToString"/> (which would expose CLR type names).
    /// </summary>
    private static JsonElement? ToJson(IProperty property, object? value)
    {
        if (value == null) return null;
        try
        {
            var converter = property.GetTypeMapping().Converter;
            var provider = converter != null ? converter.ConvertToProvider(value) : value;
            return provider == null ? null : JsonSerializer.SerializeToElement(provider, provider.GetType(), Json);
        }
        catch (Exception ex) when (ex is NotSupportedException or JsonException or InvalidOperationException)
        {
            return JsonSerializer.SerializeToElement(UnserializableValue, Json);
        }
    }

    private static ValueTask AddToContext(List<AuditTrailEntry> rows, DbContext context)
    {
        if (context.Model.FindEntityType(typeof(AuditTrailEntry)) == null)
            throw new InvalidOperationException(
                $"WithChangeHistory() is enabled but {nameof(AuditTrailEntry)} is not part of the model of " +
                $"'{context.GetType().Name}'. Call modelBuilder.ApplyAuditTrail() in OnModelCreating, or register an " +
                $"{nameof(IAuditTrailSink)} that stores the entries elsewhere.");
        context.Set<AuditTrailEntry>().AddRange(rows);
        return ValueTask.CompletedTask;
    }

    // ===== after the save =====

    /// <summary>The save's result without the trail rows it inserted, so applications count their own entities.</summary>
    private static int WithoutTrailRows(DbContext context, PendingTrailState state, int result)
    {
        if (!state.Trackable) return result;
        var written = state.Rows.Count(r => context.Entry(r.Entry).State is EntityState.Unchanged or EntityState.Added);
        return Math.Max(0, result - written);
    }

    /// <summary>
    /// Replaces the placeholders of rows with temporary values. Returns <see langword="true"/> when rows tracked by
    /// the context changed and must be written by a second save (the state is then marked as fixing).
    /// </summary>
    private static bool FinishDeferred(DbContext context, PendingTrailState state)
    {
        var save = false;
        foreach (var row in state.Rows)
        {
            if (!row.HasDeferred) continue;
            var rowEntry = state.Trackable ? context.Entry(row.Entry) : null;
            // Still Added: the save ran with acceptAllChangesOnSuccess: false; a second save would insert everything again.
            if (rowEntry?.State == EntityState.Added || row.Root.State is EntityState.Added or EntityState.Detached) continue;

            row.Render(final: true);
            if (rowEntry is null or { State: EntityState.Detached }) continue; // written by a custom sink: only the instance changes
            rowEntry.Property(e => e.EntityKey).IsModified = true;
            rowEntry.Property(e => e.Changes).IsModified = true;
            save = true;
        }

        if (!save) return false;

        state.Fixing = true;
        return true;
    }

    /// <summary>
    /// The innermost save failed: drops its state and detaches its unsaved rows. A failing key fix-up save leaves the
    /// state to the save that runs it.
    /// </summary>
    private static void Clear(DbContext? context)
    {
        if (context == null || PendingStore.Top(context) is not { Fixing: false } state) return;
        PendingStore.Pop(context, state);
        if (!state.Trackable) return;
        foreach (var row in state.Rows)
        {
            var entry = context.Entry(row.Entry);
            if (entry.State == EntityState.Added) entry.State = EntityState.Detached;
        }
    }

    // ===== model =====

    private enum ValueMode { Current, Original, Diff, DiffFromNothing, DiffToNothing }

    private sealed class RowBuilder(EntityEntry root)
    {
        public EntityEntry Root { get; } = root;
        public List<(EntityEntry Entry, NamePath? Path)> Parts { get; } = [];
    }

    /// <summary>A value as JSON, or a temporary value read again once the save generated it.</summary>
    private readonly record struct Value(JsonElement? Json, object? Raw, PropertyEntry? Deferred)
    {
        public static readonly Value Null = new(null, null, null);

        public static Value Of(IProperty property, object? raw, bool masked) =>
            masked ? new Value(MaskedJson, raw, null) : new Value(ToJson(property, raw), raw, null);

        public static Value Later(PropertyEntry property) => new(null, null, property);

        public JsonElement? Resolve(bool final) =>
            Deferred == null ? Json
            : final && !Deferred.IsTemporary ? ToJson(Deferred.Metadata, Deferred.CurrentValue)
            : GeneratedJson;
    }

    private readonly record struct KeyValue(string Name, Value Value);

    private sealed record Change(NamePath Name, bool IsDiff, Value Old, Value New)
    {
        public static Change Single(NamePath name, Value value) => new(name, false, Value.Null, value);
        public static Change Diff(NamePath name, Value old, Value @new) => new(name, true, old, @new);
        public bool HasDeferred => New.Deferred != null || Name.HasDeferred;
    }

    /// <summary>
    /// A dotted property path; an owned collection element carries its key (<c>Stops[3]</c>), which may only be known
    /// after the save.
    /// </summary>
    private sealed class NamePath(NamePath? parent, string segment, EntityEntry? element = null, IReadOnlyList<IProperty>? elementKey = null)
    {
        private static int _ordinal;
        private readonly int _id = element == null ? 0 : Interlocked.Increment(ref _ordinal);

        public bool HasDeferred => parent?.HasDeferred == true ||
            (element != null && elementKey!.Any(p => element.Property(p).IsTemporary));

        public string Render(bool final)
        {
            var text = parent == null ? segment : parent.Render(final) + "." + segment;
            if (element == null) return text;
            if (elementKey!.Count == 0) return text + "[]";
            if (!final && elementKey.Any(p => element.Property(p).IsTemporary)) return $"{text}[{GeneratedPlaceholder}:{_id}]";

            var values = elementKey.Select(p => ToJson(p, element.Property(p).CurrentValue)).ToArray();
            return elementKey.Count == 1
                ? $"{text}[{values[0]?.GetRawText() ?? "null"}]"
                : $"{text}[{JsonSerializer.Serialize(elementKey.Select((p, i) => (p.Name, values[i])).ToDictionary(x => x.Name, x => x.Item2), Json)}]";
        }
    }

    private sealed class TrailRow(AuditTrailEntry entry, EntityEntry root, Dictionary<string, Change> changes, KeyValue[] key)
    {
        public AuditTrailEntry Entry { get; } = entry;
        public EntityEntry Root { get; } = root;
        public bool HasDeferred { get; } = key.Any(k => k.Value.Deferred != null) || changes.Values.Any(c => c.HasDeferred);

        public void Render(bool final)
        {
            Entry.EntityKey = JsonSerializer.Serialize(
                key.ToDictionary(k => k.Name, k => k.Value.Resolve(final), StringComparer.Ordinal), Json);

            if (changes.Count == 0)
            {
                Entry.Changes = null;
                return;
            }

            var rendered = new SortedDictionary<string, object?>(StringComparer.Ordinal);
            foreach (var change in changes.Values)
            {
                rendered[change.Name.Render(final)] = change.IsDiff
                    ? new SortedDictionary<string, JsonElement?>(StringComparer.Ordinal)
                    {
                        ["new"] = change.New.Resolve(final),
                        ["old"] = change.Old.Resolve(final)
                    }
                    : change.New.Resolve(final);
            }

            Entry.Changes = JsonSerializer.Serialize(rendered, Json);
        }
    }

    private sealed class PendingTrailState(List<TrailRow> rows, bool trackable)
    {
        public List<TrailRow> Rows { get; } = rows;
        public bool Trackable { get; } = trackable;
        public List<AuditTrailEntry> Entries { get; } = rows.Select(r => r.Entry).ToList();
        public bool Fixing { get; set; }

        /// <summary>The save failed without a failure callback (concurrency conflict); the next capture drops it.</summary>
        public bool Failed { get; set; }
    }
}
