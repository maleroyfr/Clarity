using Clarity.Core;
using Microsoft.EntityFrameworkCore;

namespace Clarity.Infrastructure;

public sealed partial class ClarityDbContext
{
    public DbSet<PlanItem> PlanItems => Set<PlanItem>();
    public DbSet<PlanDependency> PlanDependencies => Set<PlanDependency>();

    private void ConfigurePlanning(ModelBuilder model)
    {
        var item = DiscoveryOwned<PlanItem>(model);
        item.HasOne<Project>().WithMany().HasForeignKey(x => new { x.WorkspaceId, x.ProjectId })
            .HasPrincipalKey(x => new { x.WorkspaceId, x.Id }).OnDelete(DeleteBehavior.NoAction);
        item.HasAlternateKey(x => new { x.WorkspaceId, x.ProjectId, x.Id });
        item.HasOne<PlanItem>().WithMany().HasForeignKey(x => new { x.WorkspaceId, x.ProjectId, x.ParentId })
            .HasPrincipalKey(x => new { x.WorkspaceId, x.ProjectId, x.Id }).OnDelete(DeleteBehavior.NoAction);
        item.Property(x => x.Name).HasMaxLength(PlanningRules.MaxName);
        item.Property(x => x.Owner).HasMaxLength(PlanningRules.MaxOwner);
        item.Property(x => x.Notes).HasMaxLength(PlanningRules.MaxNotes);
        item.Property(x => x.WaveLabel).HasMaxLength(100);
        item.Property(x => x.Revision).IsConcurrencyToken();
        item.HasIndex(x => new { x.WorkspaceId, x.ProjectId, x.WaveLabel }).IsUnique().HasFilter("[WaveLabel] IS NOT NULL");
        item.HasIndex(x => new { x.WorkspaceId, x.ProjectId, x.StartDate });

        var dependency = DiscoveryOwned<PlanDependency>(model);
        dependency.HasOne<PlanItem>().WithMany().HasForeignKey(x => new { x.WorkspaceId, x.ProjectId, x.PredecessorId })
            .HasPrincipalKey(x => new { x.WorkspaceId, x.ProjectId, x.Id }).OnDelete(DeleteBehavior.NoAction);
        dependency.HasOne<PlanItem>().WithMany().HasForeignKey(x => new { x.WorkspaceId, x.ProjectId, x.SuccessorId })
            .HasPrincipalKey(x => new { x.WorkspaceId, x.ProjectId, x.Id }).OnDelete(DeleteBehavior.NoAction);
        dependency.HasIndex(x => new { x.WorkspaceId, x.ProjectId, x.PredecessorId, x.SuccessorId }).IsUnique();
        dependency.HasIndex(x => new { x.WorkspaceId, x.ProjectId, x.SuccessorId });
    }
}
