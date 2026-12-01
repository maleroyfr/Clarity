using System.Net;
using System.Text.Json;
using Clarity.Core;
using Clarity.Web.Security;
using Shouldly;

namespace Clarity.Web.Tests;

public sealed class SsoQualificationTests
{
    [Fact]
    public async Task CorrespondenceIsAvailableOnlyForConsultantsInMigrationProjectsWithAnExistingTarget()
    {
        await using var app = new FoundationApplication();
        await app.SeedAsync();
        var workspace = DevelopmentAuthenticationHandler.AlphaWorkspace;
        var projects = new List<(Guid Project, Guid Item, Guid Source, ProjectScenario Scenario)>();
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
                    TargetState = TargetState.Existing,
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
                db.AddRange(project, source, target, item, new ExternalKey
                {
                    WorkspaceId = workspace,
                    EnvironmentId = source.Id,
                    ObjectId = item.Id,
                    Type = item.Type,
                    Namespace = "microsoft.graph",
                    ExternalId = Guid.NewGuid().ToString()
                });
                projects.Add((project.Id, item.Id, source.Id, scenario));
            }
            await db.SaveChangesAsync(TestContext.Current.CancellationToken);
        }
        using var consultant = await app.CreatePersonaClientAsync("consultant");
        using var reader = await app.CreatePersonaClientAsync("reader");
        foreach (var (project, item, source, scenario) in projects)
        {
            (await app.CreateApplicationPrioritization("reader").PageAsync(project, source, null, new(), TestContext.Current.CancellationToken))
                .Items.ShouldHaveSingleItem();
            var url = $"/projects/{project}/inventory?object={item}";
            var html = WebUtility.HtmlDecode(await consultant.GetStringAsync(url, TestContext.Current.CancellationToken));
            html.ShouldContain("Priorité applicative");
            html.ShouldContain("name=\"application-owner\"");
            html.ShouldContain("name=\"application-priority-reason\"");
            if (scenario == ProjectScenario.AuditOnly)
            {
                html.ShouldNotContain("Correspondance cible");
                html.ShouldNotContain("Dossier de préparation applicative");
            }
            else
            {
                html.ShouldContain("Correspondance cible");
                html.ShouldContain("Dossier de préparation applicative");
            }
            var readOnly = WebUtility.HtmlDecode(await reader.GetStringAsync(url, TestContext.Current.CancellationToken));
            readOnly.ShouldContain("Priorité applicative");
            readOnly.ShouldNotContain("name=\"application-owner\"");
            readOnly.ShouldNotContain("Correspondance cible");
            readOnly.ShouldNotContain("Dossier de préparation applicative");
            var applications = WebUtility.HtmlDecode(await reader.GetStringAsync(
                $"/projects/{project}/inventory?side=Source&view=Applications", TestContext.Current.CancellationToken));
            applications.ShouldContain("Priorisation des applications");
            applications.ShouldContain("Synthetic application");
            applications.ShouldContain("Aucun import de connexions confirmé");
        }
    }

    [Fact]
    public async Task SsoObjectSheetShowsFrenchManualProvenanceAndOnlyConsultantsCanEdit()
    {
        await using var app = new FoundationApplication();
        var (alpha, beta) = await app.SeedAsync();
        var workspace = DevelopmentAuthenticationHandler.AlphaWorkspace;
        var environment = new ProjectEnvironment
        {
            WorkspaceId = workspace,
            ProjectId = alpha,
            Kind = EnvironmentKind.M365Tenant,
            ExternalId = "10000000-0000-0000-0000-000000000001"
        };
        var item = new InventoryObject
        {
            WorkspaceId = workspace,
            EnvironmentId = environment.Id,
            Type = "servicePrincipal",
            DisplayName = "Synthetic SSO portal"
        };
        var author = DevelopmentAuthenticationHandler.Personas["consultant"];
        var observationId = Guid.NewGuid();
        await using (var db = app.CreateUnscopedContext())
        {
            db.AddRange(environment, item,
                new ExternalKey
                {
                    WorkspaceId = workspace,
                    EnvironmentId = environment.Id,
                    ObjectId = item.Id,
                    Type = item.Type,
                    Namespace = "microsoft.graph",
                    ExternalId = "20000000-0000-0000-0000-000000000002"
                },
                new CurrentValue
                {
                    WorkspaceId = workspace,
                    ObjectId = item.Id,
                    ObservationId = observationId,
                    Field = "appRoleDefinitions",
                    ValueJson = JsonSerializer.Serialize(new[] { "[\"30000000-0000-0000-0000-000000000003\",\"Synthetic.Read\",true,[\"User\"]]" })
                },
                new CurrentValue
                {
                    WorkspaceId = workspace,
                    ObjectId = item.Id,
                    ObservationId = observationId,
                    Field = "requestedPermissions",
                    ValueJson = JsonSerializer.Serialize(new[] { "[\"40000000-0000-0000-0000-000000000004\",\"Scope\",\"50000000-0000-0000-0000-000000000005\"]" })
                },
                new Assessment
                {
                    WorkspaceId = workspace,
                    ProjectId = alpha,
                    EnvironmentId = environment.Id,
                    ObjectId = item.Id,
                    Revision = 1,
                    Value = SsoDependencyValue.Required,
                    Protocol = SsoProtocol.Saml,
                    Reason = "Synthetic federation dependency",
                    EvidenceReference = "Synthetic workshop SSO-1",
                    MetadataFingerprint = new string('a', 64),
                    AuthorTenantId = DevelopmentAuthenticationHandler.SyntheticTenant,
                    AuthorObjectId = author
                });
            await db.SaveChangesAsync(TestContext.Current.CancellationToken);
        }
        using var consultant = await app.CreatePersonaClientAsync("consultant");
        var html = WebUtility.HtmlDecode(await consultant.GetStringAsync($"/projects/{alpha}/inventory?object={item.Id}", TestContext.Current.CancellationToken));
        html.ShouldContain("Qualification des dépendances SSO");
        html.ShouldContain("Type d’identité : À déterminer");
        html.ShouldContain("Rôles d’application déclarés");
        html.ShouldContain("Synthetic.Read");
        html.ShouldContain("Autorisations demandées (non accordées)");
        html.ShouldContain("Déléguée");
        html.ShouldContain("distinct des observations Microsoft Graph");
        html.ShouldContain("Il ne prouve ni un SSO opérationnel ni un accès effectif");
        html.ShouldContain("Justification (1 à 1 000 caractères)");
        html.ShouldContain("OAuth 2.0 : identité applicative");
        html.ShouldContain("Identité managée");
        html.ShouldContain("Synthetic federation dependency");
        html.ShouldContain(author.ToString());
        html.ShouldContain(environment.ExternalId);
        html.ShouldContain("Historique des qualifications du consultant");
        using var reader = await app.CreatePersonaClientAsync("reader");
        var readOnly = WebUtility.HtmlDecode(await reader.GetStringAsync($"/projects/{alpha}/inventory?object={item.Id}", TestContext.Current.CancellationToken));
        readOnly.ShouldContain("Synthetic federation dependency");
        readOnly.ShouldNotContain("Justification (1 à 1 000 caractères)");
        readOnly.ShouldNotContain("Recharger la qualification");
        var foreign = await consultant.GetStringAsync($"/projects/{beta}/inventory?object={item.Id}", TestContext.Current.CancellationToken);
        foreign.ShouldNotContain("Synthetic federation dependency");
        using var admin = await app.CreatePersonaClientAsync("platform-admin");
        var administrative = await admin.GetStringAsync($"/projects/{alpha}/inventory?object={item.Id}", TestContext.Current.CancellationToken);
        administrative.ShouldNotContain("Synthetic federation dependency");
    }
}
