using System.Diagnostics;
using Clarity.Core;
using Microsoft.EntityFrameworkCore;

namespace Clarity.Infrastructure;

/// <summary>One timeline element as listed in the planning grid, with the scope it covers when it is a wave.</summary>
public sealed record PlanRow(Guid Id, PlanItemKind Kind, string Name, DateOnly StartDate, DateOnly? EndDate, string? WaveLabel, string Notes,
    long Revision, int Included, int ToArbitrate, bool StartsEarly, IReadOnlyList<string> Predecessors);

public sealed record UndatedWave(string Label, int Included, int ToArbitrate);

/// <summary>The whole timeline of a project, bounded by <see cref="PlanningRules.MaxItems"/>, for editing dependencies and summaries.</summary>
public sealed record PlanState(IReadOnlyList<PlanItem> Items, IReadOnlyList<PlanDependency> Dependencies, IReadOnlyList<UndatedWave> UndatedWaves);

/// <summary>Creates an element when <paramref name="ItemId"/> is null, otherwise updates it from <paramref name="ExpectedRevision"/>.</summary>
public sealed record PlanSaveInput(Guid OperationId, Guid? ItemId, long ExpectedRevision, PlanItemInput Item);

public sealed class PlanningService(IDbContextFactory<ClarityDbContext> factory, IProjectAccess access, IWorkspaceContext scope)
{
    public async Task<PageResult<PlanRow>> ListAsync(Guid projectId, PageRequest page, CancellationToken token = default)
    {
        page.Validate();
        var project = await access.RequireAsync(projectId, WorkspaceOperation.Read, token);
        await using var db = await factory.CreateDbContextAsync(token);
        var items = Items(db, project);
        if (!string.IsNullOrWhiteSpace(page.Search))
        {
            var term = page.Search.Trim();
            items = items.Where(i => i.Name.Contains(term) || i.WaveLabel != null && i.WaveLabel.Contains(term));
        }
        var ordered = (page.Sort, page.Descending) switch
        {
            (nameof(PlanRow.Name), false) => items.OrderBy(i => i.Name),
            (nameof(PlanRow.Name), true) => items.OrderByDescending(i => i.Name),
            (nameof(PlanRow.Kind), false) => items.OrderBy(i => i.Kind).ThenBy(i => i.StartDate),
            (nameof(PlanRow.Kind), true) => items.OrderByDescending(i => i.Kind).ThenBy(i => i.StartDate),
            (nameof(PlanRow.EndDate), false) => items.OrderBy(i => i.EndDate ?? i.StartDate),
            (nameof(PlanRow.EndDate), true) => items.OrderByDescending(i => i.EndDate ?? i.StartDate),
            (_, true) => items.OrderByDescending(i => i.StartDate).ThenByDescending(i => i.Kind),
            _ => items.OrderBy(i => i.StartDate).ThenBy(i => i.Kind)
        };
        var decisions = db.ScopeDecisions.Where(d => d.WorkspaceId == project.WorkspaceId && d.ProjectId == project.Id);
        var dependencies = db.PlanDependencies.Where(d => d.WorkspaceId == project.WorkspaceId && d.ProjectId == project.Id);
        var all = Items(db, project);
        var loaded = await ordered.ThenBy(i => i.Name).ThenBy(i => i.Id).Skip(page.Start).Take(page.Count).Select(i => new
        {
            Item = i,
            Included = i.WaveLabel == null ? 0 : decisions.Count(d => d.Wave == i.WaveLabel && d.Value == ScopeValue.Include),
            ToArbitrate = i.WaveLabel == null ? 0 : decisions.Count(d => d.Wave == i.WaveLabel && d.Value == ScopeValue.ToArbitrate),
            StartsEarly = dependencies.Any(d => d.SuccessorId == i.Id
                && all.Any(p => p.Id == d.PredecessorId && (p.EndDate ?? p.StartDate) > i.StartDate))
        }).ToListAsync(token);
        var ids = loaded.Select(x => x.Item.Id).ToArray();
        var predecessors = (await (from d in dependencies
                                   join p in all on d.PredecessorId equals p.Id
                                   where ids.Contains(d.SuccessorId)
                                   select new { d.SuccessorId, p.Name }).ToListAsync(token))
            .ToLookup(x => x.SuccessorId, x => x.Name);
        var rows = loaded.Select(x => new PlanRow(x.Item.Id, x.Item.Kind, x.Item.Name, x.Item.StartDate, x.Item.EndDate, x.Item.WaveLabel,
            x.Item.Notes, x.Item.Revision, x.Included, x.ToArbitrate, x.StartsEarly,
            predecessors[x.Item.Id].Order(StringComparer.CurrentCulture).ToList())).ToList();
        return new(rows, await items.CountAsync(token));
    }

    public async Task<PlanState> ReadAsync(Guid projectId, CancellationToken token = default)
    {
        var project = await access.RequireAsync(projectId, WorkspaceOperation.Read, token);
        await using var db = await factory.CreateDbContextAsync(token);
        return await StateAsync(db, project, token);
    }

