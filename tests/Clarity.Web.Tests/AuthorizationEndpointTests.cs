using System.Net;
using System.Net.Http.Json;
using Clarity.Core;
using Clarity.Infrastructure;
using Clarity.Tests;
using Clarity.Web.Security;
using Clarity.Web.Services;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Shouldly;

namespace Clarity.Web.Tests;

public class AuthorizationEndpointTests
{
    [Fact]
    public async Task Source_only_project_can_add_a_planned_target_later_and_render_navigation()
    {
        await using var app = new FoundationApplication();
        var (alpha, _) = await app.SeedAsync();
        using var client = await app.CreatePersonaClientAsync("manager");
        var source = new EnvironmentInput(Guid.NewGuid(), EnvironmentRole.Source, EnvironmentKind.M365Tenant,
            "synthetic-tenant", "Declared scope", TargetState.Existing, "");
        (await client.PostAsJsonAsync($"/api/projects/{alpha}/environments", source, cancellationToken: TestContext.Current.CancellationToken)).StatusCode.ShouldBe(HttpStatusCode.OK);
        var target = new EnvironmentInput(Guid.NewGuid(), EnvironmentRole.Target, EnvironmentKind.M365Tenant,
            "", "", TargetState.Planned, "target.example.invalid");
        (await client.PostAsJsonAsync($"/api/projects/{alpha}/environments", target, cancellationToken: TestContext.Current.CancellationToken)).StatusCode.ShouldBe(HttpStatusCode.OK);
        var environments = await client.GetFromJsonAsync<ProjectEnvironment[]>($"/api/projects/{alpha}/environments", cancellationToken: TestContext.Current.CancellationToken);
        environments!.Length.ShouldBe(2);
        environments.ShouldContain(x => x.TargetState == TargetState.Planned && x.Role == EnvironmentRole.Target);
        var html = System.Net.WebUtility.HtmlDecode(await client.GetStringAsync($"/projects/{alpha}", TestContext.Current.CancellationToken));
        html.ShouldContain("Synthetic Alpha");
        html.ShouldContain("Vue d'ensemble");
        html.ShouldContain("Discovery");
        html.ShouldContain("Déclarée");
        html.ShouldContain("Côté actif");
    }

    [Fact]
    public async Task Directory_shows_the_authorized_workspace_and_only_actions_the_reader_can_use()
    {
        await using var app = new FoundationApplication();
        var (project, _) = await app.SeedAsync();
        var workspace = DevelopmentAuthenticationHandler.AlphaWorkspace;
        var ct = TestContext.Current.CancellationToken;
        await using (var db = app.CreateUnscopedContext())
        {
            db.Environments.Add(new ProjectEnvironment
            {
                WorkspaceId = workspace,
                ProjectId = project,
                Role = EnvironmentRole.Target,
                Kind = EnvironmentKind.M365Tenant,
                TargetState = TargetState.Planned,
                ExternalId = ""
            });
            await db.SaveChangesAsync(ct);
        }
        using var reader = await app.CreatePersonaClientAsync("reader");
        var parser = new AngleSharp.Html.Parser.HtmlParser();
        var clients = parser.ParseDocument(await reader.GetStringAsync("/clients", ct));
        clients.QuerySelector("main")!.TextContent.ShouldContain("Synthetic Alpha");
        clients.QuerySelector("main")!.TextContent.ShouldNotContain("Synthetic Beta");
        clients.QuerySelector("main")!.TextContent.ShouldNotContain("Attribuer un accès");
        var clientRow = clients.QuerySelectorAll("tbody tr").Single(x => x.TextContent.Contains("Synthetic Alpha", StringComparison.Ordinal));
        clientRow.QuerySelector($"fluent-link[href='/clients/{workspace}/projects']")!.GetAttribute("aria-label").ShouldBe("Dossiers de Synthetic Alpha");
        clientRow.QuerySelector("fluent-menu").ShouldBeNull();
        var projects = parser.ParseDocument(await reader.GetStringAsync($"/clients/{workspace}/projects", ct));
        projects.Title.ShouldNotBeNull().ShouldContain("Synthetic Alpha");
        var row = projects.QuerySelectorAll("tbody tr").Single(x => x.TextContent.Contains("Alpha audit", StringComparison.Ordinal));
        row.TextContent.ShouldContain("Aucun inventaire publié");
        row.TextContent.ShouldContain("Déclarée");
        row.QuerySelector($"fluent-link[href='/projects/{project}']").ShouldNotBeNull();
        projects.QuerySelector("main")!.TextContent.ShouldNotContain("Créer un dossier");
        row.TextContent.ShouldNotContain("Archiver");
        row.TextContent.ShouldNotContain("Supprimer");
    }

