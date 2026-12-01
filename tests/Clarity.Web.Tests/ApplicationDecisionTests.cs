using System.Text.Json;
using Clarity.Contracts;
using Clarity.Core;
using Clarity.Infrastructure;
using Clarity.Web.Security;
using Microsoft.EntityFrameworkCore;
using Shouldly;

namespace Clarity.Web.Tests;

public sealed class ApplicationDecisionTests
{
    [Fact]
    public async Task ThirdPartyPreparationRequiresComparablePublisherAndApplicationType()
    {
        if (string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("CLARITY_TEST_SQL")))
        { Assert.Skip("SQL integration test skipped: set CLARITY_TEST_SQL to a disposable SQL Server (provided by CI)."); }
        await using var app = new FoundationApplication(sql: true);
        await app.SeedAsync();
        var ct = TestContext.Current.CancellationToken;
        var workspace = DevelopmentAuthenticationHandler.AlphaWorkspace;
        var project = new Project { WorkspaceId = workspace, Name = "Synthetic migration", Scenario = ProjectScenario.CarveIn };
        var source = new ProjectEnvironment
        {
            WorkspaceId = workspace,
            ProjectId = project.Id,
            Kind = EnvironmentKind.M365Tenant,
            Role = EnvironmentRole.Source,
            ExternalId = Guid.NewGuid().ToString()
        };
        var target = new ProjectEnvironment
        {
            WorkspaceId = workspace,
            ProjectId = project.Id,
            Kind = EnvironmentKind.M365Tenant,
            Role = EnvironmentRole.Target,
            ExternalId = Guid.NewGuid().ToString()
        };
        var collectionScope = new CollectionScope("tenant", source.ExternalId);
        var run = new CollectionRun
        {
            WorkspaceId = workspace,
            ProjectId = project.Id,
            EnvironmentId = source.Id,
            ExternalRunId = Guid.NewGuid(),
            ProducerId = "clarity.graph.applicationsSso",
            ProducerVersion = "1.0.0",
            ScopeJson = DiscoveryScope.Serialize(collectionScope),
            ScopeHash = DiscoveryScope.Hash(collectionScope),
            ManifestJson = "{}",
            ContentHash = new string('a', 64),
            CorrelationId = "synthetic"
        };
        var section = new SectionRun
        {
            WorkspaceId = workspace,
            RunId = run.Id,
            SectionId = "applicationsSso.servicePrincipals",
            CapabilityId = "applicationsSso.servicePrincipals",
            ScopeJson = run.ScopeJson,
            ScopeHash = run.ScopeHash,
            ResultJson = JsonSerializer.Serialize(new SectionResult("applicationsSso.servicePrincipals", "applicationsSso.servicePrincipals",
                CoverageStatus.Complete, collectionScope, ["servicePrincipalType", "appOwnerOrganizationId"], [], 4, 0, [], []), ContractJson.Options),
            Coverage = CoverageStatus.Complete,
            PublishedAtUtc = DateTimeOffset.UtcNow
        };
        var principals = Enumerable.Range(0, 4).Select(_ => new InventoryObject
        {
            WorkspaceId = workspace,
            EnvironmentId = source.Id,
            Type = "servicePrincipal",
            Presence = InventoryPresence.Observed
        }).ToArray();
        await using (var db = app.CreateUnscopedContext())
        {
            db.AddRange(project, source, target, run, section);
            for (var index = 0; index < principals.Length; index++)
            {
                var principal = principals[index];
                var observation = new ObjectObservation { WorkspaceId = workspace, ObjectId = principal.Id, SectionRunId = section.Id, AttributesJson = "{}" };
                var owner = index == 2 ? source.ExternalId : Guid.NewGuid().ToString();
                db.AddRange(principal, observation, new ExternalKey
                {
                    WorkspaceId = workspace,
                    EnvironmentId = source.Id,
                    ObjectId = principal.Id,
                    Type = principal.Type,
                    Namespace = "microsoft.graph",
                    ExternalId = Guid.NewGuid().ToString()
                }, new CurrentValue
                {
                    WorkspaceId = workspace,
                    ObjectId = principal.Id,
                    ObservationId = observation.Id,
                    Field = "servicePrincipalType",
                    ValueJson = JsonSerializer.Serialize(index == 1 ? "ManagedIdentity" : "Application")
                }, new CurrentValue
                {
                    WorkspaceId = workspace,
                    ObjectId = principal.Id,
                    ObservationId = observation.Id,
                    Field = "appOwnerOrganizationId",
                    ValueJson = JsonSerializer.Serialize(owner),
                    Conflicting = index == 3
                });
            }
            await db.SaveChangesAsync(ct);
        }
        var service = app.CreateApplicationDecisionService("consultant");
        for (var index = 0; index < principals.Length; index++)
        {
            var principal = principals[index];
            var state = await service.ReadAsync(project.Id, principal.Id, target.Id, AssessmentKind.ApplicationPreparation, ct);
            var input = new ApplicationDecisionInput(Guid.NewGuid(), 0, state.Fingerprint,
                ApplicationPreparationAction.InstantiateEnterpriseApplication, null, "Synthetic reason", "Synthetic evidence", null, null, null);
            await Should.ThrowAsync<ArgumentException>(() => service.RecordAsync(project.Id, principal.Id, target.Id,
                AssessmentKind.ApplicationPreparation, input with { OperationId = Guid.NewGuid(), Action = ApplicationPreparationAction.RecreateRegistration }, ct));
            if (index == 0) { await service.RecordAsync(project.Id, principal.Id, target.Id, AssessmentKind.ApplicationPreparation, input, ct); }
            else
            {
                await Should.ThrowAsync<ArgumentException>(() => service.RecordAsync(project.Id, principal.Id, target.Id,
                    AssessmentKind.ApplicationPreparation, input, ct));
            }
        }
    }

    [Theory]
    [InlineData(ProjectScenario.TenantToTenant)]
    [InlineData(ProjectScenario.CarveOut)]
    [InlineData(ProjectScenario.CarveIn)]
    [InlineData(ProjectScenario.AuditOnly)]
    public async Task PreparationIsAvailableOnlyForMigrationScenarios(ProjectScenario scenario)
    {
        await using var app = new FoundationApplication();
        await app.SeedAsync();
        var ct = TestContext.Current.CancellationToken;
        var workspace = DevelopmentAuthenticationHandler.AlphaWorkspace;
        var project = new Project { WorkspaceId = workspace, Name = "Synthetic scenario", Scenario = scenario };
        var source = new ProjectEnvironment
        {
            WorkspaceId = workspace,
            ProjectId = project.Id,
            Kind = EnvironmentKind.M365Tenant,
            Role = EnvironmentRole.Source,
            ExternalId = Guid.NewGuid().ToString()
        };
        var target = new ProjectEnvironment
        {
            WorkspaceId = workspace,
            ProjectId = project.Id,
            Kind = EnvironmentKind.M365Tenant,
            Role = EnvironmentRole.Target,
            ExternalId = Guid.NewGuid().ToString()
        };
        var item = new InventoryObject
        {
            WorkspaceId = workspace,
            EnvironmentId = source.Id,
            Type = "application",
            DisplayName = "Synthetic application",
            Presence = InventoryPresence.Observed
        };
        await using (var db = app.CreateUnscopedContext())
        {
            db.AddRange(project, source, target, item, new ExternalKey
            {
                WorkspaceId = workspace,
                EnvironmentId = source.Id,
                ObjectId = item.Id,
                Type = item.Type,
                Namespace = "microsoft.graph",
                ExternalId = Guid.NewGuid().ToString()
            });
            await db.SaveChangesAsync(ct);
        }
        var service = app.CreateApplicationDecisionService("reader");
        if (scenario == ProjectScenario.AuditOnly)
        {
            await Should.ThrowAsync<ArgumentException>(() => service.ReadAsync(project.Id, item.Id, target.Id, AssessmentKind.ApplicationPreparation, ct));
        }
        else
        {
            var state = await service.ReadAsync(project.Id, item.Id, target.Id, AssessmentKind.ApplicationPreparation, ct);
            state.Current.ShouldBeNull();
            state.NeedsReview.ShouldBeFalse();
        }
        await Should.ThrowAsync<AccessDeniedException>(() => app.CreateApplicationDecisionService("platform-admin")
            .ReadAsync(project.Id, item.Id, target.Id, AssessmentKind.ApplicationPreparation, ct));
    }

    [Fact]
    public async Task AssignedUserScopeAffectsTheApplicationBasisButUnrelatedScopeDoesNot()
    {
        await using var app = new FoundationApplication();
        await app.SeedAsync();
        var ct = TestContext.Current.CancellationToken;
        var workspace = DevelopmentAuthenticationHandler.AlphaWorkspace;
        var project = new Project { WorkspaceId = workspace, Name = "Synthetic migration", Scenario = ProjectScenario.CarveOut };
        var source = new ProjectEnvironment
        {
            WorkspaceId = workspace,
            ProjectId = project.Id,
            Kind = EnvironmentKind.M365Tenant,
            Role = EnvironmentRole.Source,
            ExternalId = Guid.NewGuid().ToString()
        };
        var target = new ProjectEnvironment
        {
            WorkspaceId = workspace,
            ProjectId = project.Id,
            Kind = EnvironmentKind.M365Tenant,
            Role = EnvironmentRole.Target,
            ExternalId = Guid.NewGuid().ToString()
        };
        var principal = new InventoryObject
        {
            WorkspaceId = workspace,
            EnvironmentId = source.Id,
            Type = "servicePrincipal",
            DisplayName = "Synthetic principal",
            Presence = InventoryPresence.Observed
        };
        var assignment = new InventoryObject
        {
            WorkspaceId = workspace,
            EnvironmentId = source.Id,
            Type = "appRoleAssignment",
            Presence = InventoryPresence.Observed
        };
        var person = new InventoryObject { WorkspaceId = workspace, EnvironmentId = source.Id, Type = "user", Presence = InventoryPresence.Observed };
        var unrelated = new InventoryObject { WorkspaceId = workspace, EnvironmentId = source.Id, Type = "user", Presence = InventoryPresence.Observed };
        await using (var db = app.CreateUnscopedContext())
        {
            db.AddRange(project, source, target, principal, assignment, person, unrelated, new ExternalKey
            {
                WorkspaceId = workspace,
                EnvironmentId = source.Id,
                ObjectId = principal.Id,
                Type = principal.Type,
                Namespace = "microsoft.graph",
                ExternalId = Guid.NewGuid().ToString()
            }, new InventoryRelationship
            {
                WorkspaceId = workspace,
                EnvironmentId = source.Id,
                FromObjectId = assignment.Id,
                ToObjectId = principal.Id,
                RelationType = "appRoleAssignmentResource",
                FromJson = "{}",
                ToJson = "{}",
                IsCurrent = true
            }, new InventoryRelationship
            {
                WorkspaceId = workspace,
                EnvironmentId = source.Id,
                FromObjectId = assignment.Id,
                ToObjectId = person.Id,
                RelationType = "appRoleAssignmentPrincipal",
                FromJson = "{}",
                ToJson = "{}",
                IsCurrent = true
            });
            await db.SaveChangesAsync(ct);
        }
        var service = app.CreateApplicationDecisionService("consultant");
        var initial = await service.ReadAsync(project.Id, principal.Id, target.Id, AssessmentKind.ApplicationPreparation, ct);
        await using (var db = app.CreateUnscopedContext())
        {
            db.ScopeDecisions.Add(new ScopeDecision
            {
                WorkspaceId = workspace,
                ProjectId = project.Id,
                EnvironmentId = source.Id,
                ObjectId = unrelated.Id,
                Value = ScopeValue.Include,
                Fingerprint = new string('a', 64),
                Revision = 1
            });
            await db.SaveChangesAsync(ct);
        }
        (await service.ReadAsync(project.Id, principal.Id, target.Id, AssessmentKind.ApplicationPreparation, ct)).Fingerprint
            .ShouldBe(initial.Fingerprint);
        await using (var db = app.CreateUnscopedContext())
        {
            db.ScopeDecisions.Add(new ScopeDecision
            {
                WorkspaceId = workspace,
                ProjectId = project.Id,
                EnvironmentId = source.Id,
                ObjectId = person.Id,
                Value = ScopeValue.Include,
                Wave = "Synthetic wave",
                Fingerprint = new string('a', 64),
                Revision = 1
            });
            await db.SaveChangesAsync(ct);
        }
        (await service.ReadAsync(project.Id, principal.Id, target.Id, AssessmentKind.ApplicationPreparation, ct)).Fingerprint
            .ShouldNotBe(initial.Fingerprint);
    }

    [Theory]
    [InlineData(true)]
    public async Task DecisionsAreTargetSpecificAuthorizedRevisionedAndReviewScopeChanges(bool sql)
    {
        if (sql && string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("CLARITY_TEST_SQL")))
        { Assert.Skip("SQL integration test skipped: set CLARITY_TEST_SQL to a disposable SQL Server (provided by CI)."); }
        await using var app = new FoundationApplication(sql: sql);
        await app.SeedAsync();
        var ct = TestContext.Current.CancellationToken;
        var workspace = DevelopmentAuthenticationHandler.AlphaWorkspace;
        var project = new Project { WorkspaceId = workspace, Name = "Synthetic migration", Scenario = ProjectScenario.TenantToTenant };
        var audit = new Project { WorkspaceId = workspace, Name = "Synthetic audit", Scenario = ProjectScenario.AuditOnly };
        var source = new ProjectEnvironment
        {
            WorkspaceId = workspace,
            ProjectId = project.Id,
            Kind = EnvironmentKind.M365Tenant,
            Role = EnvironmentRole.Source,
            ExternalId = Guid.NewGuid().ToString()
        };
        var target = new ProjectEnvironment
        {
            WorkspaceId = workspace,
            ProjectId = project.Id,
            Kind = EnvironmentKind.M365Tenant,
            Role = EnvironmentRole.Target,
            ExternalId = Guid.NewGuid().ToString()
        };
        var other = new ProjectEnvironment
        {
            WorkspaceId = workspace,
            ProjectId = project.Id,
            Kind = EnvironmentKind.M365Tenant,
            Role = EnvironmentRole.Target,
            TargetState = TargetState.Planned,
            ExternalId = ""
        };
        var item = new InventoryObject
        {
            WorkspaceId = workspace,
            EnvironmentId = source.Id,
            Type = "application",
            DisplayName = "Synthetic application",
            Presence = InventoryPresence.Observed
        };
        var collectionScope = new CollectionScope("tenant", source.ExternalId);
        var run = new CollectionRun
        {
            WorkspaceId = workspace,
            ProjectId = project.Id,
            EnvironmentId = source.Id,
            ExternalRunId = Guid.NewGuid(),
            ProducerId = "clarity.graph.applicationsSso",
            ProducerVersion = "1.0.0",
            ScopeJson = DiscoveryScope.Serialize(collectionScope),
            ScopeHash = DiscoveryScope.Hash(collectionScope),
            ManifestJson = "{}",
            ContentHash = new string('a', 64),
            CorrelationId = "synthetic"
        };
        var section = new SectionRun
        {
            WorkspaceId = workspace,
            RunId = run.Id,
            SectionId = "applicationsSso.applications",
            CapabilityId = "applicationsSso.applications",
            ScopeJson = run.ScopeJson,
            ScopeHash = run.ScopeHash,
            ResultJson = "{}",
            Coverage = CoverageStatus.Partial,
            PublishedAtUtc = DateTimeOffset.UtcNow
        };
        var observation = new ObjectObservation
        {
            WorkspaceId = workspace,
            ObjectId = item.Id,
            SectionRunId = section.Id,
            AttributesJson = "{}"
        };
        await using (var db = app.CreateUnscopedContext())
        {
            db.AddRange(project, audit, source, target, other, item, run, section, observation, new ExternalKey
            {
                WorkspaceId = workspace,
                EnvironmentId = source.Id,
                ObjectId = item.Id,
                Type = item.Type,
                Namespace = "microsoft.graph",
                ExternalId = Guid.NewGuid().ToString()
            });
            await db.SaveChangesAsync(ct);
        }
        var consultant = app.CreateApplicationDecisionService("consultant");
        var reader = app.CreateApplicationDecisionService("reader");
        var administrator = app.CreateApplicationDecisionService("platform-admin");
        const AssessmentKind preparation = AssessmentKind.ApplicationPreparation;
        const AssessmentKind verification = AssessmentKind.ApplicationVerification;
        var initial = await consultant.ReadAsync(project.Id, item.Id, target.Id, preparation, ct);
        var first = new ApplicationDecisionInput(Guid.NewGuid(), 0, initial.Fingerprint, ApplicationPreparationAction.RecreateRegistration,
            null, "Synthetic reason", "Synthetic ticket", null, "Synthetic owner", "Review application code");
        await consultant.RecordAsync(project.Id, item.Id, target.Id, preparation, first, ct);
        await consultant.RecordAsync(project.Id, item.Id, target.Id, preparation, first, ct);
        await Should.ThrowAsync<ConflictException>(() => consultant.RecordAsync(project.Id, item.Id, target.Id, preparation,
            first with { Reason = "Changed" }, ct));
        var otherState = await consultant.ReadAsync(project.Id, item.Id, other.Id, preparation, ct);
        await consultant.RecordAsync(project.Id, item.Id, other.Id, preparation,
            first with { OperationId = Guid.NewGuid(), Fingerprint = otherState.Fingerprint, Action = ApplicationPreparationAction.Replace }, ct);
        (await consultant.ReadAsync(project.Id, item.Id, target.Id, preparation, ct)).Current!.PreparationAction
            .ShouldBe(ApplicationPreparationAction.RecreateRegistration);
        (await consultant.ReadAsync(project.Id, item.Id, other.Id, preparation, ct)).Current!.PreparationAction
            .ShouldBe(ApplicationPreparationAction.Replace);

        var verify = await consultant.ReadAsync(project.Id, item.Id, target.Id, verification, ct);
        var check = new ApplicationDecisionInput(Guid.NewGuid(), 0, verify.Fingerprint, null, ApplicationVerificationValue.ConfigurationVerified,
            "Synthetic check", "Synthetic proof", null, null, null);
        await Should.ThrowAsync<ArgumentException>(() => consultant.RecordAsync(project.Id, item.Id, target.Id, verification, check, ct));
        await consultant.RecordAsync(project.Id, item.Id, target.Id, verification,
            check with { OperationId = Guid.NewGuid(), Verification = ApplicationVerificationValue.RecreationReported }, ct);
        var readState = await reader.ReadAsync(project.Id, item.Id, target.Id, preparation, ct);
        await Should.ThrowAsync<AccessDeniedException>(() => reader.RecordAsync(project.Id, item.Id, target.Id, preparation,
            first with { OperationId = Guid.NewGuid(), ExpectedRevision = 1, Fingerprint = readState.Fingerprint }, ct));
        await Should.ThrowAsync<AccessDeniedException>(() => administrator.ReadAsync(project.Id, item.Id, target.Id, preparation, ct));
        await Should.ThrowAsync<ArgumentException>(() => consultant.ReadAsync(audit.Id, item.Id, target.Id, preparation, ct));

        var scope = app.CreateScopeService("consultant");
        var batch = new ScopeBatch(Guid.NewGuid(), ScopeValue.Include, "Synthetic wave", "Synthetic scope", ObjectIds: [item.Id]);
        var preview = await scope.PreviewAsync(project.Id, batch, ct);
        await scope.ApplyAsync(project.Id, batch, preview.Affected, ct);
        var register = app.CreateDecisionRegister("reader");
        var toReview = await register.PageAsync(project.Id, EnvironmentRole.Source, DecisionKind.ApplicationPreparation, true, new(), ct);
        toReview.Items.Count.ShouldBe(2);
        toReview.Items.Select(r => r.TargetEnvironmentId).ShouldContain(target.Id);
        toReview.Items.Select(r => r.TargetEnvironmentId).ShouldContain(other.Id);
        var changed = await consultant.ReadAsync(project.Id, item.Id, target.Id, preparation, ct);
        changed.NeedsReview.ShouldBeTrue();
        changed.Changes.ShouldContain(c => c.Field == "scope");
        await Should.ThrowAsync<ConflictException>(() => consultant.RecordAsync(project.Id, item.Id, target.Id, preparation,
            first with { OperationId = Guid.NewGuid(), ExpectedRevision = 1 }, ct));
        await consultant.RecordAsync(project.Id, item.Id, target.Id, preparation,
            first with { OperationId = Guid.NewGuid(), ExpectedRevision = 1, Fingerprint = changed.Fingerprint }, ct);
        (await consultant.ReadAsync(project.Id, item.Id, target.Id, preparation, ct)).NeedsReview.ShouldBeFalse();
        (await consultant.HistoryAsync(project.Id, item.Id, target.Id, preparation, new(), ct)).Items.Count.ShouldBe(2);
        (await consultant.HistoryAsync(project.Id, item.Id, other.Id, preparation, new(), ct)).Items.Count.ShouldBe(1);
        await using var verificationDb = app.CreateUnscopedContext();
        (await verificationDb.AuditEvents.CountAsync(a => a.Action == "ApplicationPreparation.Recorded", ct)).ShouldBe(3);

        var targetItem = new InventoryObject
        {
            WorkspaceId = workspace,
            EnvironmentId = target.Id,
            Type = "application",
            DisplayName = "Synthetic target application",
            Presence = InventoryPresence.Observed
        };
        await using (var db = app.CreateUnscopedContext())
        {
            db.AddRange(targetItem, new MappingDecision
            {
                WorkspaceId = workspace,
                ProjectId = project.Id,
                Kind = MappingKind.SourceTarget,
                AdEnvironmentId = source.Id,
                EntraEnvironmentId = target.Id,
                AdObjectId = item.Id,
                EntraObjectId = targetItem.Id,
                State = MappingState.Validated,
                Rule = AssociationRule.ConsultantQualified,
                ConsultantQualified = true,
                Fingerprint = new string('b', 64),
                EvidenceJson = "{}",
                Revision = 1
            });
            await db.SaveChangesAsync(ct);
        }
        var afterMapping = await consultant.ReadAsync(project.Id, item.Id, target.Id, preparation, ct);
        afterMapping.NeedsReview.ShouldBeTrue();
        await consultant.RecordAsync(project.Id, item.Id, target.Id, preparation,
            first with { OperationId = Guid.NewGuid(), ExpectedRevision = 2, Fingerprint = afterMapping.Fingerprint }, ct);
        var ready = await consultant.ReadAsync(project.Id, item.Id, target.Id, verification, ct);
        var verified = check with
        {
            OperationId = Guid.NewGuid(),
            ExpectedRevision = 1,
            Fingerprint = ready.Fingerprint,
            Verification = ApplicationVerificationValue.ConfigurationVerified
        };
        await Should.ThrowAsync<ArgumentException>(() => consultant.RecordAsync(project.Id, item.Id, target.Id, verification,
            verified with { EvidenceReference = "" }, ct));
        await consultant.RecordAsync(project.Id, item.Id, target.Id, verification, verified, ct);
        (await consultant.ReadAsync(project.Id, item.Id, target.Id, verification, ct)).Current!.VerificationValue
            .ShouldBe(ApplicationVerificationValue.ConfigurationVerified);
    }
}
