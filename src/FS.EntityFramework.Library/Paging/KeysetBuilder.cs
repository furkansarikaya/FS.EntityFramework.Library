using System.Linq.Expressions;
using System.Reflection;

namespace FS.EntityFramework.Library.Paging;

/// <summary>
/// The sort keys of a keyset (seek) page, in order: <c>keys =&gt; keys.Descending(o =&gt; o.CreatedAt).Ascending(o =&gt; o.Number)</c>.
/// The entity's primary key properties that are not listed are appended (ascending) as tie-breakers, so the order is
/// always total and a page boundary never skips or repeats a row.
/// </summary>
/// <typeparam name="T">The entity type.</typeparam>
/// <remarks>
/// A key must be a mapped, non-nullable scalar property of the entity itself (<c>o =&gt; o.CreatedAt</c>; no
/// navigations, methods or computed members) without a configured value converter, of a type with a defined order:
/// numbers, <see cref="string"/>, <see cref="Guid"/>, <see cref="DateTime"/>, <see cref="DateTimeOffset"/>,
/// <see cref="DateOnly"/>, <see cref="TimeOnly"/>, <see cref="TimeSpan"/> or an enum. Anything else is rejected
/// with an <see cref="ArgumentException"/> when the page is requested.
/// </remarks>
public sealed class KeysetBuilder<T>
{
    private readonly List<KeysetKey> _keys = [];

    /// <summary>Adds an ascending key.</summary>
    /// <typeparam name="TValue">The key type.</typeparam>
    /// <param name="selector">The property, for example <c>o =&gt; o.Number</c>.</param>
    /// <returns>This builder.</returns>
    public KeysetBuilder<T> Ascending<TValue>(Expression<Func<T, TValue>> selector) => Add(selector, descending: false);

    /// <summary>Adds a descending key.</summary>
    /// <typeparam name="TValue">The key type.</typeparam>
    /// <param name="selector">The property, for example <c>o =&gt; o.CreatedAt</c>.</param>
    /// <returns>This builder.</returns>
    public KeysetBuilder<T> Descending<TValue>(Expression<Func<T, TValue>> selector) => Add(selector, descending: true);

    /// <summary>The keys in order.</summary>
    internal IReadOnlyList<KeysetKey> Keys => _keys;

    /// <summary>Adds a key by property name (dynamic sorts); returns <see langword="false"/> when it is already a key.</summary>
    internal bool TryAdd(string propertyName, bool descending)
    {
        if (_keys.Exists(key => key.PropertyName == propertyName))
            return false;
        _keys.Add(new KeysetKey(propertyName, descending));
        return true;
    }

    private KeysetBuilder<T> Add<TValue>(Expression<Func<T, TValue>> selector, bool descending)
    {
        ArgumentNullException.ThrowIfNull(selector);
        var body = selector.Body is UnaryExpression { NodeType: ExpressionType.Convert or ExpressionType.ConvertChecked } conversion
            ? conversion.Operand
            : selector.Body;
        if (body is not MemberExpression { Member: PropertyInfo or FieldInfo } member || member.Expression != selector.Parameters[0])
            throw new ArgumentException(
                "A keyset key must be a property of the entity itself, for example o => o.CreatedAt.", nameof(selector));

        if (!TryAdd(member.Member.Name, descending))
            throw new ArgumentException($"The keyset key '{member.Member.Name}' is listed more than once.", nameof(selector));
        return this;
    }
}

/// <summary>One keyset sort key: a property of the entity and its direction.</summary>
/// <param name="PropertyName">The CLR property name.</param>
/// <param name="Descending">Whether the key is sorted in descending order.</param>
internal readonly record struct KeysetKey(string PropertyName, bool Descending);
