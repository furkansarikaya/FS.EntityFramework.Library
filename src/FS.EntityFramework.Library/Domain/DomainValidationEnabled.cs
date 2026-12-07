namespace FS.EntityFramework.Library.Domain;

/// <summary>
/// Marker registered by <c>WithDomainValidation()</c>/<c>AddDomainValidation()</c>: when the container has it, the
/// save bridge runs the domain validation step.
/// </summary>
internal sealed class DomainValidationEnabled;