    [Fact]
    public async Task Header_client_search_filters_the_authorized_directory_and_shares_its_query()
    {
        await using var app = new FoundationApplication();
        await app.SeedAsync();
        using var reader = await app.CreatePersonaClientAsync("reader");
        var ct = TestContext.Current.CancellationToken;
        var parser = new AngleSharp.Html.Parser.HtmlParser();

        using var legacy = await reader.GetAsync("/?q=Alpha", ct);
        legacy.RequestMessage!.RequestUri!.PathAndQuery.ShouldBe("/clients?q=Alpha");
        using var empty = await reader.GetAsync("/?q=", ct);
        empty.RequestMessage!.RequestUri!.PathAndQuery.ShouldBe("/clients?q=");
        var found = parser.ParseDocument(await legacy.Content.ReadAsStringAsync(ct));
        found.QuerySelector("form[action='/clients'][method='get'] [name='q']").ShouldNotBeNull();
        found.QuerySelector("main tbody")!.TextContent.ShouldContain("Synthetic Alpha");
        found.QuerySelector("main fluent-text-input[value='Alpha']").ShouldNotBeNull();
        var excluded = parser.ParseDocument(await reader.GetStringAsync("/clients?q=Beta", ct));
        excluded.QuerySelector("main")!.TextContent.ShouldNotContain("Synthetic Alpha");
        excluded.QuerySelector("main")!.TextContent.ShouldNotContain("Synthetic Beta");
    }

    [Fact]
    public async Task Home_resumes_only_the_current_accounts_visits_and_links_to_its_available_actions()
    {
        await using var app = new FoundationApplication();
        var (alpha, beta) = await app.SeedAsync();
        var ct = TestContext.Current.CancellationToken;
        using var reader = await app.CreatePersonaClientAsync("reader");
        using var manager = await app.CreatePersonaClientAsync("manager");
        using var betaManager = await app.CreatePersonaClientAsync("beta-manager");
        using var admin = await app.CreatePersonaClientAsync("platform-admin");
        var parser = new AngleSharp.Html.Parser.HtmlParser();
        var workspace = DevelopmentAuthenticationHandler.AlphaWorkspace;
        await manager.GetStringAsync($"/api/projects/{alpha}", ct);
        await betaManager.GetStringAsync($"/api/projects/{beta}", ct);

        var readerHome = parser.ParseDocument(await reader.GetStringAsync("/", ct));
        readerHome.QuerySelector("main h1")!.TextContent.ShouldBe("Accueil");
        readerHome.QuerySelector("main")!.TextContent.ShouldContain("Synthetic Alpha");
        readerHome.QuerySelector("main")!.TextContent.ShouldNotContain("Alpha audit");
        readerHome.QuerySelector("main [href*='new=']").ShouldBeNull();
        var deniedCreate = parser.ParseDocument(await reader.GetStringAsync($"/clients/{workspace}/projects?new=project", ct));
        deniedCreate.QuerySelector(".detail-drawer").ShouldBeNull();

        await manager.GetStringAsync($"/api/projects/{alpha}", ct);
        var home = parser.ParseDocument(await manager.GetStringAsync("/", ct));
        home.QuerySelectorAll($"main [href='/projects/{alpha}']").Count().ShouldBe(1);
        home.QuerySelector("main")!.TextContent.ShouldNotContain("Beta");
        home.QuerySelector($"main [href='/clients/{workspace}/projects?new=project']").ShouldNotBeNull();
        home.QuerySelector("main [href='/clients?new=client']").ShouldBeNull();
        var detail = parser.ParseDocument(await manager.GetStringAsync($"/projects/{alpha}", ct));
        var breadcrumb = detail.QuerySelector("nav[aria-label='Fil d’Ariane']")!;
        breadcrumb.QuerySelectorAll("fluent-link").Select(x => x.GetAttribute("href")).ShouldBe(["/", "/clients", $"/clients/{workspace}/projects"]);
        breadcrumb.QuerySelector("[aria-current='page']")!.TextContent.ShouldBe("Alpha audit");
        var adminHome = parser.ParseDocument(await admin.GetStringAsync("/", ct));
        adminHome.QuerySelector("main [href='/clients?new=client']").ShouldNotBeNull();
        adminHome.QuerySelector("main")!.TextContent.ShouldNotContain("Alpha audit");
    }

