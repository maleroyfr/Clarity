using System.Data;
using System.Diagnostics;
using System.Reflection;
using Clarity.Core;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;

namespace Clarity.Infrastructure;

/// <summary>Names of the <see cref="ClientWorkspace"/> query filters, so deletion and retention can opt out of one without the other.</summary>
public static class QueryFilters
{
    public const string Workspace = "Workspace";
    public const string Retired = "Retired";
}

/// <summary>
/// Fences writes that attach new rows to a client workspace (projects, members, connections) against archival and deletion. On SQL Server it
/// holds a shared lock on the active workspace row until the transaction ends, so a concurrent archival or deletion waits for the write, and a
/// write that starts after them sees the workspace inactive. Other providers only check the status.
/// </summary>
public sealed class WorkspaceFence : IAsyncDisposable
{
    private readonly IDbContextTransaction? owned;

    private WorkspaceFence(IDbContextTransaction? owned) => this.owned = owned;

    public static async Task<WorkspaceFence> EnterActiveAsync(ClarityDbContext db, Guid workspaceId, CancellationToken cancellationToken)
    {
        if (!db.Database.IsSqlServer())
        {
            if (!await db.Workspaces.AnyAsync(x => x.Id == workspaceId && x.Status == WorkspaceStatus.Active, cancellationToken))
            {
                throw new AccessDeniedException();
            }
            return new(null);
        }
        var owned = db.Database.CurrentTransaction is null ? await db.Database.BeginTransactionAsync(cancellationToken) : null;
        try
        {
            var active = await db.Database.SqlQuery<int>($"""
                SELECT COUNT(*) AS [Value] FROM dbo.ClientWorkspaces WITH (HOLDLOCK, ROWLOCK) WHERE Id = {workspaceId} AND Status = 0
                """).ToListAsync(cancellationToken);
            if (active.Single() != 1) { throw new AccessDeniedException(); }
            return new(owned);
        }
        catch
        {
            if (owned is not null) { await owned.DisposeAsync(); }
            throw;
        }
    }

    /// <summary>Commits the transaction the fence started; a fence entered inside the caller's transaction leaves the commit to the caller.</summary>
    public Task CommitAsync(CancellationToken cancellationToken) => owned?.CommitAsync(cancellationToken) ?? Task.CompletedTask;

    public ValueTask DisposeAsync() => owned?.DisposeAsync() ?? ValueTask.CompletedTask;
}

/// <summary>
/// Deletes an archived client whose projects have all been deleted. The caller authorizes a platform administrator first; this service then
/// works in a context scoped to that one workspace, so SQL row-level security shows every project and row of the client even to an
/// administrator who is not a member. In one serializable transaction it locks the client row, refuses while any project (active, archived or
/// being deleted) or any other workspace row remains, removes memberships and connection records, and turns the client into a hidden,
/// nameless tombstone with a "WorkspaceDeleted" audit event. The tombstone keeps the audit events valid until retention removes them and then
/// the tombstone itself (<see cref="RetireAsync"/>). Nothing outside Clarity's database is changed: no tenant, application, consent or
/// credential. Deleting an already deleted client changes nothing.
/// </summary>
public sealed class ClientDeletionService(Func<IWorkspaceContext, IDbContextFactory<ClarityDbContext>> factories, TimeProvider time)
{
    /// <summary>Workspace rows a client deletion removes itself or keeps for retention; any other row is unexpected and blocks.</summary>
    internal static readonly IReadOnlySet<Type> Handled = new HashSet<Type>
    {
        typeof(WorkspaceMember), typeof(Connection), typeof(AuditEvent)
    };

    private static readonly MethodInfo AnyRowMethod = typeof(ClientDeletionService).GetMethod(nameof(AnyRowAsync), BindingFlags.NonPublic | BindingFlags.Static)!;

    public async Task<ClientDeletionReadiness> InspectAsync(UserIdentity actor, Guid workspaceId, CancellationToken cancellationToken = default)
    {
        await using var db = await Factory(actor, workspaceId).CreateDbContextAsync(cancellationToken);
        var workspace = await db.Workspaces.AsNoTracking().IgnoreQueryFilters([QueryFilters.Retired])
            .SingleOrDefaultAsync(x => x.Id == workspaceId, cancellationToken) ?? throw new AccessDeniedException();
        var projects = await db.Projects.Where(x => x.WorkspaceId == workspaceId).GroupBy(x => x.Status == ProjectStatus.Deleting)
            .Select(x => new { Deleting = x.Key, Count = x.Count() }).ToListAsync(cancellationToken);
        return new(workspace.Status, projects.Sum(x => x.Count), projects.Where(x => x.Deleting).Sum(x => x.Count));
    }

