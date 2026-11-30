using System.Net;
using Clarity.Core;
using Clarity.Web.Security;
using Shouldly;

namespace Clarity.Web.Tests;

public sealed class SsoBacklogTests
{
    [Fact]
    public Task BacklogSeparatesUnqualifiedWorkFromRecordedDecisions() => VerifyBacklogAsync(false);

    [Fact]
    public async Task BacklogQueryWorksWithSqlRowIsolation()
    {
        if (string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("CLARITY_TEST_SQL")))
        {
            Assert.Skip("SQL integration test skipped: set CLARITY_TEST_SQL to a disposable SQL Server (provided by CI).");
        }
        await VerifyBacklogAsync(true);
    }

    [Fact]
    public async Task BacklogQueryTranslatesToSql()
    {
        if (string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("CLARITY_TEST_SQL")))
        {
            Assert.Skip("SQL integration test skipped: set CLARITY_TEST_SQL to a disposable SQL Server (provided by CI).");
        }
        await VerifyBacklogAsync(true, useAdministrator: true);
    }

    private static async Task VerifyBacklogAsync(bool sql, bool useAdministrator = false)
    {
        await using var app = new FoundationApplication(sql: sql);
        var (alpha, beta) = await app.SeedAsync();
        var workspace = DevelopmentAuthenticationHandler.AlphaWorkspace;
        var source = new ProjectEnvironment { WorkspaceId = workspace, ProjectId = alpha, Kind = EnvironmentKind.M365Tenant, ExternalId = "synthetic-source" };
        var target = new ProjectEnvironment { WorkspaceId = workspace, ProjectId = alpha, Kind = EnvironmentKind.M365Tenant, Role = EnvironmentRole.Target, ExternalId = "synthetic-target" };
        var foreign = new ProjectEnvironment { WorkspaceId = DevelopmentAuthenticationHandler.BetaWorkspace, ProjectId = beta, Kind = EnvironmentKind.M365Tenant, ExternalId = "synthetic-foreign" };
        InventoryObject Item(ProjectEnvironment environment, string type, string name, InventoryPresence presence = InventoryPresence.Observed) =>
            new() { WorkspaceId = environment.WorkspaceId, EnvironmentId = environment.Id, Type = type, DisplayName = name, Presence = presence };
        var registration = Item(source, "application", "Linked registration");
        var principal = Item(source, "servicePrincipal", "Linked principal");
        var decidedRegistration = Item(source, "application", "Decided registration");
        var decidedPrincipal = Item(source, "servicePrincipal", "Principal of decided registration");
        var independent = Item(source, "application", "Independent registration", InventoryPresence.AbsentFromScope);
        var thirdParty = Item(source, "servicePrincipal", "Third-party principal");
        var deleted = Item(source, "application", "Deleted registration", InventoryPresence.Deleted);
        var registrationWithDeletedPrincipal = Item(source, "application", "Registration with deleted principal");
        var deletedPrincipal = Item(source, "servicePrincipal", "Deleted principal", InventoryPresence.Deleted);
        var decided = Item(source, "servicePrincipal", "Decided principal");
        var unqualifiedRegistration = Item(source, "application", "Registration of decided principal");
        var assessedLinkedPrincipal = Item(source, "servicePrincipal", "Assessed linked principal");
        var targetApp = Item(target, "application", "Target registration");
        var foreignApp = Item(foreign, "application", "Foreign registration");
        InventoryRelationship Link(InventoryObject from, InventoryObject to) => new()
        {
            WorkspaceId = workspace,
            EnvironmentId = source.Id,
            FromObjectId = from.Id,
            ToObjectId = to.Id,
            FromJson = "{}",
            ToJson = "{}",
            RelationType = "servicePrincipalForApplication",
            IsCurrent = true
        };
        Assessment Assess(InventoryObject item) => new()
        {
            WorkspaceId = workspace,
            ProjectId = alpha,
            EnvironmentId = source.Id,
            ObjectId = item.Id,
            Kind = AssessmentKind.SsoDependency,
            Reason = "Synthetic qualification",
            MetadataFingerprint = new string('a', 64)
        };
        await using (var db = app.CreateUnscopedContext())
        {
            db.AddRange(source, target, foreign, registration, principal, decidedRegistration, decidedPrincipal, independent,
                thirdParty, deleted, registrationWithDeletedPrincipal, deletedPrincipal, decided, unqualifiedRegistration, assessedLinkedPrincipal, targetApp, foreignApp,
                Link(principal, registration), Link(decidedPrincipal, decidedRegistration), Link(assessedLinkedPrincipal, unqualifiedRegistration),
                Link(deletedPrincipal, registrationWithDeletedPrincipal),
                Assess(decidedRegistration), Assess(decided), Assess(assessedLinkedPrincipal));
            await db.SaveChangesAsync(TestContext.Current.CancellationToken);
        }

        var register = app.CreateDecisionRegister("reader", useAdministrator);
        var token = TestContext.Current.CancellationToken;
        var result = await register.SsoBacklogAsync(alpha, EnvironmentRole.Source, new PageRequest(), token);
        result.TotalCount.ShouldBe(6);
        result.Items.Select(x => x.Label).ShouldBe(["Independent registration", "Linked principal", "Third-party principal",
            "Principal of decided registration", "Registration of decided principal", "Registration with deleted principal"], ignoreOrder: true);
        var linked = result.Items.Single(x => x.ObjectId == principal.Id);
        linked.LinkedObjectId.ShouldBe(registration.Id);
        linked.LinkedObjectLabel.ShouldBe("Linked registration");
        result.Items.Single(x => x.ObjectId == unqualifiedRegistration.Id).LinkedObjectId.ShouldBe(assessedLinkedPrincipal.Id);
        result.Items.Single(x => x.ObjectId == independent.Id).Presence.ShouldBe(InventoryPresence.AbsentFromScope);
        (await register.SsoBacklogCountAsync(alpha, EnvironmentRole.Source, token)).ShouldBe(6);
        var page = await register.SsoBacklogAsync(alpha, EnvironmentRole.Source, new PageRequest(1, 1), token);
        page.TotalCount.ShouldBe(6);
        page.Items.Count.ShouldBe(1);
        var targetResult = await register.SsoBacklogAsync(alpha, EnvironmentRole.Target, new PageRequest(), token);
        targetResult.Items.Select(x => x.ObjectId).ShouldBe([targetApp.Id]);
        await Should.ThrowAsync<AccessDeniedException>(() => register.SsoBacklogCountAsync(beta, EnvironmentRole.Source, token));

        if (!useAdministrator)
        {
            using var reader = await app.CreatePersonaClientAsync("reader");
            var html = WebUtility.HtmlDecode(await reader.GetStringAsync($"/projects/{alpha}/scope?view=review", token));
            html.ShouldContain("Applications à qualifier : 6");
            html.ShouldNotContain("Foreign registration");
        }
        await using (var db = app.CreateUnscopedContext())
        {
            db.Add(Assess(principal));
            await db.SaveChangesAsync(token);
        }
        var afterQualification = await register.SsoBacklogAsync(alpha, EnvironmentRole.Source, new PageRequest(), token);
        afterQualification.TotalCount.ShouldBe(6);
        afterQualification.Items.ShouldNotContain(x => x.ObjectId == principal.Id);
        afterQualification.Items.ShouldContain(x => x.ObjectId == registration.Id);
    }
}