    [Fact]
    public async Task Inventory_deep_links_reveal_selected_filters_and_shortcuts_only_for_the_authorized_project()
    {
        await using var app = new FoundationApplication();
        var (alpha, beta) = await app.SeedAsync();
        using var reader = await app.CreatePersonaClientAsync("reader");
        var ct = TestContext.Current.CancellationToken;
        var parser = new AngleSharp.Html.Parser.HtmlParser();

        var initial = parser.ParseDocument(await reader.GetStringAsync($"/projects/{alpha}/inventory", ct));
        initial.QuerySelector("#inventory-filters[hidden]").ShouldNotBeNull();
        var target = parser.ParseDocument(await reader.GetStringAsync($"/projects/{alpha}/inventory?type=servicePrincipal&side=Target", ct));
        target.QuerySelector("#inventory-filters:not([hidden])").ShouldNotBeNull();
        target.QuerySelector("[aria-controls='inventory-filters']")!.GetAttribute("aria-expanded").ShouldBe("true");
        target.QuerySelector($"nav[aria-label='Raccourcis du dossier'] [href='/projects/{alpha}/scope?side=Target&view=review']").ShouldNotBeNull();

        var denied = parser.ParseDocument(await reader.GetStringAsync($"/projects/{beta}/inventory", ct));
        denied.QuerySelector("nav[aria-label='Raccourcis du dossier']").ShouldBeNull();
        denied.QuerySelector("#inventory-filters").ShouldBeNull();
    }

    [Fact]
    public async Task Guessed_project_id_in_another_workspace_cannot_be_read_or_archived()
    {
        await using var app = new FoundationApplication();
        var (alpha, beta) = await app.SeedAsync();
        using var client = await app.CreatePersonaClientAsync("manager");
        (await client.GetAsync($"/api/projects/{alpha}", TestContext.Current.CancellationToken)).StatusCode.ShouldBe(HttpStatusCode.OK);
        (await client.GetAsync($"/api/projects/{beta}", TestContext.Current.CancellationToken)).StatusCode.ShouldBe(HttpStatusCode.Forbidden);
        (await client.PostAsync($"/api/projects/{beta}/archive", null, TestContext.Current.CancellationToken)).StatusCode.ShouldBe(HttpStatusCode.Forbidden);
        (await client.GetAsync($"/api/workspaces/{DevelopmentAuthenticationHandler.BetaWorkspace}/projects", TestContext.Current.CancellationToken))
            .StatusCode.ShouldBe(HttpStatusCode.Forbidden);
        await using var db = app.CreateUnscopedContext();
        (await db.Projects.IgnoreQueryFilters().SingleAsync(x => x.Id == beta, cancellationToken: TestContext.Current.CancellationToken)).Status.ShouldBe(ProjectStatus.Active);
    }

    [Fact]
    public async Task Reader_cannot_mutate_and_manager_action_is_audited()
    {
        await using var app = new FoundationApplication();
        var (alpha, _) = await app.SeedAsync();
        using var reader = await app.CreatePersonaClientAsync("reader");
        (await reader.GetAsync($"/api/projects/{alpha}", TestContext.Current.CancellationToken)).StatusCode.ShouldBe(HttpStatusCode.OK);
        (await reader.PostAsync($"/api/projects/{alpha}/archive", null, TestContext.Current.CancellationToken)).StatusCode.ShouldBe(HttpStatusCode.Forbidden);
        using var manager = await app.CreatePersonaClientAsync("manager");
        (await manager.PostAsync($"/api/projects/{alpha}/archive", null, TestContext.Current.CancellationToken)).StatusCode.ShouldBe(HttpStatusCode.OK);
        await using var db = app.CreateUnscopedContext();
        (await db.AuditEvents.IgnoreQueryFilters().AnyAsync(x => x.ResourceId == alpha && x.Action == "ProjectArchived", cancellationToken: TestContext.Current.CancellationToken)).ShouldBeTrue();
    }

