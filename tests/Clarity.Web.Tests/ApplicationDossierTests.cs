using System.Net;
using System.Text.Json;
using Clarity.Contracts;
using Clarity.Core;
using Clarity.Web.Security;
using Microsoft.EntityFrameworkCore;
using Shouldly;

namespace Clarity.Web.Tests;

public sealed class ApplicationDossierTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DownloadIsAuthorizedAuditedAndRestrictedToMigrationSourceAndDeclaredTarget(bool sql)
    {
        if (sql && string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("CLARITY_TEST_SQL")))
        {
            Assert.Skip("SQL integration test skipped: set CLARITY_TEST_SQL to a disposable SQL Server (provided by CI).");
        }
        await using var app = new FoundationApplication(sql: sql);
        await app.SeedAsync();
        var workspace = DevelopmentAuthenticationHandler.AlphaWorkspace;
        var fixtures = new List<(Project Project, ProjectEnvironment Source, ProjectEnvironment Target, InventoryObject Item)>();
        await using (var db = app.CreateUnscopedContext())
        {
            foreach (var scenario in new[] { ProjectScenario.TenantToTenant, ProjectScenario.CarveOut, ProjectScenario.CarveIn, ProjectScenario.AuditOnly })
            {
                var project = new Project { WorkspaceId = workspace, Name = $"Synthetic {scenario}", Scenario = scenario };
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
                    TargetState = TargetState.Planned,
                    ExternalId = ""
                };
                var item = new InventoryObject
                {
                    WorkspaceId = workspace,
                    EnvironmentId = source.Id,
                    Type = "application",
                    DisplayName = "Synthetic registration",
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
                    ResultJson = JsonSerializer.Serialize(new SectionResult("applicationsSso.applications", "applicationsSso.applications",
                        CoverageStatus.Complete, collectionScope, ["signInAudience"], [], 1, 0, [], []), ContractJson.Options),
                    Coverage = CoverageStatus.Complete
                };
                var observation = new ObjectObservation
                {
                    WorkspaceId = workspace,
                    ObjectId = item.Id,
                    SectionRunId = section.Id,
                    AttributesJson = "{}"
                };
                db.AddRange(project, source, target, item, run, section, observation, new ExternalKey
                {
                    WorkspaceId = workspace,
                    EnvironmentId = source.Id,
                    ObjectId = item.Id,
                    Type = item.Type,
                    Namespace = "microsoft.graph",
                    ExternalId = Guid.NewGuid().ToString()
                }, new CurrentValue
                {
                    WorkspaceId = workspace,
                    ObjectId = item.Id,
                    ObservationId = observation.Id,
                    Field = "signInAudience",
                    ValueJson = "\"AzureADMyOrg\""
                }, new CurrentValue
                {
                    WorkspaceId = workspace,
                    ObjectId = item.Id,
                    ObservationId = observation.Id,
                    Field = "webRedirectUriHashes",
                    ValueJson = "[\"synthetic-hash\"]"
                }, new CurrentValue
                {
                    WorkspaceId = workspace,
                    ObjectId = item.Id,
                    ObservationId = observation.Id,
                    Field = "unrelatedPrivateField",
                    ValueJson = "\"must-not-appear\""
                }, new Assessment
                {
                    WorkspaceId = workspace,
                    ProjectId = project.Id,
                    EnvironmentId = source.Id,
                    ObjectId = item.Id,
                    Kind = AssessmentKind.SsoDependency,
                    Revision = 1,
                    Reason = "Synthetic dependency",
                    MetadataFingerprint = new string('b', 64),
                    AuthorTenantId = DevelopmentAuthenticationHandler.SyntheticTenant,
                    AuthorObjectId = DevelopmentAuthenticationHandler.Personas["consultant"]
                });
                fixtures.Add((project, source, target, item));
            }
            await db.SaveChangesAsync(TestContext.Current.CancellationToken);
        }

        using var consultant = await app.CreatePersonaClientAsync("consultant");
        using var reader = await app.CreatePersonaClientAsync("reader");
        using var administrator = await app.CreatePersonaClientAsync("platform-admin");
        foreach (var (project, source, target, item) in fixtures)
        {
            var url = $"/api/projects/{project.Id}/discovery/applications/{item.Id}/dossier?targetEnvironmentId={target.Id}";
            var response = await consultant.GetAsync(url, TestContext.Current.CancellationToken);
            if (project.Scenario == ProjectScenario.AuditOnly)
            {
                response.StatusCode.ShouldBe(HttpStatusCode.BadRequest);
                continue;
            }
            response.StatusCode.ShouldBe(HttpStatusCode.OK);
            response.Headers.CacheControl!.NoStore.ShouldBeTrue();
            var content = await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);
            content.ShouldContain("Synthetic registration");
            content.ShouldContain("AzureADMyOrg");
            content.ShouldContain("Aucun script");
            content.ShouldContain("Identifiant technique");
            content.ShouldContain("À revoir");
            content.ShouldContain("Empreintes SHA-256 des URI de redirection Web");
            content.ShouldNotContain("webRedirectUriHashes");
            content.ShouldNotContain("must-not-appear");
            (await reader.GetAsync(url, TestContext.Current.CancellationToken)).StatusCode.ShouldBe(HttpStatusCode.Forbidden);
            (await administrator.GetAsync(url, TestContext.Current.CancellationToken)).StatusCode.ShouldBe(HttpStatusCode.Forbidden);
            var wrongSide = $"/api/projects/{project.Id}/discovery/applications/{item.Id}/dossier?targetEnvironmentId={source.Id}";
            (await consultant.GetAsync(wrongSide, TestContext.Current.CancellationToken)).StatusCode.ShouldBe(HttpStatusCode.Forbidden);
        }
        var foreign = fixtures[1];
        var crossProject = $"/api/projects/{fixtures[0].Project.Id}/discovery/applications/{foreign.Item.Id}/dossier?targetEnvironmentId={foreign.Target.Id}";
        (await consultant.GetAsync(crossProject, TestContext.Current.CancellationToken)).StatusCode.ShouldBe(HttpStatusCode.Forbidden);
        await using (var db = app.CreateUnscopedContext())
        {
            var archived = await db.Projects.SingleAsync(p => p.Id == fixtures[0].Project.Id, TestContext.Current.CancellationToken);
            archived.Archive();
            await db.SaveChangesAsync(TestContext.Current.CancellationToken);
        }
        var archivedFixture = fixtures[0];
        var html = WebUtility.HtmlDecode(await consultant.GetStringAsync(
            $"/projects/{archivedFixture.Project.Id}/inventory?object={archivedFixture.Item.Id}", TestContext.Current.CancellationToken));
        html.ShouldNotContain("Dossier de préparation applicative");
        var archivedUrl = $"/api/projects/{archivedFixture.Project.Id}/discovery/applications/{archivedFixture.Item.Id}/dossier?targetEnvironmentId={archivedFixture.Target.Id}";
        (await consultant.GetAsync(archivedUrl, TestContext.Current.CancellationToken)).StatusCode.ShouldBe(HttpStatusCode.Forbidden);
        await using var verification = app.CreateUnscopedContext();
        (await verification.AuditEvents.CountAsync(a => a.Action == "ApplicationDossier.Downloaded", TestContext.Current.CancellationToken))
            .ShouldBe(3);
    }
}
