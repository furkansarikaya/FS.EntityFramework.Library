using FS.EntityFramework.Library.Common;
using System.Runtime.CompilerServices;
using FS.EntityFramework.Library.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.ChangeTracking;
using Microsoft.Extensions.Logging;

namespace FS.EntityFramework.Library.Events;

/// <summary>
/// The events of a context waiting for their <see cref="IDomainEventPostSaveHandler{TDomainEvent}"/>s: those dispatched
/// by the save in progress, and those of saves that ran in a transaction that has not been committed yet, grouped by
/// that transaction. A group is dispatched only for the commit of its own transaction and never after a rollback:
/// groups whose transaction ended without a dispatch are discarded (with a warning) by the next save or unit of work
/// transaction of the context. Post-save events follow unaccepted changes: a group whose save left its changes
/// unaccepted (<c>SaveChanges(acceptAllChangesOnSuccess: false)</c>, the execution strategy retry pattern) is not
/// discarded while those changes are still pending; the next save writes them again and takes the group over. The
/// events of a failed save follow the same rule (<see cref="Fail"/>). Kept per context instance (weak keys: contexts stay collectable) and cleared when a
/// pooled context returns to the pool.
/// </summary>
internal static class PostSaveDomainEvents
{
    internal const string LoggerCategory = "FS.EntityFramework.Library.Events.PostSaveDomainEvents";

    /// <summary>The transaction a group of events waits for: an EF Core transaction id or an ambient transaction's local id.</summary>
    internal readonly record struct TransactionKey(Guid? DbTransaction, string? AmbientTransaction);

    private sealed class Group(TransactionKey key)
    {
        public TransactionKey Key { get; } = key;
        public List<IDomainEvent> Events { get; } = [];

        /// <summary>The ambient transaction of the group committed (set from its <c>TransactionCompleted</c> event).</summary>
        public bool Committed { get; set; }

        /// <summary>
        /// The changes the group's last save wrote without accepting them, with their state then; <see langword="null"/>
        /// when the save accepted its changes.
        /// </summary>
        public List<(EntityEntry Entry, EntityState State)>? Unaccepted { get; set; }

        /// <summary>The group's transaction ended uncommitted but its changes are still pending: the next save takes it over.</summary>
        public bool Carried { get; set; }

        /// <summary>
        /// The events of a save that failed (<see cref="Fail"/>): they wait for no transaction, and are dropped without a
        /// warning when their changes are given up.
        /// </summary>
        public bool FromFailedSave { get; init; }

        /// <summary>The state of each event's source entity when the event's save completed.</summary>
        public Dictionary<IDomainEvent, EntityState> SourceStates { get; } = new(ReferenceEqualityComparer.Instance);

        /// <summary>
        /// Whether a change written by the group's save is still pending: still tracked by the context (not cleared;
        /// an entry keeps its state after <c>ChangeTracker.Clear()</c>) and still in the state it was saved in (not
        /// accepted).
        /// </summary>
        public bool ChangesStillPending(DbContext context)
        {
            if (Unaccepted == null)
                return false;
            var tracked = new HashSet<object>(context.ChangeTracker.Entries().Select(e => e.Entity), ReferenceEqualityComparer.Instance);
            return Unaccepted.Exists(u => u.Entry.State == u.State && tracked.Contains(u.Entry.Entity));
        }
    }

    private sealed class State
    {
        public readonly Lock Sync = new();
        public List<IDomainEvent>? Saving;
        public readonly List<Group> Deferred = [];

        /// <summary>The entity each dispatched event came from (weak keys: events stay collectable).</summary>
        public readonly ConditionalWeakTable<IDomainEvent, object> Sources = new();
    }

    private static readonly ConditionalWeakTable<DbContext, State> States = new();

    /// <summary>
    /// Records the events the current save dispatched (after all dispatch passes succeeded) and the entity each came
    /// from.
    /// </summary>
    internal static void Saving(DbContext context, List<IDomainEvent> events, List<(IDomainEvent Event, object Source)>? sources = null)
    {
        var state = States.GetOrCreateValue(context);
        state.Saving = events;
        if (sources == null)
            return;
        foreach (var (domainEvent, source) in sources)
            state.Sources.AddOrUpdate(domainEvent, source);
    }

    /// <summary>
    /// Whether events of an earlier save wait to be taken over by the next save (its transaction ended uncommitted and
    /// its changes are still pending, see <see cref="DiscardStale"/>).
    /// </summary>
    internal static bool HasCarried(DbContext context)
    {
        if (!States.TryGetValue(context, out var state))
            return false;
        lock (state.Sync)
            return state.Deferred.Exists(g => g.Carried && g.Events.Count > 0);
    }