    [Fact]
    public async Task Only_a_manager_can_request_deletion_of_an_archived_project_confirmed_by_its_exact_name()
    {
        await using var app = new FoundationApplication();
        var (alpha, beta) = await app.SeedAsync();
        var ct = TestContext.Current.CancellationToken;
        var confirm = new DeletionInput("Alpha audit");
        using var manager = await app.CreatePersonaClientAsync("manager");
        var activeDirectory = new AngleSharp.Html.Parser.HtmlParser().ParseDocument(await manager.GetStringAsync(
            $"/clients/{DevelopmentAuthenticationHandler.AlphaWorkspace}/projects", ct));
        var activeRow = activeDirectory.QuerySelectorAll("tbody tr").Single(row => row.TextContent.Contains("Alpha audit", StringComparison.Ordinal));
        activeRow.TextContent.ShouldContain("Supprimer");
        activeRow.TextContent.ShouldContain("Archiver");
        (await manager.PostAsJsonAsync($"/api/projects/{alpha}/delete", confirm, ct)).StatusCode.ShouldBe(HttpStatusCode.Forbidden);
        (await manager.PostAsync($"/api/projects/{alpha}/archive", null, ct)).StatusCode.ShouldBe(HttpStatusCode.OK);
        var directory = new AngleSharp.Html.Parser.HtmlParser().ParseDocument(await manager.GetStringAsync(
            $"/clients/{DevelopmentAuthenticationHandler.AlphaWorkspace}/projects", ct));
        var archived = directory.QuerySelectorAll("tbody tr").Single(row => row.TextContent.Contains("Alpha audit", StringComparison.Ordinal));
        archived.TextContent.ShouldContain("Supprimer");
        archived.TextContent.ShouldNotContain("Archiver");
        foreach (var persona in new[] { "consultant", "reader", "platform-admin" })
        {
            using var client = await app.CreatePersonaClientAsync(persona);
            (await client.PostAsJsonAsync($"/api/projects/{alpha}/delete", confirm, ct)).StatusCode.ShouldBe(HttpStatusCode.Forbidden);
            if (persona != "platform-admin")
            {
                var page = new AngleSharp.Html.Parser.HtmlParser().ParseDocument(await client.GetStringAsync(
                    $"/clients/{DevelopmentAuthenticationHandler.AlphaWorkspace}/projects", ct));
                page.QuerySelectorAll("tbody fluent-menu-item").Select(x => x.TextContent.Trim()).ShouldNotContain("Supprimer");
            }
        }
        (await manager.PostAsJsonAsync($"/api/projects/{beta}/delete", new DeletionInput("Beta audit"), ct)).StatusCode.ShouldBe(HttpStatusCode.Forbidden);
        (await manager.PostAsJsonAsync($"/api/projects/{alpha}/delete", new DeletionInput("Alpha"), ct)).StatusCode.ShouldBe(HttpStatusCode.BadRequest);
        // Deletion needs the SQL job queue and Blob storage; without them the request is refused rather than half-applied.
        (await manager.PostAsJsonAsync($"/api/projects/{alpha}/delete", confirm, ct)).StatusCode.ShouldBe(HttpStatusCode.ServiceUnavailable);
        await using var db = app.CreateUnscopedContext();
        (await db.Projects.IgnoreQueryFilters().SingleAsync(x => x.Id == alpha, ct)).Status.ShouldBe(ProjectStatus.Archived);
        (await db.Projects.IgnoreQueryFilters().SingleAsync(x => x.Id == beta, ct)).Status.ShouldBe(ProjectStatus.Active);
        (await db.CollectionJobs.IgnoreQueryFilters().AnyAsync(ct)).ShouldBeFalse();
        (await db.AuditEvents.IgnoreQueryFilters().AnyAsync(x => x.Action.StartsWith("ProjectDeletion"), ct)).ShouldBeFalse();
    }

    [Fact]
    public async Task Retention_settings_outside_their_allowed_range_fail_startup()
    {
        await using var root = new FoundationApplication();
        await using var app = root.WithWebHostBuilder(builder => builder.UseSetting("Retention:AuditEventDays", "7"));
        Should.Throw<Microsoft.Extensions.Options.OptionsValidationException>(() => app.Services)
            .Message.ShouldContain(nameof(RetentionOptions.AuditEventDays));
    }

