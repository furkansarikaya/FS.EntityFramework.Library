using System.Diagnostics.CodeAnalysis;
using System.Linq.Expressions;

namespace FS.EntityFramework.Library.Extensions;

/// <summary>
/// Binds a value into a LINQ expression as a captured field (like a closure variable), so EF Core sends it as a
/// query parameter instead of inlining it as a constant: one cached query plan for every value, and the value does
/// not appear in the SQL text or in logs.
/// </summary>
internal static class QueryParameter
{
    /// <summary>An expression that reads <paramref name="value"/> as a query parameter of type <paramref name="type"/>.</summary>
    [RequiresDynamicCode("Instantiates a generic holder over a run-time type; value-type instantiations may not be available with native AOT.")]
    [UnconditionalSuppressMessage("Trimming", "IL2026", Justification = "Only the public Value field of the library's own Holder<T> is read; Holder<T> is annotated to keep its public fields.")]
    [UnconditionalSuppressMessage("Trimming", "IL2075", Justification = "Holder<T> is annotated to keep its public fields, and the holder is created from that same generic type definition.")]
    internal static Expression Bind(object? value, Type type)
    {
        var holder = Activator.CreateInstance(typeof(Holder<>).MakeGenericType(type), value)!;
        return Expression.Field(Expression.Constant(holder), holder.GetType().GetField(nameof(Holder<object>.Value))!);
    }

    /// <summary>An expression that reads <paramref name="value"/> as a query parameter.</summary>
    internal static Expression Bind<TValue>(TValue value) =>
        Expression.Field(Expression.Constant(new Holder<TValue>(value)), typeof(Holder<TValue>).GetField(nameof(Holder<TValue>.Value))!);

    [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicFields)]
    private sealed class Holder<TValue>(TValue value)
    {
        public readonly TValue Value = value;
    }
}