    /// <summary>Takes (and forgets) the events of the current save; <see langword="null"/> when there are none.</summary>
    internal static List<IDomainEvent>? TakeSaved(DbContext? context)
    {
        if (context == null || !States.TryGetValue(context, out var state) || state.Saving == null)
            return null;
        var saved = state.Saving;
        state.Saving = null;
        return saved;
    }

    /// <summary>
    /// The save in progress failed (<c>SaveChangesFailed</c>, <c>SaveChangesCanceled</c>, a concurrency conflict, or an
    /// exception while saving): its dispatched events follow its changes, which stay unaccepted. They are kept as a
    /// group that the next save takes over while those changes are still pending (a retry writes them, see
    /// <see cref="DiscardStale"/>), and dropped when the application gives the changes up (clears or accepts them,
    /// reloads the entity). Should the failure be suppressed and the save complete after all, its own
    /// <c>SavedChanges</c> takes the group over.
    /// </summary>
    internal static void Fail(DbContext? context)
    {
        if (context == null || TakeSaved(context) is not { Count: > 0 } events)
            return;

        var state = States.GetOrCreateValue(context);
        var unaccepted = UnacceptedChanges(context);
        lock (state.Sync)
        {
            // The default key matches no transaction: the group is re-examined by every save until it is taken over
            var group = new Group(default) { Carried = true, Unaccepted = unaccepted, FromFailedSave = true };
            group.Events.AddRange(events);
            foreach (var domainEvent in events)
            {
                if (state.Sources.TryGetValue(domainEvent, out var source))
                    group.SourceStates[domainEvent] = context.Entry(source).State;
            }
            state.Deferred.Add(group);
        }
    }

    /// <summary>
    /// The transaction a save of <paramref name="context"/> runs in when the save did not start it: one begun on the
    /// context (<c>Database.CurrentTransaction</c>) or an ambient <see cref="System.Transactions.Transaction"/>; its
    /// commit is unknown to the save, so post-save handlers must wait. <see langword="null"/> when there is none.
    /// </summary>
    internal static TransactionKey? CurrentTransaction(DbContext context)
    {
        if (context.Database.CurrentTransaction is { } transaction)
            return new TransactionKey(transaction.TransactionId, null);
        return System.Transactions.Transaction.Current is { } ambient
            ? new TransactionKey(null, ambient.TransactionInformation.LocalIdentifier)
            : null;
    }

    /// <summary>
    /// The changes a save left unaccepted (<c>acceptAllChangesOnSuccess: false</c>), read in <c>SavedChanges</c>;
    /// <see langword="null"/> when it accepted them.
    /// </summary>
    internal static List<(EntityEntry Entry, EntityState State)>? UnacceptedChanges(DbContext context)
    {
        List<(EntityEntry, EntityState)>? pending = null;
        foreach (var entry in context.ChangeTracker.Entries())
        {
            if (entry.State is EntityState.Added or EntityState.Modified or EntityState.Deleted)
                (pending ??= []).Add((entry, entry.State));
        }

        return pending;
    }

    /// <summary>Takes (and forgets) the events of the groups the current save takes over (see <see cref="DiscardStale"/>).</summary>
    internal static List<IDomainEvent>? TakeCarried(DbContext context)
    {
        if (!States.TryGetValue(context, out var state))
            return null;
        lock (state.Sync)
        {
            List<IDomainEvent>? events = null;
            for (var i = 0; i < state.Deferred.Count; i++)
            {
                if (!state.Deferred[i].Carried)
                    continue;
                (events ??= []).AddRange(state.Deferred[i].Events);
                state.Deferred.RemoveAt(i--);
            }

            return events;
        }
    }

    /// <summary>Holds events until <paramref name="key"/>'s transaction is committed (discarded on rollback).</summary>
    internal static void Defer(DbContext context, TransactionKey key, List<IDomainEvent> events,
        List<(EntityEntry Entry, EntityState State)>? unaccepted = null)
    {
        var state = States.GetOrCreateValue(context);
        lock (state.Sync)
        {
            var group = state.Deferred.Find(g => g.Key == key);
            if (group == null)
            {
                group = new Group(key);
                state.Deferred.Add(group);
                if (key.AmbientTransaction != null && System.Transactions.Transaction.Current is { } ambient)
                {
                    // An aborted ambient transaction discards its events; a committed one marks them for
                    // DispatchPostSaveDomainEventsAsync(context)
                    ambient.TransactionCompleted += (_, e) =>
                    {
                        lock (state.Sync)
                        {
                            if (e.Transaction?.TransactionInformation.Status == System.Transactions.TransactionStatus.Committed)
                                group.Committed = true;
                            else
                                state.Deferred.Remove(group);
                        }
                    };
                }
            }

            group.Events.AddRange(events);
            group.Unaccepted = unaccepted;
            foreach (var domainEvent in events)
            {
                if (state.Sources.TryGetValue(domainEvent, out var source))
                    group.SourceStates[domainEvent] = context.Entry(source).State;
            }
        }
    }

