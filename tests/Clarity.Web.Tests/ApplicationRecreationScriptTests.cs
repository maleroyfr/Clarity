using System.Net;
using System.Text.Json;
using Clarity.Contracts;
using Clarity.Core;
using Clarity.Web.Security;
using Microsoft.EntityFrameworkCore;
using Shouldly;

namespace Clarity.Web.Tests;

public sealed class ApplicationRecreationScriptTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ScriptIsLimitedToAuthorizedObservedThirdPartyPrincipalsAndExistingTargets(bool sql)
    {
        if (sql && string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("CLARITY_TEST_SQL")))
        {
            Assert.Skip("SQL integration test skipped: set CLARITY_TEST_SQL to a disposable SQL Server (provided by CI).");
        }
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
        var planned = new ProjectEnvironment
        {
            WorkspaceId = workspace,
            ProjectId = project.Id,
            Kind = EnvironmentKind.M365Tenant,
            Role = EnvironmentRole.Target,
            TargetState = TargetState.Planned,
            ExternalId = ""
        };
        var publisher = Guid.NewGuid().ToString();
        var principal = new InventoryObject
        {
            WorkspaceId = workspace,
            EnvironmentId = source.Id,
            Type = "servicePrincipal",
            Presence = InventoryPresence.Observed
        };
        var scope = new CollectionScope("tenant", source.ExternalId);
        var run = new CollectionRun
        {
            WorkspaceId = workspace,
            ProjectId = project.Id,
            EnvironmentId = source.Id,
            ExternalRunId = Guid.NewGuid(),
            ProducerId = "clarity.graph.applicationsSso",
            ProducerVersion = "1.0.0",
            ScopeJson = DiscoveryScope.Serialize(scope),
            ScopeHash = DiscoveryScope.Hash(scope),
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
            ResultJson = "{}",
            Coverage = CoverageStatus.Complete
        };
        var observation = new ObjectObservation
        {
            WorkspaceId = workspace,
            ObjectId = principal.Id,
            SectionRunId = section.Id,
            AttributesJson = "{}"
        };
        await using (var db = app.CreateUnscopedContext())
        {
            db.AddRange(project, audit, source, target, planned, principal, run, section, observation, new ExternalKey
            {
                WorkspaceId = workspace,
                EnvironmentId = source.Id,
                ObjectId = principal.Id,
                Type = principal.Type,
                Namespace = "microsoft.graph",
                ExternalId = Guid.NewGuid().ToString()
            });
            db.CurrentValues.AddRange(Field("appId", Guid.NewGuid().ToString()), Field("appOwnerOrganizationId", publisher),
                Field("servicePrincipalType", "Application"));
            await db.SaveChangesAsync(ct);
        }
        using var consultant = await app.CreatePersonaClientAsync("consultant");
        using var reader = await app.CreatePersonaClientAsync("reader");
        using var administrator = await app.CreatePersonaClientAsync("platform-admin");
        var url = Url(project.Id, principal.Id, target.Id);
        var response = await consultant.GetAsync(url, ct);
        response.StatusCode.ShouldBe(HttpStatusCode.OK);
        response.Headers.CacheControl!.NoStore.ShouldBeTrue();
        var script = await response.Content.ReadAsStringAsync(ct);
        script.ShouldContain("az ad sp create --id");
        script.ShouldContain("ShouldProcess");
        script.ShouldNotContain("permission admin-consent");
        script.ShouldNotContain("credential reset");
        (await reader.GetAsync(url, ct)).StatusCode.ShouldBe(HttpStatusCode.Forbidden);
        (await administrator.GetAsync(url, ct)).StatusCode.ShouldBe(HttpStatusCode.Forbidden);
        (await consultant.GetAsync(Url(project.Id, principal.Id, source.Id), ct)).StatusCode.ShouldBe(HttpStatusCode.Forbidden);
        (await consultant.GetAsync(Url(project.Id, principal.Id, planned.Id), ct)).StatusCode.ShouldBe(HttpStatusCode.BadRequest);
        (await consultant.GetAsync(Url(audit.Id, principal.Id, target.Id), ct)).StatusCode.ShouldBe(HttpStatusCode.BadRequest);

        await using (var db = app.CreateUnscopedContext())
        {
            var owner = await db.CurrentValues.SingleAsync(v => v.ObjectId == principal.Id && v.Field == "appOwnerOrganizationId", ct);
            db.Entry(owner).Property(v => v.ValueJson).CurrentValue = JsonSerializer.Serialize(source.ExternalId);
            await db.SaveChangesAsync(ct);
        }
        (await consultant.GetAsync(url, ct)).StatusCode.ShouldBe(HttpStatusCode.BadRequest);
        await using (var db = app.CreateUnscopedContext())
        {
            var owner = await db.CurrentValues.SingleAsync(v => v.ObjectId == principal.Id && v.Field == "appOwnerOrganizationId", ct);
            db.Entry(owner).Property(v => v.ValueJson).CurrentValue = JsonSerializer.Serialize(publisher);
            db.Entry(owner).Property(v => v.Conflicting).CurrentValue = true;
            await db.SaveChangesAsync(ct);
        }
        (await consultant.GetAsync(url, ct)).StatusCode.ShouldBe(HttpStatusCode.BadRequest);
        await using var verification = app.CreateUnscopedContext();
        (await verification.AuditEvents.CountAsync(a => a.Action == "ApplicationRecreationScript.Downloaded", ct)).ShouldBe(1);

        CurrentValue Field(string name, string value) => new()
        {
            WorkspaceId = workspace,
            ObjectId = principal.Id,
            ObservationId = observation.Id,
            Field = name,
            ValueJson = JsonSerializer.Serialize(value)
        };
        static string Url(Guid projectId, Guid objectId, Guid targetId) =>
            $"/api/projects/{projectId}/discovery/applications/{objectId}/recreation-script?targetEnvironmentId={targetId}";
    }
}
