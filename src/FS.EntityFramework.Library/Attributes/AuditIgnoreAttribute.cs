namespace FS.EntityFramework.Library.Attributes;

/// <summary>Excludes a property from audit change history.</summary>
[AttributeUsage(AttributeTargets.Property | AttributeTargets.Field)]
public sealed class AuditIgnoreAttribute : Attribute { }
