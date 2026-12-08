using Microsoft.EntityFrameworkCore;

namespace FS.EntityFramework.Library.Audit;

/// <summary>Persists audit trail entries produced during a context save.</summary>
public interface IAuditTrailSink
{
    /// <summary>Writes entries using the supplied context.</summary>
    /// <param name="entries">The entries to persist.</param><param name="context">The context being saved.</param>
    /// <param name="cancellationToken">Cancellation token for the operation.</param>
    ValueTask WriteAsync(IReadOnlyList<AuditTrailEntry> entries, DbContext context, CancellationToken cancellationToken);
}
