using System.Diagnostics;
using Clarity.Contracts;
using Clarity.Core;
using Clarity.Infrastructure;
using Clarity.Web.Security;
using Microsoft.EntityFrameworkCore;

namespace Clarity.Web.Services;

public sealed record ProjectListRow(Project Project, PublishedInventory? LastInventory, bool HasTarget);
public sealed record PublishedInventory(DateTimeOffset ObservedAtUtc, int SectionsToVerify);
public sealed record RecentProject(Guid Id, string Name, string ClientName, ProjectScenario Scenario, bool NeedsSource);
public sealed record WorkspaceHome(IReadOnlyList<RecentProject> Recent, IReadOnlyList<ClientWorkspace> Clients);

public sealed class FoundationService(
    IDbContextFactory<ClarityDbContext> factory, WorkspaceAuthorization authorization, IWorkspaceContext scope, ClientDeletionService clientDeletion)
{
    public async Task<WorkspaceHome> GetHomeAsync(CancellationToken cancellationToken = default)
    {
        const int limit = 6;
        await authorization.RefreshAsync(cancellationToken);
        var readable = scope.WorkspaceIds.Where(id => authorization.Allows(id, WorkspaceOperation.Read)).ToArray();
        if (readable.Length == 0) { return new([], []); }

        await using var db = await factory.CreateDbContextAsync(cancellationToken);
        var clients = db.Workspaces.AsNoTracking().Where(w => readable.Contains(w.Id));
        var visits = from audit in db.AuditEvents
                     where audit.Action == "ProjectRead" && audit.ActorTenantId == scope.Identity.TenantId
                         && audit.ActorObjectId == scope.Identity.ObjectId && readable.Contains(audit.WorkspaceId)
                     group audit by new { audit.WorkspaceId, audit.ResourceId } into history
                     select new { history.Key.WorkspaceId, history.Key.ResourceId, LastVisit = history.Max(a => a.OccurredAtUtc) };
        var recent = from visit in visits
                     join project in db.Projects on new { visit.WorkspaceId, Id = visit.ResourceId } equals new { project.WorkspaceId, Id = (Guid?)project.Id }
                     join client in clients on project.WorkspaceId equals client.Id
                     where project.Status != ProjectStatus.Deleting
                     orderby visit.LastVisit descending, project.Id
                     select new RecentProject(project.Id, project.Name, client.Name, project.Scenario,
                         project.Status == ProjectStatus.Active && client.Status == WorkspaceStatus.Active
                         && !db.Environments.Any(e => e.WorkspaceId == project.WorkspaceId && e.ProjectId == project.Id && e.Role == EnvironmentRole.Source));
        return new(await recent.Take(limit).ToListAsync(cancellationToken),
            await clients.OrderBy(w => w.Name).ThenBy(w => w.Id).Take(limit).ToListAsync(cancellationToken));
    }

    public async Task<ClientWorkspace> GetWorkspaceAsync(Guid workspaceId, CancellationToken cancellationToken = default)
    {
        await authorization.RefreshAsync(cancellationToken);
        await authorization.DemandAsync(workspaceId, WorkspaceOperation.Read);
        await using var db = await factory.CreateDbContextAsync(cancellationToken);
        return await db.Workspaces.AsNoTracking().SingleOrDefaultAsync(x => x.Id == workspaceId, cancellationToken)
            ?? throw new AccessDeniedException();
    }

    public async Task<PageResult<ClientWorkspace>> ListWorkspacesAsync(PageRequest request, CancellationToken cancellationToken = default)
    {
        request.Validate();
        await authorization.RefreshAsync(cancellationToken);
        await using var db = await factory.CreateDbContextAsync(cancellationToken);
        var query = db.Workspaces.AsNoTracking().Where(x => x.Name.Contains(request.Search));
        var count = await query.CountAsync(cancellationToken);
        var sorted = request.Descending ? query.OrderByDescending(x => x.Name).ThenBy(x => x.Id) : query.OrderBy(x => x.Name).ThenBy(x => x.Id);
        return new(await sorted.Skip(request.Start).Take(request.Count).ToListAsync(cancellationToken), count);
    }

    public Task<ClientWorkspace> CreateWorkspaceAsync(Guid operationId, string name, CancellationToken cancellationToken = default) =>
        CreateWorkspaceAsync(operationId, name, false, cancellationToken);

    public async Task<ClientWorkspace> CreateWorkspaceAsync(Guid operationId, string name, bool grantCreatorAccess,
        CancellationToken cancellationToken = default)
    {
        DemandOperationId(operationId);
        await authorization.RefreshAsync(cancellationToken);
        await authorization.DemandAsync(Guid.Empty, WorkspaceOperation.AdministerPlatform);
        if (string.IsNullOrWhiteSpace(name) || name.Trim().Length > 200)
        {
            throw new ArgumentException("A client name of at most 200 characters is required.", nameof(name));
        }
        var workspace = new ClientWorkspace { Id = operationId, Name = name.Trim() };
        await using var db = await factory.CreateDbContextAsync(cancellationToken);
        var existing = await db.Workspaces.IgnoreQueryFilters([QueryFilters.Retired]).SingleOrDefaultAsync(x => x.Id == operationId, cancellationToken);
        if (existing is not null)
        {
            if (existing.Status == WorkspaceStatus.Deleted) { throw new ConflictException(); }
            // Creation provenance, not today's membership, fixes the meaning of a retry.
            var access = await db.AuditEvents.SingleOrDefaultAsync(x => x.WorkspaceId == operationId
                && x.Action == "WorkspaceCreatorAccessGranted", cancellationToken);
            return existing.Name == workspace.Name && grantCreatorAccess == (access is not null)
                && (access is null || (access.ActorTenantId == scope.Identity.TenantId && access.ActorObjectId == scope.Identity.ObjectId))
                ? existing : throw new ConflictException();
        }
        db.Workspaces.Add(workspace);
        AddAudit(db, workspace.Id, "WorkspaceCreated", workspace.Id);
        if (grantCreatorAccess)
        {
            var member = new WorkspaceMember
            {
                WorkspaceId = workspace.Id,
                TenantId = scope.Identity.TenantId,
                ObjectId = scope.Identity.ObjectId,
                Role = WorkspaceRole.WorkspaceManager
            };
            db.Members.Add(member);
            AddAudit(db, workspace.Id, "WorkspaceMemberAssigned", member.Id);
            AddAudit(db, workspace.Id, "WorkspaceCreatorAccessGranted", member.Id);
        }
        await db.SaveChangesAsync(cancellationToken);
        return workspace;
    }

    public async Task ArchiveWorkspaceAsync(Guid workspaceId, CancellationToken cancellationToken = default)
    {
        await authorization.RefreshAsync(cancellationToken);
        await authorization.DemandAsync(workspaceId, WorkspaceOperation.AdministerPlatform);
        await using var db = await factory.CreateDbContextAsync(cancellationToken);
        var workspace = await db.Workspaces.SingleOrDefaultAsync(x => x.Id == workspaceId, cancellationToken) ?? throw new AccessDeniedException();
        if (workspace.Status == WorkspaceStatus.Archived)
        {
            return;
        }
        workspace.Archive();
        AddAudit(db, workspaceId, "WorkspaceArchived", workspaceId);
        await db.SaveChangesAsync(cancellationToken);
    }

    /// <summary>What still blocks the deletion of a client, for platform administrators.</summary>
    public async Task<ClientDeletionReadiness> GetWorkspaceDeletionAsync(Guid workspaceId, CancellationToken cancellationToken = default)
    {
        await authorization.RefreshAsync(cancellationToken);
        await authorization.DemandAsync(workspaceId, WorkspaceOperation.AdministerPlatform);
        return await clientDeletion.InspectAsync(scope.Identity, workspaceId, cancellationToken);
    }

    /// <summary>Deletes an archived client without projects; see <see cref="ClientDeletionService"/>.</summary>
    public async Task DeleteWorkspaceAsync(Guid workspaceId, string confirmationName, CancellationToken cancellationToken = default)
    {
        await authorization.RefreshAsync(cancellationToken);
        await authorization.DemandAsync(workspaceId, WorkspaceOperation.AdministerPlatform);
        await clientDeletion.DeleteAsync(scope.Identity, workspaceId, confirmationName, cancellationToken);
    }

    public Task<PageResult<Project>> ListProjectsAsync(Guid workspaceId, PageRequest request, CancellationToken cancellationToken = default) =>
        ReadProjectPageAsync(workspaceId, request, (_, page) => page, cancellationToken);

    public Task<PageResult<ProjectListRow>> ListProjectSummariesAsync(Guid workspaceId, PageRequest request, CancellationToken cancellationToken) =>
        ReadProjectPageAsync(workspaceId, request, (db, page) =>
        {
            var published = db.SectionRuns.Where(s => s.WorkspaceId == workspaceId && s.PublishedAtUtc != null);
            return from project in page
                   let latest = (from run in db.CollectionRuns
                                 where project.Status != ProjectStatus.Deleting && run.WorkspaceId == workspaceId && run.ProjectId == project.Id
                                     && published.Any(s => s.RunId == run.Id)
                                 orderby run.CompletedAtUtc descending, run.ExternalRunId descending
                                 select new PublishedInventory(run.CompletedAtUtc, published.Count(s => s.RunId == run.Id
                                     && (s.Coverage == CoverageStatus.Partial || s.Coverage == CoverageStatus.Failed)))).FirstOrDefault()
                   select new ProjectListRow(project, latest, project.Status != ProjectStatus.Deleting && db.Environments.Any(e =>
                       e.WorkspaceId == workspaceId && e.ProjectId == project.Id && e.Role == EnvironmentRole.Target));
        }, cancellationToken);

    private async Task<PageResult<T>> ReadProjectPageAsync<T>(Guid workspaceId, PageRequest request,
        Func<ClarityDbContext, IQueryable<Project>, IQueryable<T>> select, CancellationToken cancellationToken)
    {
        request.Validate();
        await authorization.RefreshAsync(cancellationToken);
        await authorization.DemandAsync(workspaceId, WorkspaceOperation.Read);
        await using var db = await factory.CreateDbContextAsync(cancellationToken);
        var query = db.Projects.AsNoTracking().Where(x => x.WorkspaceId == workspaceId && x.Name.Contains(request.Search));
        var count = await query.CountAsync(cancellationToken);
        var sorted = request.Descending ? query.OrderByDescending(x => x.Name).ThenBy(x => x.Id) : query.OrderBy(x => x.Name).ThenBy(x => x.Id);
        return new(await select(db, sorted.Skip(request.Start).Take(request.Count)).ToListAsync(cancellationToken), count);
    }

    public async Task<Project> GetProjectAsync(Guid projectId, CancellationToken cancellationToken = default)
    {
        await authorization.RefreshAsync(cancellationToken);
        await using var db = await factory.CreateDbContextAsync(cancellationToken);
        var project = await db.Projects.AsNoTracking().SingleOrDefaultAsync(x => x.Id == projectId, cancellationToken)
            ?? throw new AccessDeniedException();
        await authorization.DemandAsync(project.WorkspaceId, WorkspaceOperation.Read);
        if (!ProjectLifecycle.Permits(project.Status, true, WorkspaceOperation.Read))
        {
            throw new AccessDeniedException();
        }
        AddAudit(db, project.WorkspaceId, "ProjectRead", project.Id);
        await db.SaveChangesAsync(cancellationToken);
        return project;
    }

    public async Task<Project> CreateProjectAsync(Guid workspaceId, Guid operationId, string name, ProjectScenario scenario, string description,
        CancellationToken cancellationToken = default)
    {
        DemandOperationId(operationId);
        await authorization.RefreshAsync(cancellationToken);
        await authorization.DemandAsync(workspaceId, WorkspaceOperation.Qualify);
        await using var db = await factory.CreateDbContextAsync(cancellationToken);
        await using var fence = await WorkspaceFence.EnterActiveAsync(db, workspaceId, cancellationToken);
        var project = new Project { Id = operationId, WorkspaceId = workspaceId, Name = name.Trim(), Scenario = scenario, Description = description };
        var existing = await db.Projects.SingleOrDefaultAsync(x => x.WorkspaceId == workspaceId && x.Id == operationId, cancellationToken);
        if (existing is not null)
        {
            return existing.Name == project.Name && existing.Scenario == scenario && existing.Description == description
                ? existing : throw new ConflictException();
        }
        db.Projects.Add(project);
        AddAudit(db, workspaceId, "ProjectCreated", project.Id);
        await db.SaveChangesAsync(cancellationToken);
        await fence.CommitAsync(cancellationToken);
        return project;
    }

    public async Task ArchiveProjectAsync(Guid projectId, CancellationToken cancellationToken = default)
    {
        await authorization.RefreshAsync(cancellationToken);
        await using var db = await factory.CreateDbContextAsync(cancellationToken);
        var project = await db.Projects.SingleOrDefaultAsync(x => x.Id == projectId, cancellationToken) ?? throw new AccessDeniedException();
        await authorization.DemandAsync(project.WorkspaceId, WorkspaceOperation.Qualify);
        if (project.Status != ProjectStatus.Active)
        {
            return;
        }
        project.Archive();
        AddAudit(db, project.WorkspaceId, "ProjectArchived", project.Id);
        await db.SaveChangesAsync(cancellationToken);
    }

    public async Task<IReadOnlyList<ProjectEnvironment>> ListEnvironmentsAsync(Guid projectId, CancellationToken cancellationToken = default)
    {
        var project = await GetProjectAsync(projectId, cancellationToken);
        await using var db = await factory.CreateDbContextAsync(cancellationToken);
        return await db.Environments.AsNoTracking().Where(x => x.WorkspaceId == project.WorkspaceId && x.ProjectId == project.Id)
            .OrderBy(x => x.Role).ThenBy(x => x.Id).ToListAsync(cancellationToken);
    }

    public async Task AddEnvironmentAsync(Guid projectId, Guid operationId, EnvironmentRole role, EnvironmentKind kind, string externalId,
        string declaredScope, TargetState targetState, string hypotheses, CancellationToken cancellationToken = default)
    {
        DemandOperationId(operationId);
        var project = await GetProjectAsync(projectId, cancellationToken);
        await authorization.DemandAsync(project.WorkspaceId, WorkspaceOperation.ManageConnections);
        if (project.Status != ProjectStatus.Active)
        {
            throw new ArgumentException("An archived project cannot be changed.");
        }
        await using var db = await factory.CreateDbContextAsync(cancellationToken);
        await DemandActiveWorkspaceAsync(db, project.WorkspaceId, cancellationToken);
        var environment = new ProjectEnvironment
        {
            Id = operationId,
            WorkspaceId = project.WorkspaceId,
            ProjectId = project.Id,
            Role = role,
            Kind = kind,
            ExternalId = externalId.Trim(),
            DeclaredScope = declaredScope,
            TargetState = targetState,
            Hypotheses = hypotheses
        };
        var existing = await db.Environments.SingleOrDefaultAsync(x => x.WorkspaceId == project.WorkspaceId && x.Id == operationId, cancellationToken);
        if (existing is not null)
        {
            if (existing.ProjectId != projectId || existing.Role != role || existing.Kind != kind || existing.ExternalId != environment.ExternalId
                || existing.DeclaredScope != declaredScope || existing.TargetState != targetState || existing.Hypotheses != hypotheses)
            {
                throw new ConflictException();
            }
            return;
        }
        db.Environments.Add(environment);
        AddAudit(db, project.WorkspaceId, "EnvironmentDeclared", environment.Id);
        await db.SaveChangesAsync(cancellationToken);
    }

    public async Task SetMemberAsync(Guid workspaceId, UserIdentity identity, WorkspaceRole role, CancellationToken cancellationToken = default)
    {
        await authorization.RefreshAsync(cancellationToken);
        if (scope.IsPlatformAdmin)
        {
            await authorization.DemandAsync(workspaceId, WorkspaceOperation.AdministerPlatform);
        }
        else
        {
            await authorization.DemandAsync(workspaceId, WorkspaceOperation.ManageMembers);
        }
        await using var db = await factory.CreateDbContextAsync(cancellationToken);
        await using var fence = await WorkspaceFence.EnterActiveAsync(db, workspaceId, cancellationToken);
        var member = await db.Members.SingleOrDefaultAsync(x => x.WorkspaceId == workspaceId && x.TenantId == identity.TenantId && x.ObjectId == identity.ObjectId, cancellationToken);
        if (member is null)
        {
            member = new WorkspaceMember { WorkspaceId = workspaceId, TenantId = identity.TenantId, ObjectId = identity.ObjectId, Role = role };
            db.Members.Add(member);
        }
        else
        {
            if (member.Role == role)
            {
                return;
            }
            member.Role = role;
        }
        AddAudit(db, workspaceId, "WorkspaceMemberAssigned", member.Id);
        await db.SaveChangesAsync(cancellationToken);
        await fence.CommitAsync(cancellationToken);
    }

    private static void DemandOperationId(Guid id)
    {
        if (id == Guid.Empty)
        {
            throw new ArgumentException("A stable operation identifier is required for retries.");
        }
    }

    private static async Task DemandActiveWorkspaceAsync(ClarityDbContext db, Guid workspaceId, CancellationToken cancellationToken)
    {
        if (!await db.Workspaces.AnyAsync(x => x.Id == workspaceId && x.Status == WorkspaceStatus.Active, cancellationToken))
        {
            throw new AccessDeniedException();
        }
    }

    private void AddAudit(ClarityDbContext db, Guid workspaceId, string action, Guid resourceId) =>
        db.AuditEvents.Add(new AuditEvent
        {
            WorkspaceId = workspaceId,
            ActorTenantId = scope.Identity.TenantId,
            ActorObjectId = scope.Identity.ObjectId,
            Action = action,
            ResourceId = resourceId,
            CorrelationId = Activity.Current?.TraceId.ToString() ?? Guid.NewGuid().ToString("N")
        });
}