    [Fact]
    public async Task Platform_admin_needs_explicit_membership_for_inventory()
    {
        await using var app = new FoundationApplication();
        var (alpha, _) = await app.SeedAsync();
        using var admin = await app.CreatePersonaClientAsync("platform-admin");
        var clients = new AngleSharp.Html.Parser.HtmlParser().ParseDocument(await admin.GetStringAsync("/clients", TestContext.Current.CancellationToken));
        var workspaceRow = clients.QuerySelectorAll("tbody tr").Single(row => row.TextContent.Contains("Synthetic Alpha", StringComparison.Ordinal));
        var menu = workspaceRow.QuerySelector("fluent-menu").ShouldNotBeNull();
        menu.QuerySelector("[slot='trigger']")!.GetAttribute("aria-label").ShouldBe("Actions pour Synthetic Alpha");
        menu.QuerySelectorAll("fluent-menu-item").Select(x => x.TextContent.Trim()).ShouldBe(["Attribuer un accès", "Archiver"]);
        workspaceRow.QuerySelector("fluent-link").ShouldBeNull();
        (await admin.GetAsync($"/api/projects/{alpha}", TestContext.Current.CancellationToken)).StatusCode.ShouldBe(HttpStatusCode.Forbidden);
        var input = new WorkspaceInput(Guid.NewGuid(), "Synthetic new client");
        (await admin.PostAsJsonAsync("/api/workspaces", input, cancellationToken: TestContext.Current.CancellationToken)).StatusCode.ShouldBe(HttpStatusCode.OK);
        (await admin.PostAsJsonAsync("/api/workspaces", input, cancellationToken: TestContext.Current.CancellationToken)).StatusCode.ShouldBe(HttpStatusCode.OK);
        (await admin.PostAsJsonAsync("/api/workspaces", input with { Name = "Different content" }, cancellationToken: TestContext.Current.CancellationToken)).StatusCode.ShouldBe(HttpStatusCode.Conflict);
        await using var db = app.CreateUnscopedContext();
        (await db.Workspaces.IgnoreQueryFilters().CountAsync(x => x.Id == input.OperationId, cancellationToken: TestContext.Current.CancellationToken)).ShouldBe(1);
    }

    [Fact]
    public async Task Only_a_platform_admin_deletes_an_archived_client_without_projects_confirmed_by_its_exact_name()
    {
        await using var app = new FoundationApplication();
        await app.SeedAsync();
        var ct = TestContext.Current.CancellationToken;
        using var admin = await app.CreatePersonaClientAsync("platform-admin");
        using var manager = await app.CreatePersonaClientAsync("manager");
        var input = new WorkspaceInput(Guid.NewGuid(), "Synthetic retired client");
        (await admin.PostAsJsonAsync("/api/workspaces", input, ct)).StatusCode.ShouldBe(HttpStatusCode.OK);
        var id = input.OperationId;
        var confirm = new DeletionInput(input.Name);
        (await admin.PostAsJsonAsync($"/api/workspaces/{id}/delete", confirm, ct)).StatusCode.ShouldBe(HttpStatusCode.Conflict);
        (await admin.PostAsync($"/api/workspaces/{id}/archive", null, ct)).StatusCode.ShouldBe(HttpStatusCode.OK);
        var clients = new AngleSharp.Html.Parser.HtmlParser().ParseDocument(await admin.GetStringAsync("/clients", ct));
        clients.QuerySelectorAll("tbody tr").Single(row => row.TextContent.Contains(input.Name, StringComparison.Ordinal))
            .QuerySelectorAll("fluent-menu-item").Select(x => x.TextContent.Trim()).ShouldBe(["Supprimer"]);
        (await manager.PostAsJsonAsync($"/api/workspaces/{id}/delete", confirm, ct)).StatusCode.ShouldBe(HttpStatusCode.Forbidden);
        (await admin.PostAsJsonAsync($"/api/workspaces/{id}/delete", new DeletionInput("Synthetic retired"), ct)).StatusCode.ShouldBe(HttpStatusCode.BadRequest);
        var project = new Project { WorkspaceId = id, Name = "Synthetic leftover", Scenario = ProjectScenario.AuditOnly };
        project.Archive();
        await using (var db = app.CreateUnscopedContext())
        {
            db.Projects.Add(project);
            await db.SaveChangesAsync(ct);
        }
        (await admin.PostAsJsonAsync($"/api/workspaces/{id}/delete", confirm, ct)).StatusCode.ShouldBe(HttpStatusCode.Conflict);
        await using (var db = app.CreateUnscopedContext())
        {
            db.Projects.Remove(await db.Projects.IgnoreQueryFilters().SingleAsync(x => x.Id == project.Id, ct));
            await db.SaveChangesAsync(ct);
        }
        // Any unexpected client row fails closed instead of being deleted with the client.
        var stray = new ProjectEnvironment { WorkspaceId = id, ProjectId = project.Id, Kind = EnvironmentKind.M365Tenant, ExternalId = Guid.NewGuid().ToString() };
        await using (var db = app.CreateUnscopedContext())
        {
            db.Environments.Add(stray);
            await db.SaveChangesAsync(ct);
        }
        (await admin.PostAsJsonAsync($"/api/workspaces/{id}/delete", confirm, ct)).StatusCode.ShouldBe(HttpStatusCode.Conflict);
        await using (var db = app.CreateUnscopedContext())
        {
            db.Environments.Remove(await db.Environments.IgnoreQueryFilters().SingleAsync(x => x.Id == stray.Id, ct));
            await db.SaveChangesAsync(ct);
        }
        (await admin.PostAsJsonAsync($"/api/workspaces/{id}/delete", confirm, ct)).StatusCode.ShouldBe(HttpStatusCode.OK);
        (await admin.PostAsJsonAsync($"/api/workspaces/{id}/delete", confirm, ct)).StatusCode.ShouldBe(HttpStatusCode.OK);
        (await admin.GetStringAsync("/clients", ct)).ShouldNotContain(input.Name);
        (await admin.PostAsJsonAsync($"/api/workspaces/{id}/projects", new ProjectInput(Guid.NewGuid(), "Late", ProjectScenario.AuditOnly, ""), ct))
            .StatusCode.ShouldBe(HttpStatusCode.Forbidden);
        (await admin.PostAsJsonAsync("/api/workspaces", input, ct)).StatusCode.ShouldBe(HttpStatusCode.Conflict);
        await using var check = app.CreateUnscopedContext();
        var tombstone = await check.Workspaces.IgnoreQueryFilters().SingleAsync(x => x.Id == id, ct);
        tombstone.Status.ShouldBe(WorkspaceStatus.Deleted);
        tombstone.Name.ShouldBeEmpty();
        (await check.Members.IgnoreQueryFilters().AnyAsync(x => x.WorkspaceId == id, ct)).ShouldBeFalse();
        (await check.AuditEvents.IgnoreQueryFilters().CountAsync(x => x.WorkspaceId == id && x.Action == "WorkspaceDeleted", ct)).ShouldBe(1);
    }

