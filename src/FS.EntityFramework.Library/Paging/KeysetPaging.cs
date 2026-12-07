using System.Diagnostics.CodeAnalysis;
using FS.EntityFramework.Library.Infrastructure;
using System.Buffers;
using System.Buffers.Text;
using System.Linq.Expressions;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using FS.EntityFramework.Library.Extensions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata;

namespace FS.EntityFramework.Library.Paging;

/// <summary>
/// Composite keyset (seek) paging shared by <c>BaseRepository</c> and <c>DomainRepository</c>: orders by the keys
/// (primary key appended), filters with <c>(k1 &gt; @k1) OR (k1 = @k1 AND k2 &gt; @k2) ...</c> where every cursor
/// value is a query parameter, reads one extra row to know whether there is more, and encodes the first and last row
/// as opaque cursors.
/// </summary>
/// <remarks>
/// A cursor is Base64Url of <c>{"v":1,"k":[values],"h":checksum}</c>. The checksum covers the entity type, the key
/// names and directions and the values: it detects a cursor used with other sort keys and accidental corruption.
/// It is <b>not</b> a signature: anyone can build a valid cursor. That is harmless because a cursor only chooses
/// where a page starts inside the query the application built (its filters and query filters still apply), and its
/// values are bound as typed parameters, never SQL text. Sign or encrypt cursors in the application if their values
/// must not be visible to or chosen by clients.
/// </remarks>
[RequiresUnreferencedCode("Reflects over user-defined types and builds expressions at run time; members that are only reached this way may be trimmed.")]
[RequiresDynamicCode("Builds generic types, methods and expressions at run time; the code they need may not be available with native AOT.")]
internal static class KeysetPaging
{
    /// <summary>Longer cursors are rejected before decoding (the cursor is usually untrusted input).</summary>
    internal const int MaxCursorLength = 4096;

    private const string InvalidCursor = "The keyset cursor is malformed or was not issued for these sort keys.";

    private static readonly MethodInfo StringCompare = typeof(string).GetMethod(nameof(string.Compare), [typeof(string), typeof(string)])!;

    private static readonly MethodInfo OrderByMethod = QueryableMethod(nameof(Queryable.OrderBy));
    private static readonly MethodInfo OrderByDescendingMethod = QueryableMethod(nameof(Queryable.OrderByDescending));
    private static readonly MethodInfo ThenByMethod = QueryableMethod(nameof(Queryable.ThenBy));
    private static readonly MethodInfo ThenByDescendingMethod = QueryableMethod(nameof(Queryable.ThenByDescending));

    private static MethodInfo QueryableMethod(string name) =>
        typeof(Queryable).GetMethods().Single(m => m.Name == name && m.GetParameters().Length == 2);

    /// <summary>Reads one keyset page of <paramref name="query"/> (filtered, not ordered, not paged).</summary>
    /// <exception cref="ArgumentException">A key is not supported, or a cursor is malformed or for other keys.</exception>
    internal static async Task<ICursorPaginate<T, string>> PageAsync<T>(
        IQueryable<T> query,
        IEntityType entityType,
        IReadOnlyList<KeysetKey> requestedKeys,
        int pageSize,
        string? afterCursor,
        string? beforeCursor,
        CancellationToken cancellationToken) where T : class
    {
        var keys = ResolveKeys(entityType, requestedKeys);
        var backward = beforeCursor != null;
        var cursor = afterCursor ?? beforeCursor;
        var values = cursor == null ? null : Decode(cursor, entityType, keys, backward ? "beforeCursor" : "afterCursor");

        var parameter = Expression.Parameter(typeof(T), "e");
        var members = keys.ConvertAll(key => (Expression)Expression.MakeMemberAccess(parameter, key.Member));

        if (values != null)
            query = query.Where(Expression.Lambda<Func<T, bool>>(SeekPredicate(keys, members, values, backward), parameter));

        for (var i = 0; i < keys.Count; i++)
        {
            // Backward paging reads the rows before the cursor nearest first (reversed order), then flips them
            var descending = keys[i].Descending != backward;
            var method = i == 0
                ? descending ? OrderByDescendingMethod : OrderByMethod
                : descending ? ThenByDescendingMethod : ThenByMethod;
            query = (IQueryable<T>)method.MakeGenericMethod(typeof(T), members[i].Type)
                .Invoke(null, [query, Expression.Lambda(members[i], parameter)])!;
        }

        var items = await query.Take(pageSize == int.MaxValue ? pageSize : pageSize + 1).ToListAsync(cancellationToken);
        var hasMore = items.Count > pageSize;
        if (hasMore)
            items.RemoveAt(items.Count - 1);
        if (backward)
            items.Reverse();

        return new CursorPaginate<T, string>
        {
            Items = items,
            Size = pageSize,
            FirstCursor = items.Count > 0 ? Encode(items[0], entityType, keys) : null,
            LastCursor = items.Count > 0 ? Encode(items[^1], entityType, keys) : null,
            // Same convention as GetCursorPagedAsync: a given cursor means there is a page on the side it came from
            HasNext = backward || hasMore,
            HasPrevious = backward ? hasMore : cursor != null
        };
    }

