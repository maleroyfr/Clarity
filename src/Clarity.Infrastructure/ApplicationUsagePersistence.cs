using Clarity.Core;
using Microsoft.EntityFrameworkCore;

namespace Clarity.Infrastructure;

public sealed partial class ClarityDbContext
{
    public DbSet<ApplicationUsageSnapshot> ApplicationUsageSnapshots => Set<ApplicationUsageSnapshot>();
    public DbSet<ApplicationUsageRow> ApplicationUsageRows => Set<ApplicationUsageRow>();

    private void ConfigureApplicationUsage(ModelBuilder model)
    {
        var snapshot = DiscoveryOwned<ApplicationUsageSnapshot>(model);
        snapshot.HasOne<ProjectEnvironment>().WithMany().HasForeignKey(x => new { x.WorkspaceId, x.ProjectId, x.EnvironmentId })
            .HasPrincipalKey(x => new { x.WorkspaceId, x.ProjectId, x.Id }).OnDelete(DeleteBehavior.NoAction);
        snapshot.Property(x => x.InterpretationHash).HasMaxLength(64).IsUnicode(false);
        snapshot.Property(x => x.ContentHash).HasMaxLength(64).IsUnicode(false);
        snapshot.Property(x => x.BlobName).HasMaxLength(1000);
        snapshot.Property(x => x.CorrelationId).HasMaxLength(100);
        snapshot.HasIndex(x => new { x.WorkspaceId, x.ProjectId, x.EnvironmentId, x.InterpretationHash })
            .IsUnique().HasFilter("[PurgedAtUtc] IS NULL");
        snapshot.HasIndex(x => new { x.WorkspaceId, x.ProjectId, x.EnvironmentId, x.CreatedAtUtc });

        var row = DiscoveryOwned<ApplicationUsageRow>(model);
        row.HasOne<ApplicationUsageSnapshot>().WithMany().HasForeignKey(x => new { x.WorkspaceId, x.SnapshotId })
            .OnDelete(DeleteBehavior.NoAction);
        row.Property(x => x.AppId).HasMaxLength(36).IsUnicode(false).UseCollation("Latin1_General_100_BIN2");
        row.Property(x => x.AppDisplayName).HasMaxLength(400);
        row.HasIndex(x => new { x.WorkspaceId, x.SnapshotId, x.Line }).IsUnique();
        row.HasIndex(x => new { x.WorkspaceId, x.SnapshotId, x.AppId });
    }
}