    public async Task DeleteAsync(UserIdentity actor, Guid workspaceId, string confirmationName, CancellationToken cancellationToken = default)
    {
        await using var db = await Factory(actor, workspaceId).CreateDbContextAsync(cancellationToken);
        var sql = db.Database.IsSqlServer();
        await using var transaction = sql ? await db.Database.BeginTransactionAsync(IsolationLevel.Serializable, cancellationToken) : null;
        var workspace = await (sql
                ? db.Workspaces.FromSql($"SELECT * FROM dbo.ClientWorkspaces WITH (UPDLOCK, HOLDLOCK) WHERE Id = {workspaceId}")
                : db.Workspaces.Where(x => x.Id == workspaceId))
            .IgnoreQueryFilters([QueryFilters.Retired]).SingleOrDefaultAsync(cancellationToken) ?? throw new AccessDeniedException();
        if (workspace.Status == WorkspaceStatus.Deleted) { return; }
        if (!string.Equals(workspace.Name, confirmationName?.Trim(), StringComparison.Ordinal))
        {
            throw new ArgumentException("The confirmation does not match the client name.");
        }
        if (workspace.Status != WorkspaceStatus.Archived) { throw new ClientDeletionBlockedException(ClientDeletionBlocker.NotArchived); }
        if (await db.Projects.AnyAsync(x => x.WorkspaceId == workspaceId, cancellationToken))
        {
            throw new ClientDeletionBlockedException(ClientDeletionBlocker.Projects);
        }
        foreach (var entity in db.Model.GetEntityTypes().Select(x => x.ClrType)
            .Where(x => typeof(WorkspaceEntity).IsAssignableFrom(x) && !Handled.Contains(x)))
        {
            if (await (Task<bool>)AnyRowMethod.MakeGenericMethod(entity).Invoke(null, [db, workspaceId, cancellationToken])!)
            {
                throw new ClientDeletionBlockedException(ClientDeletionBlocker.ResidualData);
            }
        }
        var now = time.GetUtcNow();
        // The tombstone status is written first: SQL only lets the application delete members and connections of a deleted client.
        workspace.MarkDeleted(now);
        db.AuditEvents.Add(new AuditEvent
        {
            WorkspaceId = workspaceId,
            ResourceId = workspaceId,
            Action = "WorkspaceDeleted",
            OccurredAtUtc = now,
            ActorTenantId = actor.TenantId,
            ActorObjectId = actor.ObjectId,
            CorrelationId = Activity.Current?.TraceId.ToString() ?? Guid.NewGuid().ToString("N")
        });
        await db.SaveChangesAsync(cancellationToken);
        if (sql)
        {
            await db.Members.Where(x => x.WorkspaceId == workspaceId).ExecuteDeleteAsync(cancellationToken);
            await db.Connections.Where(x => x.WorkspaceId == workspaceId).ExecuteDeleteAsync(cancellationToken);
            await transaction!.CommitAsync(cancellationToken);
        }
        else
        {
            db.Members.RemoveRange(db.Members.Where(x => x.WorkspaceId == workspaceId));
            db.Connections.RemoveRange(db.Connections.Where(x => x.WorkspaceId == workspaceId));
            await db.SaveChangesAsync(cancellationToken);
        }
    }

    /// <summary>
    /// Removes a deleted client's tombstone once no audit event or other row references it. SQL foreign keys refuse the removal while any
    /// row remains, so an unexpected residual row keeps the tombstone instead of being lost; the result says whether it was removed.
    /// </summary>
    public static async Task<bool> RetireAsync(ClarityDbContext db, Guid workspaceId, CancellationToken cancellationToken)
    {
        if (await db.AuditEvents.AnyAsync(x => x.WorkspaceId == workspaceId, cancellationToken)) { return false; }
        return await db.Workspaces.IgnoreQueryFilters([QueryFilters.Retired])
            .Where(x => x.Id == workspaceId && x.Status == WorkspaceStatus.Deleted).ExecuteDeleteAsync(cancellationToken) == 1;
    }

    private IDbContextFactory<ClarityDbContext> Factory(UserIdentity actor, Guid workspaceId) =>
        factories(new WorkspaceScope(actor, [workspaceId], IsPlatformAdmin: true));

    private static Task<bool> AnyRowAsync<T>(ClarityDbContext db, Guid workspaceId, CancellationToken cancellationToken) where T : WorkspaceEntity =>
        db.Set<T>().AnyAsync(x => x.WorkspaceId == workspaceId, cancellationToken);
}