    /// <summary>
    /// The property named <paramref name="propertyName"/> when it can be a keyset key (for dynamic sorts, which skip
    /// what cannot be a key instead of throwing).
    /// </summary>
    internal static bool CanBeKey(IEntityType entityType, string propertyName) =>
        entityType.FindProperty(propertyName) is { } property && Unsupported(property) == null;

    private sealed record ResolvedKey(IProperty Property, MemberInfo Member, bool Descending);

    private static List<ResolvedKey> ResolveKeys(IEntityType entityType, IReadOnlyList<KeysetKey> requested)
    {
        var primaryKey = entityType.FindPrimaryKey()
                         ?? throw new InvalidOperationException($"Keyset paging needs a primary key; '{entityType.DisplayName()}' has none.");
        var keys = new List<ResolvedKey>(requested.Count + primaryKey.Properties.Count);
        foreach (var key in requested)
            keys.Add(Resolve(entityType, entityType.FindProperty(key.PropertyName), key.PropertyName, key.Descending));

        // Tie-breakers: the primary key makes the order total
        foreach (var property in primaryKey.Properties)
        {
            if (!keys.Exists(key => key.Property == property))
                keys.Add(Resolve(entityType, property, property.Name, descending: false));
        }

        return keys;
    }

    private static ResolvedKey Resolve(IEntityType entityType, IProperty? property, string name, bool descending)
    {
        if (property == null)
            throw new ArgumentException($"The keyset key '{name}' is not a mapped property of '{entityType.DisplayName()}'.");
        if (Unsupported(property) is { } reason)
            throw new ArgumentException($"The keyset key '{name}' {reason}.");
        return new ResolvedKey(property, (MemberInfo?)property.PropertyInfo ?? property.FieldInfo!, descending);
    }

    /// <summary>Why <paramref name="property"/> cannot be a keyset key, or <see langword="null"/>.</summary>
    private static string? Unsupported(IProperty property)
    {
        if (property.IsShadowProperty() || (property.PropertyInfo == null && property.FieldInfo == null))
            return "is a shadow property";
        // NULL has no provider-independent order (first on SQL Server and SQLite, last on PostgreSQL) and never
        // compares equal, so a nullable key would skip or repeat rows
        if (property.IsNullable)
            return "is nullable; nullable keys are not supported";
        if (property.GetValueConverter() != null)
            return "has a value converter; the database order may differ from the value order";
        return IsOrderedType(property.ClrType) ? null : $"has type '{property.ClrType.Name}', which has no supported order";
    }

    private static bool IsOrderedType(Type type) =>
        type.IsEnum || type == typeof(string) || type == typeof(Guid) || type == typeof(decimal) ||
        type == typeof(DateTime) || type == typeof(DateTimeOffset) || type == typeof(DateOnly) || type == typeof(TimeOnly) ||
        type == typeof(TimeSpan) ||
        (type.IsPrimitive && type != typeof(bool) && type != typeof(char) && type != typeof(nint) && type != typeof(nuint));

