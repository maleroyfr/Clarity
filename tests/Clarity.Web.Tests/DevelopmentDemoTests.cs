using System.Net;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Text.Json;
using Clarity.Contracts;
using Clarity.Core;
using Clarity.Infrastructure;
using Clarity.Web.Security;
using Clarity.Web.Services;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;

namespace Clarity.Web.Tests;

public class DevelopmentDemoTests
{
    [Fact]
    public void Synthetic_plans_have_valid_scoped_hierarchies_and_realistic_states_without_a_migration_in_audit_only()
    {
        var anchor = new DateOnly(2026, 12, 1);
        for (var client = 0; client < DevelopmentDemoData.Clients.Count; client++)
        {
            var (items, edges) = DevelopmentDemoData.Plan(client, anchor);
            foreach (var item in items)
            {
                ModelRules.Validate(item);
                item.WorkspaceId.ShouldBe(DevelopmentDemoData.Id($"workspace:{client}"));
                item.ProjectId.ShouldBe(DevelopmentDemoData.Id($"project:{client}"));
                if (item.ParentId is { } parent) { PlanningRules.CanParent(items.Single(i => i.Id == parent)).ShouldBeTrue(); }
            }
            foreach (var edge in edges)
            {
                ModelRules.Validate(edge);
                edge.WorkspaceId.ShouldBe(items[0].WorkspaceId);
                edge.ProjectId.ShouldBe(items[0].ProjectId);
                items.ShouldContain(i => i.Id == edge.PredecessorId);
                items.ShouldContain(i => i.Id == edge.SuccessorId);
                PlanningRules.CreatesCycle(edges.Where(e => e.Id != edge.Id).Select(e => (e.PredecessorId, e.SuccessorId)),
                    edge.PredecessorId, edge.SuccessorId).ShouldBeFalse();
            }
            items.Select(i => i.Status).Distinct().Order().ShouldBe(Enum.GetValues<PlanStatus>().Order());
            items.ShouldContain(i => i.Kind == PlanItemKind.Task && i.StartDate == null);
            PlanningRules.EarlyStarts(items, edges).Count.ShouldBe(1);
            if (DevelopmentDemoData.Scenario(client) == ProjectScenario.AuditOnly)
            {
                items.ShouldNotContain(i => i.Kind == PlanItemKind.Wave);
            }
            else { items.ShouldContain(i => i.WaveLabel == "Vague pilote"); }
            var repeated = DevelopmentDemoData.Plan(client, anchor);
            repeated.Items.Select(PlanningRules.Input).ShouldBe(items.Select(PlanningRules.Input));
        }
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task Sql_demo_seeds_new_projects_or_backfills_empty_and_partial_plans_without_overwriting_user_work(bool backfill, bool unmarkedUserPlan)
    {
        if (string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("CLARITY_TEST_SQL")))
        { Assert.Skip("SQL integration test skipped: set CLARITY_TEST_SQL to a disposable SQL Server (provided by CI)."); }
        await using var app = new FoundationApplication("Development", sql: true, integratedSql: true);
        await app.InitializeSqlAsync();
        using var configured = app.WithWebHostBuilder(builder => builder
            .UseSetting("DevelopmentDemo:Enabled", "true")
            .UseSetting("ConnectionStrings:Clarity", "Server=.;Database=ClarityDev;Integrated Security=True")
            .UseSetting("Logging:LogLevel:Default", "Warning"));
        using var client = configured.CreateClient(new() { BaseAddress = new Uri("https://localhost") });
        client.DefaultRequestHeaders.Add("X-Clarity-Persona", "platform-admin");
        var ct = TestContext.Current.CancellationToken;
        var antiforgery = await client.GetFromJsonAsync<JsonElement>("/api/antiforgery", ct);
        client.DefaultRequestHeaders.Add("X-CSRF-TOKEN", antiforgery.GetProperty("token").GetString());
        async Task<DevelopmentDemoSummary> Seed()
        {
            await using var scope = configured.Services.CreateAsyncScope();
            var context = scope.ServiceProvider.GetRequiredService<IHttpContextAccessor>();
            context.HttpContext = new DefaultHttpContext
            {
                User = new ClaimsPrincipal(new ClaimsIdentity(
                [
                    new Claim("tid", DevelopmentAuthenticationHandler.SyntheticTenant.ToString()),
                    new Claim("oid", DevelopmentAuthenticationHandler.Personas["platform-admin"].ToString()),
                    new Claim(ClaimTypes.Name, "platform-admin")
                ], DevelopmentAuthenticationHandler.SchemeName))
            };
            try { return await scope.ServiceProvider.GetRequiredService<DevelopmentDemoService>().SeedAsync(ct); }
            finally { context.HttpContext = null; }
        }
        var projects = Enumerable.Range(0, 4).Select(i => DevelopmentDemoData.Id($"project:{i}")).ToArray();
        var workspaces = Enumerable.Range(0, 4).Select(i => DevelopmentDemoData.Id($"workspace:{i}")).ToArray();
        if (backfill)
        {
            await using var db = app.CreateScopedContext(workspaces);
            // Fixtures represent completed old inventory demos: empty (0), interrupted planning seed (1),
            // edited partial seed or unmarked user plan (2), and completed planning deliberately cleared by the user (3).
            for (var i = 0; i < 4; i++)
            {
                db.Workspaces.Add(new() { Id = workspaces[i], Name = "Synthetic demo" });
                db.Projects.Add(new() { Id = projects[i], WorkspaceId = workspaces[i], Name = "Synthetic dossier", Scenario = DevelopmentDemoData.Scenario(i) });
                foreach (var (persona, role) in new[] { ("platform-admin", WorkspaceRole.WorkspaceManager), ("reader", WorkspaceRole.Reader) })
                {
                    db.Members.Add(new()
                    {
                        WorkspaceId = workspaces[i],
                        TenantId = DevelopmentAuthenticationHandler.SyntheticTenant,
                        ObjectId = DevelopmentAuthenticationHandler.Personas[persona],
                        Role = role
                    });
                }
                void Audit(string action) => db.AuditEvents.Add(new()
                {
                    WorkspaceId = workspaces[i],
                    ResourceId = projects[i],
                    Action = action,
                    CorrelationId = Guid.NewGuid().ToString("N"),
                    ActorTenantId = DevelopmentAuthenticationHandler.SyntheticTenant,
                    ActorObjectId = DevelopmentAuthenticationHandler.Personas["platform-admin"]
                });
                Audit("DevelopmentDemoCompleted");
                if (i is 1 or 2)
                {
                    if (i == 1 || !unmarkedUserPlan) { Audit("DevelopmentDemoPlanningStarted"); }
                    var item = DevelopmentDemoData.Plan(i, DateOnly.FromDateTime(DateTime.UtcNow)).Items[0];
                    if (i == 2) { item.Name = "Edited synthetic phase"; item.Revision++; item.OperationId = Guid.NewGuid(); }
                    db.PlanItems.Add(item);
                }
                if (i == 3) { Audit("DevelopmentDemoPlanningCompleted"); }
            }
            await db.SaveChangesAsync(ct);
        }
        var result = await Seed();
        result.PlansSeeded.ShouldBe(backfill ? 2 : 4);
        result.PlansPreserved.ShouldBe(backfill ? 2 : 0);
        await using (var db = app.CreateScopedContext(workspaces))
        {
            (await db.PlanItems.IgnoreQueryFilters().CountAsync(i => i.ProjectId == projects[0], ct)).ShouldBeGreaterThan(10);
            (await db.PlanItems.IgnoreQueryFilters().CountAsync(i => i.ProjectId == projects[1], ct)).ShouldBeGreaterThan(10);
            if (backfill)
            {
                var edited = await db.PlanItems.IgnoreQueryFilters().SingleAsync(i => i.ProjectId == projects[2], ct);
                edited.Name.ShouldBe("Edited synthetic phase");
                (await db.PlanItems.IgnoreQueryFilters().AnyAsync(i => i.ProjectId == projects[3], ct)).ShouldBeFalse();
            }
        }
        (await Seed()).PlansSeeded.ShouldBe(0);
        using var reader = configured.CreateClient(new() { BaseAddress = new Uri("https://localhost") });
        reader.DefaultRequestHeaders.Add("X-Clarity-Persona", "reader");
        var page = await reader.GetStringAsync($"/projects/{projects[0]}/planning", ct);
        page.ShouldContain("Vague pilote");
        page.ShouldNotContain("data-plan-edit=");
        page.ShouldContain("Consulter");
    }

