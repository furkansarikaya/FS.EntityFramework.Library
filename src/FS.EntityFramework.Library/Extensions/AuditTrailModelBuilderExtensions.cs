using FS.EntityFramework.Library.Audit;
using Microsoft.EntityFrameworkCore;

namespace FS.EntityFramework.Library.Extensions;

/// <summary>Model configuration extensions for audit trails.</summary>
public static class AuditTrailModelBuilderExtensions
{
    /// <summary>Maps <see cref="AuditTrailEntry"/> to the requested table.</summary>
    /// <param name="modelBuilder">The model builder.</param><param name="table">Table name.</param>
    /// <param name="schema">Optional schema name.</param>
    /// <returns>The model builder.</returns>
    public static ModelBuilder ApplyAuditTrail(this ModelBuilder modelBuilder, string table = "AuditTrail", string? schema = null)
    {
        ArgumentNullException.ThrowIfNull(modelBuilder);
        ArgumentException.ThrowIfNullOrWhiteSpace(table);
        modelBuilder.Entity<AuditTrailEntry>(entity =>
        {
            entity.Metadata.SetAnnotation("Relational:TableName", table);
            if (schema is not null) entity.Metadata.SetAnnotation("Relational:Schema", schema);
            entity.HasKey(x => x.Id);
            entity.Property(x => x.Id).ValueGeneratedNever();
            entity.Property(x => x.EntityType).HasMaxLength(512).IsRequired();
            entity.Property(x => x.EntityKey).HasMaxLength(2048).IsRequired();
            entity.Property(x => x.Action).HasMaxLength(32).IsRequired();
            entity.Property(x => x.UserId).HasMaxLength(256);
            entity.Property(x => x.TenantId).HasMaxLength(256).IsRequired();
            entity.Property(x => x.Changes);
            entity.HasIndex(x => new { x.EntityType, x.EntityKey });
            entity.HasIndex(x => x.At);
        });
        return modelBuilder;
    }
}
