using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Clarity.Contracts;
using Clarity.Core;
using Clarity.Infrastructure;
using Clarity.Web.Security;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;

namespace Clarity.Web.Services;

public sealed record DevelopmentDemoSummary(int Clients, int People, int UserRepresentations, int Projects,
    int Environments, int PublishedSections, int InventoryObjects, int Relationships, bool BlobConfigured,
    int PlansSeeded, int PlansPreserved);

public sealed class DevelopmentDemoService(
    IWebHostEnvironment host, IConfiguration configuration, FoundationService foundation, WorkspaceAuthorization authorization,
    IDbContextFactory<ClarityDbContext> factory, IWorkspaceContext scope, IProjectAccess access,
    PublicationService publisher, ScopeService scoping, DiscoveryCatalog catalog, PlanningService planning)
{
    public static bool IsLocalTarget(string environment, bool enabled, string? connection)
    {
        if (environment != "Development" || !enabled || string.IsNullOrWhiteSpace(connection)) { return false; }
        var sql = new SqlConnectionStringBuilder(connection);
        return sql.IntegratedSecurity && sql.InitialCatalog == "ClarityDev"
            && new[] { ".", "(local)", "localhost", @".\SQLEXPRESS", @"localhost\SQLEXPRESS" }
                .Contains(sql.DataSource, StringComparer.OrdinalIgnoreCase);
    }

    public async Task<DevelopmentDemoSummary> SeedAsync(CancellationToken token)
    {
        if (!IsLocalTarget(host.EnvironmentName, configuration.GetValue<bool>("DevelopmentDemo:Enabled"),
                configuration.GetConnectionString("Clarity")))
        {
            throw new InvalidOperationException("The demonstration requires an explicitly enabled local Development ClarityDev database.");
        }
        await authorization.RefreshAsync(token);
        await authorization.DemandAsync(Guid.Empty, WorkspaceOperation.AdministerPlatform);
        // A session-owned lock serializes explicit requests, including requests from another local preview process.
        await using var gate = await factory.CreateDbContextAsync(token);
        await gate.Database.OpenConnectionAsync(token);
        await using var command = gate.Database.GetDbConnection().CreateCommand();
        command.CommandText = """
            DECLARE @r int;
            EXEC @r = sys.sp_getapplock @Resource=N'ClarityDevelopmentDemoV1',
                @LockMode=N'Exclusive', @LockOwner=N'Session', @LockTimeout=0;
            SELECT @r;
            """;
        if (Convert.ToInt32(await command.ExecuteScalarAsync(token), System.Globalization.CultureInfo.InvariantCulture) < 0)
        {
            throw new ConflictException();
        }
        var plansSeeded = 0;
        var plansPreserved = 0;
        try
        {
            var expected = DevelopmentDemoData.Clients.Select((_, i) => DevelopmentDemoData.Id($"workspace:{i}")).ToArray();
            if (await gate.Workspaces.AnyAsync(w => !expected.Contains(w.Id), token))
            {
                throw new InvalidOperationException("Reset the dedicated ClarityDev database before loading this scenario set. Existing workspaces are never deleted by the seeder.");
            }
            for (var index = 0; index < DevelopmentDemoData.Clients.Count; index++)
            {
                await SeedClientAsync(index, token);
                if (await SeedPlanningAsync(index, token)) { plansSeeded++; }
                else { plansPreserved++; }
            }
        }
        finally
        {
            command.CommandText = "EXEC sys.sp_releaseapplock @Resource=N'ClarityDevelopmentDemoV1', @LockOwner=N'Session';";
            await command.ExecuteNonQueryAsync(CancellationToken.None);
        }

        await authorization.RefreshAsync(token);
        await using var db = await factory.CreateDbContextAsync(token);
        var workspaces = DevelopmentDemoData.Clients.Select((_, i) => DevelopmentDemoData.Id($"workspace:{i}")).ToArray();
        var syntheticPeople = Enumerable.Range(0, DevelopmentDemoData.Clients.Count)
            .SelectMany(client => Enumerable.Range(0, 4).Select(person => DevelopmentDemoData.Person(client, person))).ToArray();
        var keys = await db.ExternalKeys.Where(k => workspaces.Contains(k.WorkspaceId) && k.Type == "user" && k.IsPrimary && syntheticPeople.Contains(k.ExternalId))
            .Select(k => k.ExternalId).ToListAsync(token);
        var people = keys.Distinct(StringComparer.Ordinal).Count();
        if (people + DevelopmentAuthenticationHandler.Personas.Count > DevelopmentDemoData.PersonLimit)
        {
            throw new InvalidOperationException("The demonstration exceeds its global synthetic-person limit.");
        }
        return new(workspaces.Length, people, keys.Count,
            await db.Projects.CountAsync(x => workspaces.Contains(x.WorkspaceId), token),
            await db.Environments.CountAsync(x => workspaces.Contains(x.WorkspaceId), token),
            await db.SectionRuns.CountAsync(x => workspaces.Contains(x.WorkspaceId) && x.PublishedAtUtc != null, token),
            await db.InventoryObjects.CountAsync(x => workspaces.Contains(x.WorkspaceId), token),
            await db.InventoryRelationships.CountAsync(x => workspaces.Contains(x.WorkspaceId) && x.IsCurrent, token),
            !string.IsNullOrWhiteSpace(configuration["Storage:BlobServiceUri"]), plansSeeded, plansPreserved);
    }

    private async Task<bool> SeedPlanningAsync(int index, CancellationToken token)
    {
        var projectId = DevelopmentDemoData.Id($"project:{index}");
        var project = await access.RequireAsync(projectId, WorkspaceOperation.Read, token);
        await using var db = await factory.CreateDbContextAsync(token);
        if (await db.AuditEvents.AnyAsync(a => a.WorkspaceId == project.WorkspaceId && a.ResourceId == projectId
            && (a.Action == "DevelopmentDemoPlanningCompleted" || a.Action == "DevelopmentDemoPlanningPreserved"), token))
        { return false; }
        var state = await planning.ReadAsync(projectId, token);
        var started = await db.AuditEvents.SingleOrDefaultAsync(a => a.WorkspaceId == project.WorkspaceId && a.ResourceId == projectId
            && a.Action == "DevelopmentDemoPlanningStarted", token);
        if (project.Status != ProjectStatus.Active || started is null && state.Items.Count != 0)
        {
            await AuditAsync(project.WorkspaceId, projectId, "DevelopmentDemoPlanningPreserved", token);
            return false;
        }
        await access.RequireAsync(projectId, WorkspaceOperation.Qualify, token);
        started ??= await AuditAsync(project.WorkspaceId, projectId, "DevelopmentDemoPlanningStarted", token);
        var plan = DevelopmentDemoData.Plan(index, DateOnly.FromDateTime(started.OccurredAtUtc.UtcDateTime));
        var expected = plan.Items.ToDictionary(i => i.Id);
        var edges = plan.Dependencies.ToDictionary(d => d.Id);
        var resourceIds = expected.Keys.Concat(edges.Keys).Append(projectId).ToArray();
        if (await db.AuditEvents.AnyAsync(a => a.WorkspaceId == project.WorkspaceId && a.OccurredAtUtc >= started.OccurredAtUtc
            && a.ResourceId != null && resourceIds.Contains(a.ResourceId.Value)
            && (a.Action == "PlanItem.Updated" || a.Action == "PlanItem.Deleted" || a.Action == "PlanDependency.Removed"
                || a.Action == "Plan.Imported" || a.Action == "Plan.Replaced"), token)
            || state.Items.Any(i => !expected.TryGetValue(i.Id, out var item) || i.Revision != 1 || i.OperationId != item.OperationId
                || !PlanningRules.Matches(i, PlanningRules.Input(item)))
            || state.Dependencies.Any(d => !edges.TryGetValue(d.Id, out var edge)
                || d.PredecessorId != edge.PredecessorId || d.SuccessorId != edge.SuccessorId))
        {
            await AuditAsync(project.WorkspaceId, projectId, "DevelopmentDemoPlanningPreserved", token);
            return false;
        }
        foreach (var item in plan.Items)
        {
            await planning.SaveAsync(projectId, new(item.OperationId, null, 0, PlanningRules.Input(item)), token);
        }
        foreach (var edge in plan.Dependencies)
        {
            await planning.AddDependencyAsync(projectId, edge.Id, edge.PredecessorId, edge.SuccessorId, token);
        }
        await AuditAsync(project.WorkspaceId, projectId, "DevelopmentDemoPlanningCompleted", token);
        return true;
    }

    private async Task SeedClientAsync(int index, CancellationToken token)
    {
        var workspaceId = DevelopmentDemoData.Id($"workspace:{index}");
        var projectId = DevelopmentDemoData.Id($"project:{index}");
        await using (var db = await factory.CreateDbContextAsync(token))
        {
            if (await db.AuditEvents.AnyAsync(a => a.WorkspaceId == workspaceId && a.Action == "DevelopmentDemoCompleted", token)) { return; }
            if (await db.Workspaces.AnyAsync(w => w.Id == workspaceId, token)
                && !await db.AuditEvents.AnyAsync(a => a.WorkspaceId == workspaceId && a.Action == "DevelopmentDemoStarted", token))
            {
                throw new ConflictException();
            }
        }
        await foundation.CreateWorkspaceAsync(workspaceId, DevelopmentDemoData.Clients[index] + " (fictif)", true, token);
        await AuditAsync(workspaceId, workspaceId, "DevelopmentDemoStarted", token);
        await foundation.SetMemberAsync(workspaceId, scope.Identity, WorkspaceRole.WorkspaceManager, token);
        foreach (var (persona, role) in new[] { ("manager", WorkspaceRole.WorkspaceManager), ("consultant", WorkspaceRole.Consultant), ("reader", WorkspaceRole.Reader) })
        {
            await foundation.SetMemberAsync(workspaceId,
                new(DevelopmentAuthenticationHandler.SyntheticTenant, DevelopmentAuthenticationHandler.Personas[persona]), role, token);
        }
        var scenario = DevelopmentDemoData.Scenario(index);
        var description = "Données fictives. Aucune connexion ni collecte réelle. Aucun fichier source ni export disponible. Couverture et prérequis simulés.";
        await foundation.CreateProjectAsync(workspaceId, projectId, DevelopmentDemoData.ProjectName(index), scenario, description, token);
        {
            var kind = index is 1 or 3 ? EnvironmentKind.AdForest : EnvironmentKind.M365Tenant;
            await SeedEnvironmentAsync(index, projectId, EnvironmentRole.Source, kind, TargetState.Existing, token);
            if (scenario != ProjectScenario.AuditOnly)
            {
                await SeedEnvironmentAsync(index, projectId, EnvironmentRole.Target, EnvironmentKind.M365Tenant,
                    index == 1 ? TargetState.Planned : TargetState.Existing, token);
            }
            await access.RequireAsync(projectId, WorkspaceOperation.Qualify, token);
            await using var db = await factory.CreateDbContextAsync(token);
            var sourceId = DevelopmentDemoData.Id($"environment:{index}:Source");
            var users = await db.InventoryObjects.Where(o => o.WorkspaceId == workspaceId && o.EnvironmentId == sourceId && o.Type == "user")
                .OrderBy(o => o.Id).Select(o => o.Id).Take(3).ToListAsync(token);
            for (var user = 0; user < users.Count; user++)
            {
                await scoping.ApplyAsync(projectId, new(DevelopmentDemoData.Id($"decision:{index}:{user}"),
                    (ScopeValue)user, user == 0 ? "Vague pilote" : null,
                    "Décision synthétique de démonstration, à ne pas utiliser pour une migration réelle.", ObjectIds: [users[user]]), 1, token);
            }
        }
        if (scenario == ProjectScenario.AuditOnly)
        {
            var archived = DevelopmentDemoData.Id($"archived-project:{index}");
            await foundation.CreateProjectAsync(workspaceId, archived, "Audit précédent", scenario, description, token);
            await foundation.ArchiveProjectAsync(archived, token);
        }
        await AuditAsync(workspaceId, projectId, "DevelopmentDemoCompleted", token);
    }

    private async Task SeedEnvironmentAsync(int index, Guid projectId, EnvironmentRole role, EnvironmentKind kind, TargetState state, CancellationToken token)
    {
        var id = DevelopmentDemoData.Id($"environment:{index}:{role}");
        await foundation.AddEnvironmentAsync(projectId, id, role, kind,
            kind == EnvironmentKind.AdForest ? $"forest.{DevelopmentDemoData.Domain(index)}" : DevelopmentDemoData.Id($"tenant:{index}:{role}").ToString(),
            "Périmètre fictif de démonstration", state, state == TargetState.Planned ? "Cible non provisionnée, démonstration." : "", token);
        if (state == TargetState.Planned) { return; }
        await access.RequireAsync(projectId, WorkspaceOperation.Collect, token);
        ProjectEnvironment environment;
        await using (var db = await factory.CreateDbContextAsync(token)) { environment = await db.Environments.SingleAsync(e => e.Id == id, token); }
        foreach (var package in DevelopmentDemoData.Packages(index, environment, catalog))
        {
            await access.RequireAsync(projectId, WorkspaceOperation.Collect, token);
            await using (var db = await factory.CreateDbContextAsync(token))
            {
                if (!await db.CollectionRuns.AnyAsync(r => r.Id == package.Manifest.RunId && r.WorkspaceId == environment.WorkspaceId, token))
                {
                    db.CollectionRuns.Add(new()
                    {
                        Id = package.Manifest.RunId,
                        WorkspaceId = environment.WorkspaceId,
                        ProjectId = projectId,
                        EnvironmentId = id,
                        ExternalRunId = package.Manifest.RunId,
                        ProducerId = package.Manifest.ProducerId,
                        ProducerVersion = package.Manifest.ProducerVersion,
                        ScopeJson = DiscoveryScope.Serialize(package.Manifest.Scope),
                        ScopeHash = DiscoveryScope.Hash(package.Manifest.Scope),
                        ManifestJson = JsonSerializer.Serialize(package.Manifest, ContractJson.Options),
                        ContentHash = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(package, ContractJson.Options)))),
                        State = CollectionRunState.Completed,
                        Channel = CollectionChannel.Report,
                        StartedAtUtc = package.Manifest.StartedAtUtc,
                        CompletedAtUtc = package.Manifest.CompletedAtUtc,
                        ConfirmedAtUtc = DateTimeOffset.UtcNow,
                        ActorTenantId = scope.Identity.TenantId,
                        ActorObjectId = scope.Identity.ObjectId,
                        CorrelationId = System.Diagnostics.Activity.Current?.TraceId.ToString() ?? Guid.NewGuid().ToString("N")
                    });
                    db.SectionRuns.AddRange(package.Results.Select(s => new SectionRun
                    {
                        WorkspaceId = environment.WorkspaceId,
                        RunId = package.Manifest.RunId,
                        SectionId = s.SectionId,
                        CapabilityId = s.CapabilityId,
                        ScopeJson = DiscoveryScope.Serialize(s.Scope),
                        ScopeHash = DiscoveryScope.Hash(s.Scope),
                        Coverage = s.Status,
                        ResultJson = JsonSerializer.Serialize(s, ContractJson.Options),
                        ObjectCount = s.ObjectCount,
                        RelationshipCount = s.RelationshipCount
                    }));
                    await db.SaveChangesAsync(token);
                }
            }
            foreach (var section in package.Results) { await publisher.PublishSectionAsync(projectId, package.Manifest.RunId, package, section.SectionId, token); }
        }
    }

    private async Task<AuditEvent> AuditAsync(Guid workspace, Guid resource, string action, CancellationToken token)
    {
        await authorization.RefreshAsync(token);
        await authorization.DemandAsync(Guid.Empty, WorkspaceOperation.AdministerPlatform);
        await using var db = await factory.CreateDbContextAsync(token);
        var entry = await db.AuditEvents.SingleOrDefaultAsync(a => a.WorkspaceId == workspace && a.ResourceId == resource && a.Action == action, token);
        if (entry is null)
        {
            entry = new()
            {
                WorkspaceId = workspace,
                ResourceId = resource,
                Action = action,
                ActorTenantId = scope.Identity.TenantId,
                ActorObjectId = scope.Identity.ObjectId,
                CorrelationId = System.Diagnostics.Activity.Current?.TraceId.ToString() ?? Guid.NewGuid().ToString("N")
            };
            db.AuditEvents.Add(entry);
            await db.SaveChangesAsync(token);
        }
        return entry;
    }
}