    [Fact]
    public async Task Seed_endpoint_requires_antiforgery_and_platform_administration()
    {
        await using var app = new FoundationApplication("Development");
        using var configured = app.WithWebHostBuilder(builder => builder
            .UseSetting("DevelopmentDemo:Enabled", "true")
            .UseSetting("ConnectionStrings:Clarity", "Server=.;Database=ClarityDev;Integrated Security=True"));
        using var client = configured.CreateClient(new() { BaseAddress = new Uri("https://localhost") });
        client.DefaultRequestHeaders.Add("X-Clarity-Persona", "manager");
        var token = TestContext.Current.CancellationToken;
        (await client.PostAsync("/development/demo", null, token)).StatusCode.ShouldBe(HttpStatusCode.BadRequest);
        var antiforgery = await client.GetFromJsonAsync<JsonElement>("/api/antiforgery", token);
        client.DefaultRequestHeaders.Add("X-CSRF-TOKEN", antiforgery.GetProperty("token").GetString());
        (await client.PostAsync("/development/demo", null, token)).StatusCode.ShouldBe(HttpStatusCode.Forbidden);
    }

    [Theory]
    [InlineData("Production", "true")]
    [InlineData("Testing", "true")]
    [InlineData("Development", "false")]
    public void Seed_endpoint_is_not_registered_outside_explicit_development_opt_in(string environment, string enabled)
    {
        using var app = new FoundationApplication(environment);
        using var configured = app.WithWebHostBuilder(builder => builder.UseSetting("DevelopmentDemo:Enabled", enabled));
        configured.Services.GetService<DevelopmentDemoService>().ShouldBeNull();
        configured.Services.GetRequiredService<EndpointDataSource>().Endpoints.OfType<RouteEndpoint>()
            .ShouldNotContain(endpoint => endpoint.RoutePattern.RawText == "/development/demo");
    }