    /// <summary><c>(k1 &gt; @v1) OR (k1 = @v1 AND k2 &gt; @v2) OR ...</c>, mirrored for descending keys and backward paging.</summary>
    private static Expression SeekPredicate(List<ResolvedKey> keys, List<Expression> members, object[] values, bool backward)
    {
        Expression? result = null;
        Expression? equalPrefix = null;
        for (var i = 0; i < keys.Count; i++)
        {
            // A parameter, never a constant: one query plan for every page, and the value stays out of the SQL text
            var value = QueryParameter.Bind(values[i], members[i].Type);
            var greater = keys[i].Descending == backward;
            var comparison = Compare(members[i], value, greater);
            var branch = equalPrefix == null ? comparison : Expression.AndAlso(equalPrefix, comparison);
            result = result == null ? branch : Expression.OrElse(result, branch);

            var equal = Expression.Equal(members[i], value);
            equalPrefix = equalPrefix == null ? equal : Expression.AndAlso(equalPrefix, equal);
        }

        return result!;
    }

    private static Expression Compare(Expression member, Expression value, bool greater)
    {
        var comparison = greater ? ExpressionType.GreaterThan : ExpressionType.LessThan;
        var type = member.Type;

        // string has no < and > operators: string.Compare(a, b) > 0 is translated to a > b
        if (type == typeof(string))
            return Expression.MakeBinary(comparison, Expression.Call(StringCompare, member, value), Expression.Constant(0));

        // Enums have no < and > operators, and byte/sbyte none in expression trees: compare as the (wider) number
        if (type.IsEnum || type == typeof(byte) || type == typeof(sbyte))
        {
            var number = type.IsEnum ? Enum.GetUnderlyingType(type) : typeof(int);
            if (number == typeof(byte) || number == typeof(sbyte))
                number = typeof(int);
            return Expression.MakeBinary(comparison, Expression.Convert(member, number), Expression.Convert(value, number));
        }

        // Guid has no public < and > operators: a.CompareTo(b) > 0 is translated to a > b
        if (type == typeof(Guid))
        {
            var compareTo = typeof(Guid).GetMethod(nameof(Guid.CompareTo), [typeof(Guid)])!;
            return Expression.MakeBinary(comparison, Expression.Call(member, compareTo, value), Expression.Constant(0));
        }

        return Expression.MakeBinary(comparison, member, value);
    }

    private static string Encode(object entity, IEntityType entityType, List<ResolvedKey> keys)
    {
        var values = new ArrayBufferWriter<byte>();
        using (var writer = new Utf8JsonWriter(values))
        {
            writer.WriteStartArray();
            foreach (var key in keys)
                JsonSerializer.Serialize(writer, key.Property.GetGetter().GetClrValueUsingContainingEntity(entity), key.Property.ClrType);
            writer.WriteEndArray();
        }

        var buffer = new ArrayBufferWriter<byte>();
        using (var writer = new Utf8JsonWriter(buffer))
        {
            writer.WriteStartObject();
            writer.WriteNumber("v", 1);
            writer.WritePropertyName("k");
            writer.WriteRawValue(values.WrittenSpan, skipInputValidation: true);
            writer.WriteString("h", Checksum(entityType, keys, values.WrittenSpan));
            writer.WriteEndObject();
        }

        return Base64Url.EncodeToString(buffer.WrittenSpan);
    }

    private static object[] Decode(string cursor, IEntityType entityType, List<ResolvedKey> keys, string parameterName)
    {
        if (cursor.Length == 0 || cursor.Length > MaxCursorLength)
            throw new ArgumentException(InvalidCursor, parameterName);

        try
        {
            var bytes = Base64Url.DecodeFromChars(cursor);
            using var document = JsonDocument.Parse(bytes, new JsonDocumentOptions { MaxDepth = 4 });
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object ||
                !root.TryGetProperty("v", out var version) || version.ValueKind != JsonValueKind.Number || !version.TryGetInt32(out var v) || v != 1 ||
                !root.TryGetProperty("k", out var keyValues) || keyValues.ValueKind != JsonValueKind.Array || keyValues.GetArrayLength() != keys.Count ||
                !root.TryGetProperty("h", out var hash) || hash.ValueKind != JsonValueKind.String)
                throw new ArgumentException(InvalidCursor, parameterName);