    public async Task<PlanSnapshot> SnapshotAsync(Guid projectId, DateOnly today, CancellationToken token = default)
    {
        var project = await access.RequireAsync(projectId, WorkspaceOperation.Read, token);
        await using var db = await factory.CreateDbContextAsync(token);
        var items = Items(db, project);
        var total = await items.CountAsync(token);
        var current = await items.Where(i => i.StartDate <= today && (i.EndDate ?? i.StartDate) >= today)
            .OrderBy(i => i.StartDate).ThenBy(i => i.Kind).ThenBy(i => i.Name).Take(20).ToListAsync(token);
        var next = await items.Where(i => i.StartDate > today).OrderBy(i => i.StartDate).ThenBy(i => i.Kind).ThenBy(i => i.Name)
            .FirstOrDefaultAsync(token);
        return new(current, next, total);
    }

    public async Task<Guid> SaveAsync(Guid projectId, PlanSaveInput input, CancellationToken token = default)
    {
        var project = await access.RequireAsync(projectId, WorkspaceOperation.Qualify, token);
        ArgumentNullException.ThrowIfNull(input);
        if (input.OperationId == Guid.Empty || input.ExpectedRevision < 0 || input.ItemId == Guid.Empty
            || input.ItemId is null && input.ExpectedRevision != 0)
        { throw new ArgumentException("Invalid timeline operation."); }
        var normalized = PlanningRules.Normalize(input.Item);
        await using var db = await factory.CreateDbContextAsync(token);
        await using var transaction = await db.Database.BeginTransactionAsync(token);
        await InventoryMatching.LockProjectAsync(db, project, token);
        var id = input.ItemId ?? input.OperationId;
        var item = await db.PlanItems.SingleOrDefaultAsync(x => x.WorkspaceId == project.WorkspaceId && x.Id == id, token);
        if (item is not null && item.ProjectId != project.Id) { throw new AccessDeniedException(); }
        if (item is not null && item.OperationId == input.OperationId)
        {
            if (!PlanningRules.Matches(item, normalized) || item.Revision != input.ExpectedRevision + 1) { throw new ConflictException(); }
            return item.Id;
        }
        if (input.ItemId is null)
        {
            if (item is not null) { throw new ConflictException(); }
            if (await Items(db, project).CountAsync(token) >= PlanningRules.MaxItems) { throw new ArgumentException("Too many timeline elements."); }
        }
        else if (item is null) { throw new AccessDeniedException(); }
        else if (item.Revision != input.ExpectedRevision) { throw new ConflictException(); }
        if (normalized.WaveLabel is { } wave && await Items(db, project).AnyAsync(x => x.WaveLabel == wave && x.Id != id, token))
        { throw new ConflictException(); }
        if (item is null)
        {
            item = new PlanItem { Id = id, WorkspaceId = project.WorkspaceId, ProjectId = project.Id, Name = normalized.Name };
            db.PlanItems.Add(item);
        }
        item.Kind = normalized.Kind;
        item.Name = normalized.Name;
        item.Notes = normalized.Notes ?? "";
        item.StartDate = normalized.StartDate;
        item.EndDate = normalized.EndDate;
        item.WaveLabel = normalized.WaveLabel;
        item.Revision = input.ExpectedRevision + 1;
        item.OperationId = input.OperationId;
        item.UpdatedAtUtc = DateTimeOffset.UtcNow;
        Audit(db, project, input.ItemId is null ? "PlanItem.Created" : "PlanItem.Updated", id);
        await db.SaveChangesAsync(token);
        await transaction.CommitAsync(token);
        return id;
    }

    public async Task DeleteAsync(Guid projectId, Guid itemId, long expectedRevision, CancellationToken token = default)
    {
        var project = await access.RequireAsync(projectId, WorkspaceOperation.Qualify, token);
        await using var db = await factory.CreateDbContextAsync(token);
        await using var transaction = await db.Database.BeginTransactionAsync(token);
        await InventoryMatching.LockProjectAsync(db, project, token);
        var item = await db.PlanItems.SingleOrDefaultAsync(x => x.WorkspaceId == project.WorkspaceId && x.ProjectId == project.Id
            && x.Id == itemId, token);
        // A replayed deletion finds nothing left to delete; an element of another project is indistinguishable from a deleted one.
        if (item is null) { return; }
        if (item.Revision != expectedRevision) { throw new ConflictException(); }
        db.PlanDependencies.RemoveRange(await db.PlanDependencies.Where(d => d.WorkspaceId == project.WorkspaceId && d.ProjectId == project.Id
            && (d.PredecessorId == itemId || d.SuccessorId == itemId)).ToListAsync(token));
        db.PlanItems.Remove(item);
        Audit(db, project, "PlanItem.Deleted", itemId);
        await db.SaveChangesAsync(token);
        await transaction.CommitAsync(token);
    }