    [Theory]
    [InlineData("Development", true, "Server=.;Database=ClarityDev;Integrated Security=True", true)]
    [InlineData("Production", true, "Server=.;Database=ClarityDev;Integrated Security=True", false)]
    [InlineData("Testing", true, "Server=.;Database=ClarityDev;Integrated Security=True", false)]
    [InlineData("Development", false, "Server=.;Database=ClarityDev;Integrated Security=True", false)]
    [InlineData("Development", true, "Server=remote.example;Database=ClarityDev;Integrated Security=True", false)]
    [InlineData("Development", true, "Server=.;Database=Customer;Integrated Security=True", false)]
    [InlineData("Development", true, "Server=.;Database=ClarityDev;User ID=demo", false)]
    [InlineData("Development", true, null, false)]
    public void Seed_requires_explicit_local_development_target(string environment, bool enabled, string? connection, bool allowed)
    {
        DevelopmentDemoService.IsLocalTarget(environment, enabled, connection).ShouldBe(allowed);
    }

    [Fact]
    public void Packages_validate_and_reuse_people_across_source_target_and_AD_M365_without_exceeding_global_limit()
    {
        var catalog = DiscoveryCatalog.Load();
        using var services = new ServiceCollection().AddLogging().AddLocalization().BuildServiceProvider();
        var text = services.GetRequiredService<Microsoft.Extensions.Localization.IStringLocalizer<UiStrings>>();
        var keys = new List<string>();
        var statuses = new HashSet<CoverageStatus>();
        DevelopmentDemoData.Clients.Select((_, i) => DevelopmentDemoData.Scenario(i))
            .ShouldBe(Enum.GetValues<ProjectScenario>());
        for (var client = 0; client < DevelopmentDemoData.Clients.Count; client++)
        {
            foreach (var kind in new[] { EnvironmentKind.AdForest, EnvironmentKind.M365Tenant })
            {
                foreach (var role in new[] { EnvironmentRole.Source, EnvironmentRole.Target })
                {
                    var environment = new ProjectEnvironment
                    {
                        Id = DevelopmentDemoData.Id($"{client}:{kind}:{role}"),
                        WorkspaceId = Guid.NewGuid(),
                        ProjectId = Guid.NewGuid(),
                        Kind = kind,
                        Role = role,
                        ExternalId = DevelopmentDemoData.Id($"tenant:{client}:{role}").ToString()
                    };
                    var packages = DevelopmentDemoData.Packages(client, environment, catalog);
                    var repeated = DevelopmentDemoData.Packages(client, environment, catalog);
                    packages.Select(p => p.Manifest.RunId).ShouldBe(repeated.Select(p => p.Manifest.RunId));
                    foreach (var package in packages)
                    {
                        catalog.ValidatePackage(package);
                        new PackageValidator().Validate(package);
                        package.Manifest.SourceId.ShouldBe(DevelopmentDemoData.Marker);
                        keys.AddRange(package.Objects.Where(o => o.Type == "user").Select(o => o.ExternalId));
                        statuses.UnionWith(package.Results.Select(s => s.Status));
                        foreach (var item in package.Objects)
                        {
                            text[$"ObjectType_{item.Type}"].ResourceNotFound.ShouldBeFalse($"Synthetic type {item.Type} must be recognized by the application.");
                        }
                    }
                    var people = packages.SelectMany(p => p.Objects).Where(o => o.Type == "user").Select(o => o.ExternalId).ToArray();
                    people.ShouldBe(client == 2 && role == EnvironmentRole.Target
                        ? [] : Enumerable.Range(0, 4).Select(p => DevelopmentDemoData.Person(client, p)).ToArray());
                    if (client == 2 && role == EnvironmentRole.Target)
                    {
                        var users = packages.SelectMany(p => p.Results).Single(r => r.SectionId == (kind == EnvironmentKind.AdForest ? "ad.users" : "entra.users"));
                        users.Status.ShouldBe(CoverageStatus.Complete);
                        users.ObjectCount.ShouldBe(0);
                    }
                    foreach (var drive in packages.SelectMany(p => p.Objects).Where(o => o.SectionId == "onedrive.accounts"))
                    {
                        drive.Type.ShouldBe("oneDrive");
                        drive.Namespace.ShouldBe("sharepoint.siteId");
                    }
                }
            }
        }
        (keys.Distinct(StringComparer.Ordinal).Count() + DevelopmentAuthenticationHandler.Personas.Count)
            .ShouldBeLessThanOrEqualTo(DevelopmentDemoData.PersonLimit);
        statuses.ShouldContain(CoverageStatus.Complete);
        statuses.ShouldContain(CoverageStatus.Partial);
        statuses.ShouldContain(CoverageStatus.Failed);
    }
}
