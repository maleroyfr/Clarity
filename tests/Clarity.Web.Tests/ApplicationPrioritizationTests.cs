using System.Text.Json;
using Clarity.Contracts;
using Clarity.Core;
using Clarity.Infrastructure;
using Clarity.Web.Security;
using Shouldly;

namespace Clarity.Web.Tests;

public sealed class ApplicationPrioritizationTests
{
    [Fact]
    public async Task SingleConfirmedSnapshotPreservesUnobservedObjectsAndIndividualDecisions()
    {
        await using var app = new FoundationApplication();
        var (project, _) = await app.SeedAsync();
        var ws = DevelopmentAuthenticationHandler.AlphaWorkspace;
        var tenant = Guid.NewGuid();
        var environment = new ProjectEnvironment
        {
            WorkspaceId = ws,
            ProjectId = project,
            Role = EnvironmentRole.Source,
            Kind = EnvironmentKind.M365Tenant,
            ExternalId = tenant.ToString()
        };
        var application = new InventoryObject
        {
            WorkspaceId = ws,
            EnvironmentId = environment.Id,
            Type = "application",
            DisplayName = "Synthetic registration",
            Presence = InventoryPresence.Observed
        };
        var principal = new InventoryObject
        {
            WorkspaceId = ws,
            EnvironmentId = environment.Id,
            Type = "servicePrincipal",
            DisplayName = "Synthetic principal",
            Presence = InventoryPresence.Observed
        };
        var unobserved = new InventoryObject
        {
            WorkspaceId = ws,
            EnvironmentId = environment.Id,
            Type = "application",
            DisplayName = "Synthetic unobserved",
            Presence = InventoryPresence.Observed
        };
        var appId = Guid.NewGuid().ToString();
        var context = new ApplicationUsageContext(ApplicationUsageFormat.Legacy, tenant,
            new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero), new(2026, 2, 1, 0, 0, 0, TimeSpan.Zero),
            new(2026, 2, 2, 0, 0, 0, TimeSpan.Zero), "contoso.example", [], 10, false, true);
        var snapshot = new ApplicationUsageSnapshot
        {
            WorkspaceId = ws,
            ProjectId = project,
            EnvironmentId = environment.Id,
            ContextJson = JsonSerializer.Serialize(context, ContractJson.Options),
            DiagnosticsJson = "{}",
            InterpretationHash = new string('a', 64),
            ContentHash = new string('b', 64),
            BlobName = $"{ws:N}/synthetic.csv",
            CorrelationId = "synthetic",
            ConfirmedAtUtc = DateTimeOffset.UtcNow
        };
        await using (var db = app.CreateUnscopedContext())
        {
            db.AddRange(environment, application, principal, unobserved, snapshot);
            foreach (var item in new[] { application, principal })
            {
                db.AlternateKeyPeriods.Add(new AlternateKeyPeriod
                {
                    WorkspaceId = ws,
                    EnvironmentId = environment.Id,
                    ObjectId = item.Id,
                    ObservationId = Guid.NewGuid(),
                    Namespace = "appId",
                    Type = item.Type,
                    OriginalValue = appId,
                    NormalizedValue = appId
                });
            }
            db.ApplicationUsageRows.Add(new ApplicationUsageRow
            {
                WorkspaceId = ws,
                SnapshotId = snapshot.Id,
                Line = 2,
                AppId = appId,
                IdentifiableUsers = 12,
                MixedEvents = 30
            });
            db.Assessments.Add(new Assessment
            {
                WorkspaceId = ws,
                ProjectId = project,
                EnvironmentId = environment.Id,
                ObjectId = application.Id,
                Kind = AssessmentKind.ApplicationPriority,
                Revision = 1,
                Priority = ApplicationPriorityValue.High,
                ResponsibleOwner = "Synthetic owner",
                Reason = "Synthetic reason",
                MetadataFingerprint = new string('c', 64)
            });
            db.ScopeDecisions.Add(new ScopeDecision
            {
                WorkspaceId = ws,
                ProjectId = project,
                EnvironmentId = environment.Id,
                ObjectId = application.Id,
                Value = ScopeValue.Include,
                Wave = "Synthetic wave",
                Fingerprint = new string('d', 64),
                Revision = 1
            });
            await db.SaveChangesAsync(TestContext.Current.CancellationToken);
        }
        var service = app.CreateApplicationPrioritization("reader");
        var first = await service.PageAsync(project, environment.Id, snapshot.Id,
            new(0, 1, Descending: true, Sort: nameof(ApplicationPrioritizationRow.Users)), TestContext.Current.CancellationToken);
        first.TotalCount.ShouldBe(3);
        var row = first.Items.ShouldHaveSingleItem();
        (row.Id, row.Users, row.MixedEvents, row.Priority, row.Owner, row.Scope, row.Wave).ShouldBe(
            (application.Id, 12L, 30L, ApplicationPriorityValue.High, "Synthetic owner", ScopeValue.Include, "Synthetic wave"));
        var remaining = await service.PageAsync(project, environment.Id, snapshot.Id,
            new(1, 2, Descending: true, Sort: nameof(ApplicationPrioritizationRow.Users)), TestContext.Current.CancellationToken);
        remaining.Items.Count.ShouldBe(2);
        remaining.Items.All(item => item.Users is null).ShouldBeTrue();
        (await service.LatestSnapshotAsync(project, environment.Id, TestContext.Current.CancellationToken))!.Id.ShouldBe(snapshot.Id);
    }

    [Fact]
    public async Task ConsentedSamplesShowOnlyDirectAssignmentsForTheResolvedApplication()
    {
        await using var app = new FoundationApplication();
        var (project, _) = await app.SeedAsync();
        var ct = TestContext.Current.CancellationToken;
        var ws = DevelopmentAuthenticationHandler.AlphaWorkspace;
        var tenant = Guid.NewGuid();
        var environment = new ProjectEnvironment
        {
            WorkspaceId = ws,
            ProjectId = project,
            Role = EnvironmentRole.Source,
            Kind = EnvironmentKind.M365Tenant,
            ExternalId = tenant.ToString()
        };
        var principal = new InventoryObject
        {
            WorkspaceId = ws,
            EnvironmentId = environment.Id,
            Type = "servicePrincipal",
            DisplayName = "Synthetic principal",
            Presence = InventoryPresence.Observed
        };
        var user = new InventoryObject
        {
            WorkspaceId = ws,
            EnvironmentId = environment.Id,
            Type = "user",
            DisplayName = "Synthetic user",
            Presence = InventoryPresence.Observed
        };
        var assignment = new InventoryObject
        {
            WorkspaceId = ws,
            EnvironmentId = environment.Id,
            Type = "appRoleAssignment",
            Presence = InventoryPresence.Observed
        };
        var appId = Guid.NewGuid().ToString();
        var context = new ApplicationUsageContext(ApplicationUsageFormat.Legacy, tenant,
            new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero), new(2026, 2, 1, 0, 0, 0, TimeSpan.Zero),
            new(2026, 2, 2, 0, 0, 0, TimeSpan.Zero), "contoso.example", [], 10, true, true);
        var snapshot = new ApplicationUsageSnapshot
        {
            WorkspaceId = ws,
            ProjectId = project,
            EnvironmentId = environment.Id,
            ContextJson = JsonSerializer.Serialize(context, ContractJson.Options),
            DiagnosticsJson = "{}",
            InterpretationHash = new string('a', 64),
            ContentHash = new string('b', 64),
            BlobName = $"{ws:N}/synthetic.csv",
            CorrelationId = "synthetic"
        };
        var aggregate = new ApplicationUsageSnapshot
        {
            WorkspaceId = ws,
            ProjectId = project,
            EnvironmentId = environment.Id,
            ContextJson = JsonSerializer.Serialize(context with { RetainUserDetails = false }, ContractJson.Options),
            DiagnosticsJson = "{}",
            InterpretationHash = new string('c', 64),
            ContentHash = new string('d', 64),
            BlobName = $"{ws:N}/aggregate.csv",
            CorrelationId = "synthetic"
        };
        await using (var db = app.CreateUnscopedContext())
        {
            db.AddRange(environment, principal, user, assignment, snapshot, aggregate, new AlternateKeyPeriod
            {
                WorkspaceId = ws,
                EnvironmentId = environment.Id,
                ObjectId = principal.Id,
                ObservationId = Guid.NewGuid(),
                Namespace = "appId",
                Type = principal.Type,
                OriginalValue = appId,
                NormalizedValue = appId
            }, new ApplicationUsageRow { WorkspaceId = ws, SnapshotId = snapshot.Id, Line = 2, AppId = appId },
                new InventoryRelationship
                {
                    WorkspaceId = ws,
                    EnvironmentId = environment.Id,
                    FromObjectId = assignment.Id,
                    ToObjectId = principal.Id,
                    RelationType = "appRoleAssignmentResource",
                    FromJson = "{}",
                    ToJson = "{}",
                    IsCurrent = true
                },
                new InventoryRelationship
                {
                    WorkspaceId = ws,
                    EnvironmentId = environment.Id,
                    FromObjectId = assignment.Id,
                    ToObjectId = user.Id,
                    RelationType = "appRoleAssignmentPrincipal",
                    FromJson = "{}",
                    ToJson = "{}",
                    IsCurrent = true
                },
                new ScopeDecision
                {
                    WorkspaceId = ws,
                    ProjectId = project,
                    EnvironmentId = environment.Id,
                    ObjectId = user.Id,
                    Value = ScopeValue.Exclude,
                    Wave = "Synthetic wave",
                    Fingerprint = new string('e', 64),
                    Revision = 1
                });
            await db.SaveChangesAsync(ct);
        }
        var service = app.CreateApplicationUsageService("reader");
        var result = await service.AssignmentsAsync(project, snapshot.Id, appId, ct);
        result.PrincipalResolved.ShouldBeTrue();
        var item = result.Items.ShouldHaveSingleItem();
        (item.ObjectId, item.Scope, item.Wave).ShouldBe((user.Id, ScopeValue.Exclude, "Synthetic wave"));
        (await service.AssignmentsAsync(project, snapshot.Id, Guid.NewGuid().ToString(), ct)).PrincipalResolved.ShouldBeFalse();
        await Should.ThrowAsync<AccessDeniedException>(() => service.AssignmentsAsync(project, aggregate.Id, appId, ct));
        await Should.ThrowAsync<AccessDeniedException>(() => app.CreateApplicationUsageService("platform-admin")
            .AssignmentsAsync(project, snapshot.Id, appId, ct));
        var duplicate = new InventoryObject
        {
            WorkspaceId = ws,
            EnvironmentId = environment.Id,
            Type = "servicePrincipal",
            DisplayName = "Synthetic duplicate principal",
            Presence = InventoryPresence.Observed
        };
        await using (var db = app.CreateUnscopedContext())
        {
            db.AddRange(duplicate, new AlternateKeyPeriod
            {
                WorkspaceId = ws,
                EnvironmentId = environment.Id,
                ObjectId = duplicate.Id,
                ObservationId = Guid.NewGuid(),
                Namespace = "appId",
                Type = duplicate.Type,
                OriginalValue = appId,
                NormalizedValue = appId
            });
            await db.SaveChangesAsync(ct);
        }
        var ambiguous = await service.AssignmentsAsync(project, snapshot.Id, appId, ct);
        ambiguous.PrincipalResolved.ShouldBeFalse();
        ambiguous.Items.ShouldBeEmpty();
    }
}