            var expected = Checksum(entityType, keys, Encoding.UTF8.GetBytes(keyValues.GetRawText()));
            if (!CryptographicOperations.FixedTimeEquals(Encoding.ASCII.GetBytes(expected), Encoding.ASCII.GetBytes(hash.GetString()!)))
                throw new ArgumentException(InvalidCursor, parameterName);

            var values = new object[keys.Count];
            for (var i = 0; i < keys.Count; i++)
            {
                var type = keys[i].Property.ClrType;
                values[i] = keyValues[i].Deserialize(type) is { } value && type.IsInstanceOfType(value)
                    ? value
                    : throw new ArgumentException(InvalidCursor, parameterName);
            }

            return values;
        }
        catch (Exception exception) when (exception is FormatException or JsonException or InvalidOperationException
                                              or NotSupportedException or OverflowException)
        {
            throw new ArgumentException(InvalidCursor, parameterName, exception);
        }
    }

    /// <summary>
    /// 16 hex characters of SHA-256 over the entity type, the keys and the values: an integrity check (wrong sort
    /// keys, truncated or edited cursors), not a signature.
    /// </summary>
    private static string Checksum(IEntityType entityType, List<ResolvedKey> keys, ReadOnlySpan<byte> values)
    {
        var shape = new StringBuilder(entityType.Name);
        foreach (var key in keys)
            shape.Append('|').Append(key.Property.Name).Append(key.Descending ? ":d" : ":a");
        shape.Append('|');

        var shapeBytes = Encoding.UTF8.GetBytes(shape.ToString());
        var input = new byte[shapeBytes.Length + values.Length];
        shapeBytes.CopyTo(input, 0);
        values.CopyTo(input.AsSpan(shapeBytes.Length));
        return Convert.ToHexString(SHA256.HashData(input), 0, 8);
    }
}

/// <summary>Argument checks of the keyset paging entry points, before (and outside) the measured operation.</summary>
internal static class KeysetArguments
{
    /// <summary>Checks the page size and cursors and returns the keys <paramref name="keys"/> configures.</summary>
    internal static IReadOnlyList<KeysetKey> Validate<T>(int pageSize, string? afterCursor, string? beforeCursor,
        Action<KeysetBuilder<T>> keys)
    {
        ArgumentNullException.ThrowIfNull(keys);
        var builder = new KeysetBuilder<T>();
        keys(builder);
        Validate(pageSize, afterCursor, beforeCursor);
        return builder.Keys;
    }

    /// <summary>Checks the page size and that at most one cursor is given.</summary>
    internal static void Validate(int pageSize, string? afterCursor, string? beforeCursor)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(pageSize);
        if (afterCursor != null && beforeCursor != null)
            throw new ArgumentException("Pass afterCursor or beforeCursor, not both.", nameof(beforeCursor));
    }

    /// <summary>The keys define the order and the page: a specification must not order, group, page or limit.</summary>
    internal static void EnsureUnordered<[DynamicallyAccessedMembers(TrimAnnotations.Entity)] T>(Domain.ISpecification<T> specification) where T : class
    {
        if (Infrastructure.SpecificationQuery<T>.OrdersOrPages(specification))
            throw new ArgumentException(
                "Keyset paging orders and pages by its keys: the specification must not configure ordering, grouping, paging or a limit.",
                nameof(specification));
    }

    /// <summary>The keys define the order and the page: a specification must not order, group or page.</summary>
    internal static void EnsureUnordered<T>(Specifications.BaseSpecification<T> specification)
    {
        if (specification.OrderBy != null || specification.OrderByDescending != null || specification.GroupBy != null ||
            specification.IsPagingEnabled)
            throw new ArgumentException(
                "Keyset paging orders and pages by its keys: the specification must not configure ordering, grouping or paging.",
                nameof(specification));
    }
}
