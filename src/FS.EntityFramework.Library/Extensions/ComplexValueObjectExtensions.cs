using System.Diagnostics.CodeAnalysis;
using System.Reflection;
using System.Runtime.CompilerServices;
using FS.EntityFramework.Library.Common;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Microsoft.EntityFrameworkCore.Metadata.Conventions;

namespace FS.EntityFramework.Library.Extensions;

/// <summary>Configures value object types in an assembly as EF Core complex types.</summary>
public static class ComplexValueObjectExtensions
{
    /// <summary>
    /// Configures each concrete, non-generic type deriving from <see cref="ValueObject"/> in the assembly as a complex
    /// type, and maps their get-only auto-properties.
    /// </summary>
    /// <param name="builder">The model configuration builder.</param>
    /// <param name="assembly">The assembly to scan.</param>
    /// <returns>The same builder, for chaining.</returns>
    /// <remarks>
    /// <para>
    /// Value object equality methods and operators are not mapped; the base class declares no state. EF maps the
    /// concrete value object's properties as complex properties.
    /// </para>
    /// <para>
    /// Get-only auto-properties (<c>public string City { get; } = city;</c>), the usual immutable value object shape, are
    /// mapped through their compiler-generated backing field, so EF binds them to the constructor parameters. Constructor
    /// parameters must match mapped property names (case-insensitive). A nested value object that is a get-only
    /// property is mapped as a nested complex property; EF cannot bind a constructor parameter to a nested complex
    /// property, so a nested value object's parent needs a parameterless (possibly private) constructor.
    /// Properties declared with a body (<c>=&gt;</c> or explicit field) are not mapped.
    /// </para>
    /// <para>
    /// Closed or open generic value objects are skipped; configure them with <c>ComplexProperties&lt;T&gt;()</c>.
    /// A collection of value objects is not a complex property; map it with <c>ToJson()</c>. An explicit
    /// <c>OwnsOne</c> or <c>ComplexProperty</c> configuration on an entity takes precedence over this convention.
    /// </para>
    /// <para>
    /// The get-only mapping is only active when this extension is called (once per model; repeated calls add the
    /// convention once). A get-only primitive collection (<c>IReadOnlyList&lt;string&gt;</c>) is not mapped; use a
    /// <c>private set</c> for it.
    /// </para>
    /// <para>Types that cannot be loaded from the assembly are skipped.</para>
    /// </remarks>
    /// <exception cref="ArgumentNullException"><paramref name="builder"/> or <paramref name="assembly"/> is null.</exception>
    [RequiresUnreferencedCode("Scanning an assembly for ValueObject types requires unreferenced types to be preserved.")]
    public static ModelConfigurationBuilder ComplexValueObjectsFromAssembly(
        this ModelConfigurationBuilder builder,
        Assembly assembly)
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentNullException.ThrowIfNull(assembly);

        foreach (var type in GetValueObjectTypes(assembly))
        {
            builder.ComplexProperties(type);
        }

        EnsureConvention(builder);
        return builder;
    }

    private static readonly ConditionalWeakTable<ModelConfigurationBuilder, object> ConventionAdded = new();

    /// <summary>Adds the get-only property convention once per builder; returns whether it was added by this call.</summary>
    internal static bool EnsureConvention(ModelConfigurationBuilder builder)
    {
        if (!ConventionAdded.TryAdd(builder, new object()))
        {
            return false;
        }

        builder.Conventions.Add(_ => new ValueObjectGetOnlyPropertyConvention());
        return true;
    }

    /// <summary>Selects the concrete, non-generic value object types of an assembly, skipping unloadable types.</summary>
    [RequiresUnreferencedCode("Scanning an assembly for ValueObject types requires unreferenced types to be preserved.")]
    internal static IReadOnlyList<Type> GetValueObjectTypes(Assembly assembly)
    {
        Type?[] types;
        try
        {
            types = assembly.GetTypes();
        }
        catch (ReflectionTypeLoadException exception)
        {
            types = exception.Types;
        }

        return types
            .OfType<Type>()
            .Where(type => type is { IsAbstract: false, ContainsGenericParameters: false, IsGenericType: false }
                           && typeof(ValueObject).IsAssignableFrom(type))
            .ToList();
    }
}

/// <summary>Maps the get-only auto-properties of value object complex types through their backing fields.</summary>
internal sealed class ValueObjectGetOnlyPropertyConvention : IComplexPropertyAddedConvention
{
    /// <inheritdoc />
    public void ProcessComplexPropertyAdded(
        IConventionComplexPropertyBuilder propertyBuilder,
        IConventionContext<IConventionComplexPropertyBuilder> context)
    {
        var complexType = propertyBuilder.Metadata.ComplexType;
        var clrType = complexType.ClrType;
        if (!typeof(ValueObject).IsAssignableFrom(clrType))
        {
            return;
        }

        foreach (var property in clrType.GetProperties(BindingFlags.Public | BindingFlags.Instance))
        {
            if (property.GetIndexParameters().Length > 0
                || property.GetMethod is not { IsPublic: true }
                || property.SetMethod != null
                || property.DeclaringType == typeof(ValueObject)
                || !HasBackingField(property)
                || complexType.FindProperty(property.Name) != null
                || complexType.FindComplexProperty(property.Name) != null
                || complexType.IsIgnored(property.Name))
            {
                continue;
            }

            var propertyType = Nullable.GetUnderlyingType(property.PropertyType) ?? property.PropertyType;
            if (typeof(ValueObject).IsAssignableFrom(propertyType) && !propertyType.IsAbstract)
            {
                complexType.Builder.ComplexProperty(property, fromDataAnnotation: false);
            }
            else if (propertyType == typeof(string) || propertyType == typeof(byte[]) || !IsCollection(propertyType))
            {
                complexType.Builder.Property(property);
            }
        }
    }

    [UnconditionalSuppressMessage("Trimming", "IL2075", Justification = "The property is mapped by EF Core, which reads the same compiler-generated backing field and keeps it.")]
    private static bool HasBackingField(PropertyInfo property) =>
        property.DeclaringType!.GetField($"<{property.Name}>k__BackingField",
            BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.DeclaredOnly) != null;

    private static bool IsCollection(Type type) =>
        type != typeof(string) && typeof(System.Collections.IEnumerable).IsAssignableFrom(type);
}
