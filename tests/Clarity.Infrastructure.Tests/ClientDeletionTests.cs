using Clarity.Core;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Shouldly;

namespace Clarity.Infrastructure.Tests;

[Collection("SQL lifecycle")]
public sealed class ClientDeletionTests
{
    [SqlFact]
    public async Task ArchivedEmptyClientIsDeletedUnderRowLevelSecurityAndItsTombstoneRetiresAfterAuditRetention()
    {
        await using var database = await TestDatabase.CreateAsync(application: true);
        var member = new UserIdentity(Guid.NewGuid(), Guid.NewGuid());
        var admin = new UserIdentity(Guid.NewGuid(), Guid.NewGuid());
        var workspace = new ClientWorkspace { Name = "Synthetic retired client" };
        var other = new ClientWorkspace { Name = "Synthetic kept client" };
        var bare = new ClientWorkspace { Name = "Synthetic bare client" };
        var scope = new WorkspaceScope(member, [workspace.Id, other.Id, bare.Id]);
        var factory = new TestContextFactory(database.ConnectionString, scope);
        await using (var db = await factory.CreateDbContextAsync())
        {
            db.Workspaces.AddRange(workspace, other, bare);
            foreach (var id in new[] { workspace.Id, other.Id })
            {
                db.Members.Add(new WorkspaceMember { WorkspaceId = id, TenantId = member.TenantId, ObjectId = member.ObjectId, Role = WorkspaceRole.WorkspaceManager });
                db.Connections.Add(new Connection { WorkspaceId = id, TenantId = Guid.NewGuid(), Name = "Synthetic", ProducerId = "graph", ConfigurationReference = "collector" });
            }
            await db.SaveChangesAsync();
        }
        await using (var db = await factory.CreateDbContextAsync())
        {
            // SQL refuses to remove the members, connections or row of a client that is not deleted, whatever the application asks.
            (await Should.ThrowAsync<SqlException>(() => db.Members.Where(x => x.WorkspaceId == workspace.Id).ExecuteDeleteAsync())).Message.ShouldContain("block predicate");
            (await Should.ThrowAsync<SqlException>(() => db.Connections.Where(x => x.WorkspaceId == workspace.Id).ExecuteDeleteAsync())).Message.ShouldContain("block predicate");
            (await Should.ThrowAsync<SqlException>(() => db.Workspaces.Where(x => x.Id == bare.Id).ExecuteDeleteAsync())).Message.ShouldContain("block predicate");
        }

        // A project creation holding the fence makes the archival wait, so no project can appear in a client being archived or deleted.
        await using (var writer = await factory.CreateDbContextAsync())
        {
            var fence = await WorkspaceFence.EnterActiveAsync(writer, workspace.Id, default);
            await using var archiver = await factory.CreateDbContextAsync();
            archiver.Database.SetCommandTimeout(30);
            var archive = archiver.Workspaces.Where(x => x.Id == workspace.Id)
                .ExecuteUpdateAsync(update => update.SetProperty(x => x.Status, WorkspaceStatus.Archived));
            await Task.Delay(500);
            archive.IsCompleted.ShouldBeFalse();
            await fence.CommitAsync(default);
            await fence.DisposeAsync();
            (await archive).ShouldBe(1);
        }
        await using (var db = await factory.CreateDbContextAsync())
        {
            await Should.ThrowAsync<AccessDeniedException>(() => WorkspaceFence.EnterActiveAsync(db, workspace.Id, default));
        }

        var service = new ClientDeletionService(s => new TestContextFactory(database.ConnectionString, s), TimeProvider.System);
        var project = new Project { WorkspaceId = workspace.Id, Name = "Synthetic leftover" };
        project.Archive();
        await using (var db = await factory.CreateDbContextAsync())
        {
            db.Projects.Add(project);
            await db.SaveChangesAsync();
        }
        (await service.InspectAsync(admin, workspace.Id)).ShouldBe(new ClientDeletionReadiness(WorkspaceStatus.Archived, 1, 0));
        (await Should.ThrowAsync<ClientDeletionBlockedException>(() => service.DeleteAsync(admin, workspace.Id, workspace.Name)))
            .Blocker.ShouldBe(ClientDeletionBlocker.Projects);
        await using (var db = await factory.CreateDbContextAsync())
        {
            await db.Projects.Where(x => x.Id == project.Id).ExecuteDeleteAsync();
        }

        // The administrator is not a member: the service scopes itself to the one client so RLS shows and removes its rows.
        await service.DeleteAsync(admin, workspace.Id, workspace.Name);
        await service.DeleteAsync(admin, workspace.Id, workspace.Name);
        await using (var db = await factory.CreateDbContextAsync())
        {
            (await db.Workspaces.Select(x => x.Id).ToListAsync()).ShouldBe([other.Id, bare.Id], ignoreOrder: true);
            var tombstone = await db.Workspaces.IgnoreQueryFilters([QueryFilters.Retired]).SingleAsync(x => x.Id == workspace.Id);
            tombstone.Status.ShouldBe(WorkspaceStatus.Deleted);
            tombstone.Name.ShouldBeEmpty();
            (await db.Members.Select(x => x.WorkspaceId).ToListAsync()).ShouldBe([other.Id]);
            (await db.Connections.Select(x => x.WorkspaceId).ToListAsync()).ShouldBe([other.Id]);
            (await db.AuditEvents.CountAsync(x => x.WorkspaceId == workspace.Id && x.Action == "WorkspaceDeleted")).ShouldBe(1);
        }

        var sweeper = new RetentionSweeper(database.ConnectionString, new MemoryArtifactStore(), new MemoryExportStore(), new RetentionOptions(),
            TimeProvider.System, NullLogger<RetentionSweeper>.Instance);
        (await sweeper.RunOnceAsync(default)).TombstonesRetired.ShouldBe(0);
        await using (var db = await factory.CreateDbContextAsync())
        {
            (await db.AuditEvents.CountAsync(x => x.WorkspaceId == workspace.Id)).ShouldBe(1);
        }
        await using (var administrator = PersistenceTests.Create(database.AdministratorConnectionString, [workspace.Id]))
        {
            await administrator.Database.ExecuteSqlAsync(
                $"UPDATE dbo.AuditEvents SET OccurredAtUtc = DATEADD(day, -800, OccurredAtUtc) WHERE WorkspaceId = {workspace.Id}");
        }
        (await sweeper.RunOnceAsync(default)).TombstonesRetired.ShouldBe(1);
        await using (var db = await factory.CreateDbContextAsync())
        {
            (await db.Workspaces.IgnoreQueryFilters().AnyAsync(x => x.Id == workspace.Id)).ShouldBeFalse();
            (await db.AuditEvents.IgnoreQueryFilters().AnyAsync(x => x.WorkspaceId == workspace.Id)).ShouldBeFalse();
            (await db.Workspaces.Select(x => x.Id).ToListAsync()).ShouldBe([other.Id, bare.Id], ignoreOrder: true);
        }
        (await sweeper.RunOnceAsync(default)).TombstonesRetired.ShouldBe(0);
    }
}