    public async Task AddDependencyAsync(Guid projectId, Guid operationId, Guid predecessorId, Guid successorId, CancellationToken token = default)
    {
        var project = await access.RequireAsync(projectId, WorkspaceOperation.Qualify, token);
        if (operationId == Guid.Empty) { throw new ArgumentException("Invalid timeline operation."); }
        await using var db = await factory.CreateDbContextAsync(token);
        await using var transaction = await db.Database.BeginTransactionAsync(token);
        await InventoryMatching.LockProjectAsync(db, project, token);
        var replay = await db.PlanDependencies.AsNoTracking().SingleOrDefaultAsync(x => x.WorkspaceId == project.WorkspaceId
            && x.Id == operationId, token);
        if (replay is not null)
        {
            if (replay.ProjectId != project.Id || replay.PredecessorId != predecessorId || replay.SuccessorId != successorId)
            { throw new ConflictException(); }
            return;
        }
        if (await Items(db, project).CountAsync(x => x.Id == predecessorId || x.Id == successorId, token) != (predecessorId == successorId ? 1 : 2))
        { throw new AccessDeniedException(); }
        var edges = await Dependencies(db, project).Select(d => new { d.PredecessorId, d.SuccessorId }).ToListAsync(token);
        if (edges.Any(e => e.PredecessorId == predecessorId && e.SuccessorId == successorId)) { throw new ConflictException(); }
        if (PlanningRules.CreatesCycle(edges.Select(e => (e.PredecessorId, e.SuccessorId)), predecessorId, successorId))
        { throw new ArgumentException("The dependency would create a cycle."); }
        db.PlanDependencies.Add(new PlanDependency
        {
            Id = operationId,
            WorkspaceId = project.WorkspaceId,
            ProjectId = project.Id,
            PredecessorId = predecessorId,
            SuccessorId = successorId
        });
        Audit(db, project, "PlanDependency.Added", operationId);
        await db.SaveChangesAsync(token);
        await transaction.CommitAsync(token);
    }

    public async Task RemoveDependencyAsync(Guid projectId, Guid dependencyId, CancellationToken token = default)
    {
        var project = await access.RequireAsync(projectId, WorkspaceOperation.Qualify, token);
        await using var db = await factory.CreateDbContextAsync(token);
        await using var transaction = await db.Database.BeginTransactionAsync(token);
        await InventoryMatching.LockProjectAsync(db, project, token);
        var dependency = await db.PlanDependencies.SingleOrDefaultAsync(x => x.WorkspaceId == project.WorkspaceId && x.ProjectId == project.Id
            && x.Id == dependencyId, token);
        if (dependency is null) { return; }
        db.PlanDependencies.Remove(dependency);
        Audit(db, project, "PlanDependency.Removed", dependencyId);
        await db.SaveChangesAsync(token);
        await transaction.CommitAsync(token);
    }

    internal static async Task<PlanState> StateAsync(ClarityDbContext db, Project project, CancellationToken token)
    {
        var items = await Items(db, project).OrderBy(i => i.StartDate).ThenBy(i => i.Kind).ThenBy(i => i.Name).ThenBy(i => i.Id)
            .Take(PlanningRules.MaxItems).ToListAsync(token);
        var dependencies = await Dependencies(db, project).AsNoTracking().ToListAsync(token);
        var dated = items.Where(i => i.WaveLabel != null).Select(i => i.WaveLabel!).ToList();
        var undated = await db.ScopeDecisions.Where(d => d.WorkspaceId == project.WorkspaceId && d.ProjectId == project.Id && d.Wave != null
                && !dated.Contains(d.Wave))
            .GroupBy(d => d.Wave!)
            .Select(g => new UndatedWave(g.Key, g.Count(d => d.Value == ScopeValue.Include), g.Count(d => d.Value == ScopeValue.ToArbitrate)))
            .OrderBy(w => w.Label).Take(PlanningRules.MaxItems).ToListAsync(token);
        return new(items, dependencies, undated);
    }

    private static IQueryable<PlanItem> Items(ClarityDbContext db, Project project) =>
        db.PlanItems.AsNoTracking().Where(i => i.WorkspaceId == project.WorkspaceId && i.ProjectId == project.Id);

    private static IQueryable<PlanDependency> Dependencies(ClarityDbContext db, Project project) =>
        db.PlanDependencies.Where(d => d.WorkspaceId == project.WorkspaceId && d.ProjectId == project.Id);

    private void Audit(ClarityDbContext db, Project project, string action, Guid resource) => db.AuditEvents.Add(new AuditEvent
    {
        WorkspaceId = project.WorkspaceId,
        ActorTenantId = scope.Identity.TenantId,
        ActorObjectId = scope.Identity.ObjectId,
        Action = action,
        ResourceId = resource,
        CorrelationId = Activity.Current?.TraceId.ToString() ?? Guid.NewGuid().ToString("N")
    });
}
