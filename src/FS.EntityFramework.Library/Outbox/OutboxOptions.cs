using System.Text.Json;

namespace FS.EntityFramework.Library.Outbox;

/// <summary>
/// Configuration of the transactional outbox (<c>WithOutbox(options =&gt; ...)</c>): type keys, serialization,
/// retries and leases. One instance per container.
/// </summary>
public sealed class OutboxOptions
{
    private readonly Dictionary<string, Type> _types = new(StringComparer.Ordinal);
    private readonly Dictionary<Type, string> _keys = [];

    /// <summary>
    /// Failed publish attempts after which a message is dead-lettered (<see cref="OutboxMessage.DeadLetteredAt"/>).
    /// Default 10; must be positive.
    /// </summary>
    public int MaxAttempts { get; set; } = 10;

    /// <summary>
    /// How long a claim keeps other processors away from a message. Choose it longer than a publish takes: after it
    /// expires another processor may claim and publish the message again. Default one minute; must be positive.
    /// </summary>
    public TimeSpan LeaseDuration { get; set; } = TimeSpan.FromMinutes(1);

    /// <summary>
    /// How long a message waits after its n-th failed publish (the argument is <see cref="OutboxMessage.Attempts"/>,
    /// 1 after the first failure) before a processor takes it again. Default: exponential,
    /// <c>min(2^n seconds, 5 minutes)</c>. Zero or negative values retry on the next run; values above
    /// <see cref="MaxRetryDelay"/> are limited to it, and a delegate that throws falls back to
    /// <see cref="DefaultRetryDelay"/>. Must not be <see langword="null"/>.
    /// </summary>
    public Func<int, TimeSpan> RetryDelay { get; set; } = DefaultRetryDelay;

    /// <summary>The longest delay <see cref="RetryDelay"/> can set: one day.</summary>
    public static readonly TimeSpan MaxRetryDelay = TimeSpan.FromDays(1);

    /// <summary>The default <see cref="RetryDelay"/>: 2, 4, 8, ... seconds, at most 5 minutes.</summary>
    /// <param name="attempts">The failed attempts so far (1 or more).</param>
    /// <returns>The delay before the next attempt.</returns>
    public static TimeSpan DefaultRetryDelay(int attempts) =>
        attempts >= 9 ? TimeSpan.FromMinutes(5) : TimeSpan.FromSeconds(Math.Min(Math.Pow(2, Math.Max(attempts, 0)), 300));

    /// <summary>
    /// Serializer settings for payloads (writing and reading); <see cref="JsonSerializerDefaults.Web"/> by default.
    /// Change them only together with the stored payloads.
    /// </summary>
    public JsonSerializerOptions JsonSerializerOptions { get; } = new(JsonSerializerDefaults.Web);

    /// <summary>
    /// Registers the stable key stored for <typeparamref name="TEvent"/> (for example <c>"orders.placed.v1"</c>). Keys
    /// outlive deployments and renames, so the CLR type name is never stored. One key per type, one type per key.
    /// </summary>
    /// <typeparam name="TEvent">The integration event type.</typeparam>
    /// <param name="typeKey">The key, at most <see cref="OutboxMessage.MaxTypeLength"/> characters.</param>
    /// <returns>These options, for chaining.</returns>
    /// <exception cref="ArgumentException">The key is empty, too long, or already used; or the type already has a key.</exception>
    public OutboxOptions RegisterType<TEvent>(string typeKey) where TEvent : IIntegrationEvent
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(typeKey);
        if (typeKey.Length > OutboxMessage.MaxTypeLength)
            throw new ArgumentException($"Outbox type keys are at most {OutboxMessage.MaxTypeLength} characters.", nameof(typeKey));
        if (_types.ContainsKey(typeKey))
            throw new ArgumentException($"The outbox type key '{typeKey}' is already registered.", nameof(typeKey));
        if (_keys.TryGetValue(typeof(TEvent), out var existing))
            throw new ArgumentException($"{typeof(TEvent).FullName} already has the outbox type key '{existing}'.", nameof(typeKey));

        _types.Add(typeKey, typeof(TEvent));
        _keys.Add(typeof(TEvent), typeKey);
        return this;
    }

    internal bool TryGetType(string typeKey, out Type type) => _types.TryGetValue(typeKey, out type!);

    internal bool TryGetKey(Type eventType, out string typeKey) => _keys.TryGetValue(eventType, out typeKey!);
}

/// <summary>
/// Maps integration event types to the stable keys stored in <see cref="OutboxMessage.Type"/> and back. The default
/// uses <see cref="OutboxOptions.RegisterType{TEvent}"/>; register your own implementation to replace it.
/// </summary>
public interface IOutboxTypeResolver
{
    /// <summary>The key stored for <paramref name="eventType"/>.</summary>
    /// <param name="eventType">The runtime type of the integration event.</param>
    /// <returns>The stable type key.</returns>
    /// <exception cref="InvalidOperationException">The type has no key; the save is aborted.</exception>
    string GetTypeKey(Type eventType);

    /// <summary>The type to deserialize a stored message into.</summary>
    /// <param name="typeKey">The stored key.</param>
    /// <returns>A type implementing <see cref="IIntegrationEvent"/>.</returns>
    /// <exception cref="InvalidOperationException">The key is unknown; the message is dead-lettered.</exception>
    Type ResolveType(string typeKey);
}

/// <summary>The default <see cref="IOutboxTypeResolver"/>: the keys registered in <see cref="OutboxOptions"/>.</summary>
internal sealed class OutboxTypeResolver(OutboxOptions options) : IOutboxTypeResolver
{
    public string GetTypeKey(Type eventType) => options.TryGetKey(eventType, out var key)
        ? key
        : throw new InvalidOperationException(
            $"The integration event type {eventType.FullName} has no outbox type key. Register one with " +
            $"WithOutbox(o => o.RegisterType<{eventType.Name}>(\"<stable key>\")).");

    public Type ResolveType(string typeKey) => options.TryGetType(typeKey, out var type)
        ? type
        : throw new InvalidOperationException($"The outbox type key '{typeKey}' is not registered.");
}
