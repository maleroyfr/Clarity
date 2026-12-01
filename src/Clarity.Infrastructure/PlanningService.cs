using System.Diagnostics;
using Clarity.Contracts;
using Clarity.Core;
using Microsoft.EntityFrameworkCore;

namespace Clarity.Infrastructure;

/// <summary>One timeline element as listed in the planning grid, with the scope it covers when it is a wave.</summary>
public sealed record PlanRow(Guid Id, PlanItemKind Kind, string Name, DateOnly? StartDate, DateOnly? EndDate, string? WaveLabel, string Notes,
    long Revision, int Included, int ToArbitrate, bool StartsEarly, IReadOnlyList<string> Predecessors, Guid? ParentId = null,
    string? ParentName = null, string? Owner = null, PlanStatus Status = PlanStatus.NotStarted, int? EffortMinutes = null);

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
            items = items.Where(i => i.Name.Contains(term) || i.WaveLabel != null && i.WaveLabel.Contains(term) || i.Owner != null && i.Owner.Contains(term));
        }
        var all = Items(db, project);
        // The default order is the outline: each top-level element (by date, undated last, then position) followed by its children.
        var outlined = from i in items
                       join p in all on i.ParentId equals p.Id into parents
                       from p in parents.DefaultIfEmpty()
                       select new
                       {
                           Item = i,
                           ParentName = p == null ? null : p.Name,
                           RootUndated = p == null ? i.StartDate == null : p.StartDate == null,
                           RootStart = p == null ? i.StartDate : p.StartDate,
                           RootPosition = p == null ? i.Position : p.Position,
                           RootId = p == null ? i.Id : p.Id,
                           Child = p != null
                       };
        var ordered = (page.Sort, page.Descending) switch
        {
            (nameof(PlanRow.Name), false) => outlined.OrderBy(x => x.Item.Name),
            (nameof(PlanRow.Name), true) => outlined.OrderByDescending(x => x.Item.Name),
            (nameof(PlanRow.Kind), false) => outlined.OrderBy(x => x.Item.Kind).ThenBy(x => x.Item.StartDate),
            (nameof(PlanRow.Kind), true) => outlined.OrderByDescending(x => x.Item.Kind).ThenBy(x => x.Item.StartDate),
            (nameof(PlanRow.StartDate), false) => outlined.OrderBy(x => x.Item.StartDate == null).ThenBy(x => x.Item.StartDate),
            (nameof(PlanRow.StartDate), true) => outlined.OrderByDescending(x => x.Item.StartDate),
            (nameof(PlanRow.EndDate), false) => outlined.OrderBy(x => (x.Item.EndDate ?? x.Item.StartDate) == null)
                .ThenBy(x => x.Item.EndDate ?? x.Item.StartDate),
            (nameof(PlanRow.EndDate), true) => outlined.OrderByDescending(x => x.Item.EndDate ?? x.Item.StartDate),
            (nameof(PlanRow.Owner), false) => outlined.OrderBy(x => x.Item.Owner == null).ThenBy(x => x.Item.Owner),
            (nameof(PlanRow.Owner), true) => outlined.OrderByDescending(x => x.Item.Owner),
            (nameof(PlanRow.Status), false) => outlined.OrderBy(x => x.Item.Status),
            (nameof(PlanRow.Status), true) => outlined.OrderByDescending(x => x.Item.Status),
            _ => outlined.OrderBy(x => x.RootUndated).ThenBy(x => x.RootStart).ThenBy(x => x.RootPosition).ThenBy(x => x.RootId)
                .ThenBy(x => x.Child).ThenBy(x => x.Item.Position).ThenBy(x => x.Item.StartDate)
        };
        var decisions = db.ScopeDecisions.Where(d => d.WorkspaceId == project.WorkspaceId && d.ProjectId == project.Id);
        var dependencies = db.PlanDependencies.Where(d => d.WorkspaceId == project.WorkspaceId && d.ProjectId == project.Id);
        var loaded = await ordered.ThenBy(x => x.Item.Name).ThenBy(x => x.Item.Id).Skip(page.Start).Take(page.Count).Select(x => new
        {
            x.Item,
            x.ParentName,
            Included = x.Item.WaveLabel == null ? 0 : decisions.Count(d => d.Wave == x.Item.WaveLabel && d.Value == ScopeValue.Include),
            ToArbitrate = x.Item.WaveLabel == null ? 0 : decisions.Count(d => d.Wave == x.Item.WaveLabel && d.Value == ScopeValue.ToArbitrate),
            StartsEarly = x.Item.StartDate != null && dependencies.Any(d => d.SuccessorId == x.Item.Id
                && all.Any(p => p.Id == d.PredecessorId && (p.EndDate ?? p.StartDate) > x.Item.StartDate))
        }).ToListAsync(token);
        var ids = loaded.Select(x => x.Item.Id).ToArray();
        var predecessors = (await (from d in dependencies
                                   join p in all on d.PredecessorId equals p.Id
                                   where ids.Contains(d.SuccessorId)
                                   select new { d.SuccessorId, p.Name }).ToListAsync(token))
            .ToLookup(x => x.SuccessorId, x => x.Name);
        var rows = loaded.Select(x => new PlanRow(x.Item.Id, x.Item.Kind, x.Item.Name, x.Item.StartDate, x.Item.EndDate, x.Item.WaveLabel,
            x.Item.Notes, x.Item.Revision, x.Included, x.ToArbitrate, x.StartsEarly,
            predecessors[x.Item.Id].Order(StringComparer.CurrentCulture).ToList(), x.Item.ParentId, x.ParentName, x.Item.Owner, x.Item.Status,
            x.Item.EffortMinutes)).ToList();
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
        var total = await Items(db, project).CountAsync(token);
        // Detailed tasks stay in the chronogramme; the overview names phases, waves and milestones.
        var items = Items(db, project).Where(i => i.ParentId == null || i.Kind == PlanItemKind.Milestone);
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
        if (normalized.ParentId is { } parentId)
        {
            var parent = await Items(db, project).SingleOrDefaultAsync(x => x.Id == parentId, token) ?? throw new AccessDeniedException();
            if (parentId == id || !PlanningRules.CanParent(parent)) { throw new ArgumentException("Invalid timeline parent."); }
        }
        if (item is not null && normalized.Kind is PlanItemKind.Task or PlanItemKind.Milestone
            && await Items(db, project).AnyAsync(x => x.ParentId == id, token))
        { throw new ArgumentException("A phase with tasks cannot become a task."); }
        if (item is null || item.ParentId != normalized.ParentId)
        {
            var siblings = Items(db, project).Where(x => x.ParentId == normalized.ParentId && x.Id != id);
            var position = await siblings.AnyAsync(token) ? await siblings.MaxAsync(x => x.Position, token) + 1 : 0;
            if (item is null)
            {
                item = new PlanItem { Id = id, WorkspaceId = project.WorkspaceId, ProjectId = project.Id, Name = normalized.Name };
                db.PlanItems.Add(item);
            }
            item.Position = position;
        }
        item.Kind = normalized.Kind;
        item.Name = normalized.Name;
        item.Notes = normalized.Notes ?? "";
        item.StartDate = normalized.StartDate;
        item.EndDate = normalized.EndDate;
        item.WaveLabel = normalized.WaveLabel;
        item.ParentId = normalized.ParentId;
        item.Owner = normalized.Owner;
        item.Status = normalized.Status;
        item.EffortMinutes = normalized.EffortMinutes;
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
        // The tasks and milestones of a phase or wave are deleted with it.
        var children = await db.PlanItems.Where(x => x.WorkspaceId == project.WorkspaceId && x.ProjectId == project.Id && x.ParentId == itemId)
            .ToListAsync(token);
        var removed = children.Select(c => c.Id).Append(itemId).ToList();
        db.PlanDependencies.RemoveRange(await Dependencies(db, project)
            .Where(d => removed.Contains(d.PredecessorId) || removed.Contains(d.SuccessorId)).ToListAsync(token));
        await db.SaveChangesAsync(token);
        db.PlanItems.RemoveRange(children);
        await db.SaveChangesAsync(token);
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

    /// <summary>Reads a timeline workbook without saving anything; waves whose label is already planned become phases.</summary>
    public async Task<PlanImportPreview> PreviewImportAsync(Guid projectId, Stream content, PlanImportOptions options, bool replace,
        CancellationToken token = default)
    {
        var project = await access.RequireAsync(projectId, WorkspaceOperation.Qualify, token);
        await using var db = await factory.CreateDbContextAsync(token);
        var preview = PlanImport.Read(await BufferAsync(content, token), options);
        var planned = replace ? [] : await Items(db, project).Where(i => i.WaveLabel != null).Select(i => i.WaveLabel!).ToListAsync(token);
        return Resolve(preview, planned);
    }

    /// <summary>
    /// Imports a timeline workbook in one transaction, after the same reading as <see cref="PreviewImportAsync"/>. Element identifiers derive
    /// from <paramref name="operationId"/>, so a replayed import changes nothing. <paramref name="replace"/> first deletes the existing
    /// elements and dependencies of the project.
    /// </summary>
    public async Task<int> ImportAsync(Guid projectId, Guid operationId, Stream content, PlanImportOptions options, bool replace,
        CancellationToken token = default)
    {
        var project = await access.RequireAsync(projectId, WorkspaceOperation.Qualify, token);
        if (operationId == Guid.Empty) { throw new ArgumentException("Invalid timeline operation."); }
        var read = PlanImport.Read(await BufferAsync(content, token), options);
        await using var db = await factory.CreateDbContextAsync(token);
        await using var transaction = await db.Database.BeginTransactionAsync(token);
        await InventoryMatching.LockProjectAsync(db, project, token);
        var first = ImportedId(operationId, 0);
        var replay = await db.PlanItems.AsNoTracking().Where(x => x.WorkspaceId == project.WorkspaceId && x.OperationId == operationId)
            .Select(x => new { x.ProjectId }).FirstOrDefaultAsync(token);
        if (replay is not null)
        {
            if (replay.ProjectId != project.Id) { throw new ConflictException(); }
            return await Items(db, project).CountAsync(x => x.OperationId == operationId, token);
        }
        if (await db.PlanItems.AnyAsync(x => x.WorkspaceId == project.WorkspaceId && x.Id == first, token)) { throw new ConflictException(); }
        if (replace)
        {
            db.PlanDependencies.RemoveRange(await Dependencies(db, project).ToListAsync(token));
            await db.SaveChangesAsync(token);
            var existing = await db.PlanItems.Where(x => x.WorkspaceId == project.WorkspaceId && x.ProjectId == project.Id).ToListAsync(token);
            db.PlanItems.RemoveRange(existing.Where(x => x.ParentId is not null));
            await db.SaveChangesAsync(token);
            db.PlanItems.RemoveRange(existing.Where(x => x.ParentId is null));
            await db.SaveChangesAsync(token);
        }
        var planned = await Items(db, project).Where(i => i.WaveLabel != null).Select(i => i.WaveLabel!).ToListAsync(token);
        var preview = Resolve(read, planned);
        if (preview.Rows.Count == 0) { throw new ContractException("PlanEmptyWorkbook", "planning.xlsx"); }
        if (await Items(db, project).CountAsync(token) + preview.Rows.Count > PlanningRules.MaxItems)
        { throw new ContractException("PlanTooManyItems", "planning.xlsx"); }
        var rootPosition = await Items(db, project).Where(x => x.ParentId == null).Select(x => (int?)x.Position).MaxAsync(token) is { } max ? max + 1 : 0;
        var positions = new Dictionary<int, int>();
        var now = DateTimeOffset.UtcNow;
        for (var i = 0; i < preview.Rows.Count; i++)
        {
            var row = preview.Rows[i];
            var input = PlanningRules.Normalize(row.Item with { ParentId = row.Parent is { } p ? ImportedId(operationId, p) : null });
            var position = row.Parent is { } parent ? positions[parent] = positions.GetValueOrDefault(parent) + 1 : rootPosition++;
            db.PlanItems.Add(new PlanItem
            {
                Id = ImportedId(operationId, i),
                WorkspaceId = project.WorkspaceId,
                ProjectId = project.Id,
                Kind = input.Kind,
                Name = input.Name,
                Notes = input.Notes ?? "",
                StartDate = input.StartDate,
                EndDate = input.EndDate,
                WaveLabel = input.WaveLabel,
                ParentId = input.ParentId,
                Owner = input.Owner,
                Status = input.Status,
                EffortMinutes = input.EffortMinutes,
                Position = position,
                Revision = 1,
                OperationId = operationId,
                UpdatedAtUtc = now
            });
        }
        Audit(db, project, replace ? "Plan.Replaced" : "Plan.Imported", operationId);
        await db.SaveChangesAsync(token);
        await transaction.CommitAsync(token);
        return preview.Rows.Count;
    }

    /// <summary>A stable identifier for the element at <paramref name="index"/> of an import, so replays are recognized.</summary>
    internal static Guid ImportedId(Guid operationId, int index)
    {
        Span<byte> source = stackalloc byte[20];
        operationId.TryWriteBytes(source);
        BitConverter.TryWriteBytes(source[16..], index);
        var hash = System.Security.Cryptography.SHA256.HashData(source);
        hash[7] = (byte)(hash[7] & 0x0F | 0x50);
        hash[8] = (byte)(hash[8] & 0x3F | 0x80);
        return new Guid(hash.AsSpan(0, 16));
    }

    private static PlanImportPreview Resolve(PlanImportPreview preview, IReadOnlyCollection<string> planned)
    {
        if (planned.Count == 0) { return preview; }
        var taken = planned.ToHashSet(StringComparer.OrdinalIgnoreCase);
        var warnings = preview.Warnings.ToList();
        var rows = preview.Rows.Select(r =>
        {
            if (r.Item.WaveLabel is not { } wave || !taken.Contains(wave)) { return r; }
            warnings.Add(new(r.Line, PlanImportIssue.WaveRenamed, wave));
            return r with { Item = r.Item with { Kind = PlanItemKind.Phase, WaveLabel = null } };
        }).ToList();
        return preview with { Rows = rows, Warnings = warnings };
    }

    private static async Task<MemoryStream> BufferAsync(Stream content, CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(content);
        var buffer = new MemoryStream();
        var chunk = new byte[81920];
        int read;
        while ((read = await content.ReadAsync(chunk, token)) > 0)
        {
            if (buffer.Length + read > PlanImport.MaxBytes) { throw new ContractException("PlanFileTooLarge", "planning.xlsx"); }
            buffer.Write(chunk, 0, read);
        }
        buffer.Position = 0;
        return buffer;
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
            .OrderBy(g => g.Key).Take(PlanningRules.MaxItems)
            .Select(g => new UndatedWave(g.Key, g.Count(d => d.Value == ScopeValue.Include), g.Count(d => d.Value == ScopeValue.ToArbitrate)))
            .ToListAsync(token);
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