    /// <summary>Takes (and forgets) the events held for <paramref name="key"/>'s transaction.</summary>
    internal static List<IDomainEvent>? Take(DbContext context, TransactionKey key)
    {
        if (!States.TryGetValue(context, out var state))
            return null;
        lock (state.Sync)
        {
            var index = state.Deferred.FindIndex(g => g.Key == key);
            if (index < 0)
                return null;
            var events = state.Deferred[index].Events;
            state.Deferred.RemoveAt(index);
            return events;
        }
    }

    /// <summary>Takes (and forgets) the events of every committed ambient transaction.</summary>
    private static List<IDomainEvent>? TakeCommittedAmbient(DbContext context)
    {
        if (!States.TryGetValue(context, out var state))
            return null;
        lock (state.Sync)
        {
            List<IDomainEvent>? events = null;
            foreach (var group in state.Deferred.Where(g => g.Committed).ToList())
            {
                (events ??= []).AddRange(group.Events);
                state.Deferred.Remove(group);
            }

            return events;
        }
    }

    /// <summary>Discards every held event; returns their number.</summary>
    internal static int DiscardAll(DbContext context)
    {
        if (!States.TryGetValue(context, out var state))
            return 0;
        lock (state.Sync)
        {
            var count = state.Deferred.Sum(g => g.Events.Count);
            state.Deferred.Clear();
            return count;
        }
    }

    /// <summary>
    /// Discards, with a warning, the events held for transactions other than the current one: their transaction
    /// ended (committed or rolled back, the library cannot tell) without a dispatch, so their handlers must not run
    /// later on another transaction's commit. A group whose changes were saved without being accepted and are still
    /// pending is kept instead and marked to be taken over by the next save, which writes those changes again (retry
    /// in a new transaction). Called at the start of a save and of a unit of work transaction.
    /// </summary>
    internal static void DiscardStale(DbContext context)
    {
        if (!States.TryGetValue(context, out var state))
            return;

        var current = CurrentTransaction(context);
        int discarded;
        lock (state.Sync)
        {
            discarded = 0;
            for (var i = state.Deferred.Count - 1; i >= 0; i--)
            {
                var group = state.Deferred[i];
                if (group.Key == current)
                    continue;
                group.Carried = group.ChangesStillPending(context);
                if (group.Carried)
                {
                    // Per event: only while its own entity is still tracked as it was saved (not detached, not set to
                    // Unchanged by hand) is its change written again; the other events of the group are not affected
                    var dropped = group.Events.RemoveAll(e => !SourceStillPending(context, state, group, e));
                    if (!group.FromFailedSave)
                        discarded += dropped;
                    continue;
                }
                // The events of a failed save whose changes were given up go silently: no transaction was missed
                if (!group.FromFailedSave)
                    discarded += group.Events.Count;
                state.Deferred.RemoveAt(i);
            }
        }

        if (discarded == 0)
            return;

        using var services = DbContextServiceScopes.Acquire(context);
        services.Get<ILoggerFactory>()?.CreateLogger(LoggerCategory).LogWarning(
            "Discarded {Count} post-save domain event(s) held for a transaction that ended without " +
            "DispatchPostSaveDomainEventsAsync: their post-save handlers do not run. Dispatch them right after the commit.",
            discarded);
    }

    private static bool SourceStillPending(DbContext context, State state, Group group, IDomainEvent domainEvent) =>
        !group.SourceStates.TryGetValue(domainEvent, out var saved) ||
        (state.Sources.TryGetValue(domainEvent, out var source) && context.Entry(source).State == saved);

    /// <summary>Forgets everything (a pooled context returned to the pool).</summary>
    internal static void Reset(DbContext context) => States.Remove(context);

    /// <summary>
    /// Runs the post-save handlers of the events held for <paramref name="key"/>'s (committed) transaction, or, when
    /// <paramref name="key"/> is <see langword="null"/>, of the committed ambient transactions, through the context's
    /// <see cref="IDomainEventDispatcher"/> (resolved from the scope that resolved the context).
    /// </summary>
    internal static async Task DispatchAsync(DbContext context, TransactionKey? key, CancellationToken cancellationToken)
    {
        var events = key is { } transaction ? Take(context, transaction) : TakeCommittedAmbient(context);
        if (events is not { Count: > 0 })
            return;

        await using var services = DbContextServiceScopes.Acquire(context);
        if (services.Get<IDomainEventDispatcher>() is { } dispatcher)
            await dispatcher.DispatchAfterSaveAsync(events, cancellationToken);
    }
}
