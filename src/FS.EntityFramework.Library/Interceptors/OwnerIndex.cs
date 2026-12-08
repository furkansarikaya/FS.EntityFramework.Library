using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.ChangeTracking;
using Microsoft.EntityFrameworkCore.Metadata;

namespace FS.EntityFramework.Library.Interceptors;

/// <summary>
/// The tracked entries by entity type and primary key, built once per save (only when an owned entity changed), so
/// finding the root of every changed owned entity is linear in the number of tracked entries.
/// </summary>
/// <remarks>
/// Starting from the roots and walking their owned navigations would not find removed owned entities (no longer
/// referenced); the ownership foreign key of an owned entry is its owner's primary key, also when it is deleted.
/// </remarks>
internal sealed class OwnerIndex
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
        while (current.Metadata.FindOwnership() != null)
        {
            if (FindOwner(current) is not { } owner)
                return null;
            current = owner;
        }

        return current;
    }

    /// <summary>The tracked direct owner of <paramref name="owned"/>, or <see langword="null"/>.</summary>
    public EntityEntry? FindOwner(EntityEntry owned)
    {
        if (owned.Metadata.FindOwnership() is not { } ownership)
            return null;
        var values = new KeyValues(ownership.PrincipalKey.Properties, ownership.Properties.Select(p => owned.Property(p).CurrentValue).ToArray());
        return _byKey.TryGetValue((ownership.PrincipalEntityType.GetRootType(), values), out var owner) ? owner : null;
    }
}

/// <summary>
/// Key values compared element by element with the key properties' key value comparers (as EF Core compares keys:
/// byte arrays by content, converted types by their comparer).
/// </summary>
internal readonly struct KeyValues(IReadOnlyList<IProperty> properties, object?[] values) : IEquatable<KeyValues>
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