    [Theory]
    [InlineData("Production")]
    [InlineData("Staging")]
    public async Task Fake_authentication_is_not_registered_outside_local_environments(string environment)
    {
        await using var app = new FoundationApplication(environment);
        using var scope = app.Services.CreateScope();
        var schemes = await scope.ServiceProvider.GetRequiredService<IAuthenticationSchemeProvider>().GetAllSchemesAsync();
        schemes.ShouldNotContain(x => x.Name == DevelopmentAuthenticationHandler.SchemeName);
    }

    [Fact]
    public async Task Cookie_authenticated_mutation_requires_antiforgery_token()
    {
        await using var app = new FoundationApplication();
        var (alpha, _) = await app.SeedAsync();
        using var client = app.CreateClient(new WebApplicationFactoryClientOptions { BaseAddress = new Uri("https://localhost") });
        (await client.PostAsync($"/api/projects/{alpha}/archive", null, TestContext.Current.CancellationToken)).StatusCode.ShouldBe(HttpStatusCode.BadRequest);
    }
}

internal sealed class FoundationApplication(string environment = "Testing", bool sql = false, bool discoveryStorage = false,
    bool integratedSql = false) : WebApplicationFactory<Program>
{
    private readonly DbContextOptions<ClarityDbContext> _options = CreateOptions(sql);
    private ApplicationLogin? _login;
    private DbContextOptions<ClarityDbContext>? _applicationOptions;

    /// <summary>
    /// What the application connects with: on SQL, the disposable login with the reviewed grants of infra/bootstrap-sql.sql,
    /// created by <see cref="SeedAsync"/> after migration; seeding and test checks keep the administrator.
    /// </summary>
    private DbContextOptions<ClarityDbContext> ApplicationOptions => !sql ? _options
        : _applicationOptions ?? throw new InvalidOperationException("SeedAsync must migrate SQL and create the application login before the application runs.");

    private static DbContextOptions<ClarityDbContext> CreateOptions(bool sql)
    {
        var builder = new DbContextOptionsBuilder<ClarityDbContext>();
        if (!sql) { return builder.UseInMemoryDatabase(Guid.NewGuid().ToString()).Options; }
        var connection = new Microsoft.Data.SqlClient.SqlConnectionStringBuilder(Environment.GetEnvironmentVariable("CLARITY_TEST_SQL"))
        { InitialCatalog = $"ClarityWebTest_{Guid.NewGuid():N}" };
        return builder.UseSqlServer(connection.ConnectionString).Options;
    }

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        builder.UseEnvironment(environment);
        builder.UseSetting("AzureAd:Instance", "https://login.microsoftonline.com/");
        builder.UseSetting("AzureAd:TenantId", DevelopmentAuthenticationHandler.SyntheticTenant.ToString());
        builder.UseSetting("AzureAd:ClientId", DevelopmentAuthenticationHandler.Personas["manager"].ToString());
        builder.UseSetting("ConnectionStrings:Clarity", "Server=localhost;Database=unused;Integrated Security=True");
        builder.ConfigureServices(services =>
        {
            services.RemoveAll<IDbContextFactory<ClarityDbContext>>();
            services.AddScoped<IDbContextFactory<ClarityDbContext>>(provider =>
                new TestContextFactory(ApplicationOptions, provider.GetRequiredService<IWorkspaceContext>()));
            services.RemoveAll<ClientDeletionService>();
            services.AddSingleton(new ClientDeletionService(scope => new TestContextFactory(ApplicationOptions, scope), TimeProvider.System));
            if (discoveryStorage)
            {
                services.RemoveAll<IArtifactStore>();
                services.AddSingleton<IArtifactStore, TestArtifactStore>();
                services.RemoveAll<IExportStore>();
                services.AddSingleton<IExportStore, TestExportStore>();
                services.RemoveAll<DiscoveryAvailability>();
                services.AddSingleton(new DiscoveryAvailability(true, false));
            }
        });
    }

    internal ClarityDbContext CreateUnscopedContext() => new TestContextFactory(_options,
        new WorkspaceScope(default, [DevelopmentAuthenticationHandler.AlphaWorkspace, DevelopmentAuthenticationHandler.BetaWorkspace], true)).CreateDbContext();

    /// <summary>A non-administrator context whose SQL session is limited to the given workspaces, as a member would see it.</summary>
    internal ClarityDbContext CreateScopedContext(params Guid[] workspaces) =>
        new TestContextFactory(_options, new WorkspaceScope(default, workspaces)).CreateDbContext();

    internal DecisionRegisterService CreateDecisionRegister(string persona, bool useAdministrator = false)
    {
        var scope = new WorkspaceScope(new UserIdentity(DevelopmentAuthenticationHandler.SyntheticTenant,
            DevelopmentAuthenticationHandler.Personas[persona]), [DevelopmentAuthenticationHandler.AlphaWorkspace]);
        var factory = new TestContextFactory(useAdministrator ? _options : ApplicationOptions, scope);
        return new DecisionRegisterService(factory, new StoredProjectAccess(factory, scope), scope);
    }

    internal RunComparisonService CreateRunComparison(string persona)
    {
        var scope = new WorkspaceScope(new UserIdentity(DevelopmentAuthenticationHandler.SyntheticTenant,
            DevelopmentAuthenticationHandler.Personas[persona]), [DevelopmentAuthenticationHandler.AlphaWorkspace]);
        var factory = new TestContextFactory(ApplicationOptions, scope);
        return new RunComparisonService(factory, new StoredProjectAccess(factory, scope), scope, Clarity.Contracts.DiscoveryCatalog.Load());
    }

    internal ScopeService CreateScopeService(string persona)
    {
        var scope = new WorkspaceScope(new UserIdentity(DevelopmentAuthenticationHandler.SyntheticTenant,
            DevelopmentAuthenticationHandler.Personas[persona]), [DevelopmentAuthenticationHandler.AlphaWorkspace]);
        var factory = new TestContextFactory(ApplicationOptions, scope);
        return new ScopeService(factory, new StoredProjectAccess(factory, scope), scope);
    }

    internal ApplicationPrioritization CreateApplicationPrioritization(string persona)
    {
        var scope = new WorkspaceScope(new UserIdentity(DevelopmentAuthenticationHandler.SyntheticTenant,
            DevelopmentAuthenticationHandler.Personas[persona]), [DevelopmentAuthenticationHandler.AlphaWorkspace]);
        var factory = new TestContextFactory(ApplicationOptions, scope);
        return new ApplicationPrioritization(factory, new StoredProjectAccess(factory, scope));
    }

    internal ApplicationDecisionService CreateApplicationDecisionService(string persona)
    {
        var scope = new WorkspaceScope(new UserIdentity(DevelopmentAuthenticationHandler.SyntheticTenant,
            DevelopmentAuthenticationHandler.Personas[persona]), [DevelopmentAuthenticationHandler.AlphaWorkspace]);
        var factory = new TestContextFactory(ApplicationOptions, scope);
        return new ApplicationDecisionService(factory, new StoredProjectAccess(factory, scope), scope);
    }

    internal ApplicationUsageService CreateApplicationUsageService(string persona)
    {
        var scope = new WorkspaceScope(new UserIdentity(DevelopmentAuthenticationHandler.SyntheticTenant,
            DevelopmentAuthenticationHandler.Personas[persona]), [DevelopmentAuthenticationHandler.AlphaWorkspace]);
        var factory = new TestContextFactory(ApplicationOptions, scope);
        return new ApplicationUsageService(factory, new StoredProjectAccess(factory, scope), scope, new TestArtifactStore());
    }

    internal async Task InitializeSqlAsync()
    {
        await using var db = CreateUnscopedContext();
        if (sql && _applicationOptions is null)
        {
            await db.Database.MigrateAsync();
            if (integratedSql) { _applicationOptions = _options; }
            else
            {
                _login = await ApplicationLogin.CreateAsync(db.Database.GetConnectionString()!);
                _applicationOptions = new DbContextOptionsBuilder<ClarityDbContext>().UseSqlServer(_login.ConnectionString).Options;
            }
        }
    }

    internal async Task<(Guid Alpha, Guid Beta)> SeedAsync()
    {
        await InitializeSqlAsync();
        await using var db = CreateUnscopedContext();
        db.Workspaces.AddRange(
            new ClientWorkspace { Id = DevelopmentAuthenticationHandler.AlphaWorkspace, Name = "Synthetic Alpha" },
            new ClientWorkspace { Id = DevelopmentAuthenticationHandler.BetaWorkspace, Name = "Synthetic Beta" });
        var alpha = new Project { WorkspaceId = DevelopmentAuthenticationHandler.AlphaWorkspace, Name = "Alpha audit" };
        var beta = new Project { WorkspaceId = DevelopmentAuthenticationHandler.BetaWorkspace, Name = "Beta audit" };
        db.Projects.AddRange(alpha, beta);
        foreach (var (persona, role) in new[] { ("manager", WorkspaceRole.WorkspaceManager), ("consultant", WorkspaceRole.Consultant), ("reader", WorkspaceRole.Reader) })
        {
            db.Members.Add(new WorkspaceMember
            {
                WorkspaceId = DevelopmentAuthenticationHandler.AlphaWorkspace,
                Role = role,
                TenantId = DevelopmentAuthenticationHandler.SyntheticTenant,
                ObjectId = DevelopmentAuthenticationHandler.Personas[persona]
            });
        }
        await db.SaveChangesAsync();
        return (alpha.Id, beta.Id);
    }

    internal async Task<HttpClient> CreatePersonaClientAsync(string persona)
    {
        var client = CreateClient(new WebApplicationFactoryClientOptions { BaseAddress = new Uri("https://localhost") });
        client.DefaultRequestHeaders.Add("X-Clarity-Persona", persona);
        var token = await client.GetFromJsonAsync<AntiforgeryToken>("/api/antiforgery");
        client.DefaultRequestHeaders.Add("X-CSRF-TOKEN", token!.Token);
        return client;
    }

    private sealed record AntiforgeryToken(string Token);
    private sealed class TestContextFactory(DbContextOptions<ClarityDbContext> options, IWorkspaceContext scope) : IDbContextFactory<ClarityDbContext>
    {
        public ClarityDbContext CreateDbContext() =>
            new(new DbContextOptionsBuilder<ClarityDbContext>(options).AddInterceptors(new WorkspaceConnectionInterceptor(scope)).Options, scope);
    }

    public override async ValueTask DisposeAsync()
    {
        await base.DisposeAsync();
        if (sql)
        {
            await using (var db = CreateUnscopedContext()) { await db.Database.EnsureDeletedAsync(); }
            if (_login is not null) { await _login.DisposeAsync(); }
        }
    }
}
