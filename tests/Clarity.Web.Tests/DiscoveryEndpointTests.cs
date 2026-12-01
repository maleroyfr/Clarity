using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text.Json;
using Clarity.Contracts;
using Clarity.Core;
using Clarity.Infrastructure;
using Clarity.Web.Security;
using Clarity.Web.Services;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Shouldly;

namespace Clarity.Web.Tests;

public sealed class DiscoveryEndpointTests
{
    [Theory]
    [InlineData("", "Connections")]
    [InlineData("?view=Collections", "Collections")]
    [InlineData("?view=Coverage", "Coverage")]
    public async Task Discovery_selects_the_native_tab_for_the_requested_view(string query, string active)
    {
        await using var app = new FoundationApplication();
        var (project, _) = await app.SeedAsync();
        await SeedEnvironmentAsync(app, project);
        using var client = await app.CreatePersonaClientAsync("manager");
        var page = new AngleSharp.Html.Parser.HtmlParser().ParseDocument(
            await client.GetStringAsync($"/projects/{project}/discovery{query}", TestContext.Current.CancellationToken));
        page.QuerySelector($"fluent-tablist[activeid='{active}']").ShouldNotBeNull();
        page.QuerySelector($"#{active}-panel")!.TextContent.ShouldNotBeNullOrWhiteSpace();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Coverage_summary_and_filtered_rows_use_the_same_latest_authorized_units(bool sql)
    {
        if (sql && string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("CLARITY_TEST_SQL")))
        {
            Assert.Skip("SQL integration test skipped: set CLARITY_TEST_SQL to a disposable SQL Server (provided by CI).");
        }
        await using var app = new FoundationApplication(sql: sql);
        var (project, otherProject) = await app.SeedAsync();
        var environment = await SeedTenantAsync(app, project, Guid.NewGuid().ToString());
        var otherEnvironment = await SeedTenantAsync(app, project, Guid.NewGuid().ToString());
        var workspace = DevelopmentAuthenticationHandler.AlphaWorkspace;
        var now = new DateTimeOffset(2026, 8, 1, 0, 0, 0, TimeSpan.Zero);
        await using (var db = app.CreateUnscopedContext())
        {
            Add("applicationsSso.applications", "scope-00", CoverageStatus.Complete, true, now.AddDays(-1), environment);
            for (var index = 0; index < 25; index++)
            {
                Add("applicationsSso.applications", $"scope-{index:00}", CoverageStatus.Partial, true, now, environment);
            }
            Add("applicationsSso.servicePrincipals", "complete", CoverageStatus.Complete, true, now, environment);
            Add("applicationsSso.servicePrincipals", "unpublished", CoverageStatus.Complete, false, now, environment);
            Add("applicationsSso.appRoleAssignments", "failed", CoverageStatus.Failed, true, now, environment);
            Add("entra.users", "not-applicable", CoverageStatus.NotApplicable, true, now, environment);
            Add("applicationsSso.applications", "foreign", CoverageStatus.Complete, true, now, otherEnvironment);
            await db.SaveChangesAsync(TestContext.Current.CancellationToken);

            void Add(string capability, string scope, CoverageStatus coverage, bool published, DateTimeOffset started, Guid env)
            {
                var scopeJson = DiscoveryScope.Serialize(new("tenant", scope));
                var scopeHash = DiscoveryScope.Hash(new("tenant", scope));
                var run = new CollectionRun
                {
                    WorkspaceId = workspace,
                    ProjectId = project,
                    EnvironmentId = env,
                    ExternalRunId = Guid.NewGuid(),
                    ProducerId = "synthetic",
                    ProducerVersion = "1.0.0",
                    ScopeJson = scopeJson,
                    ScopeHash = scopeHash,
                    ManifestJson = "{}",
                    ContentHash = Convert.ToHexStringLower(SHA256.HashData(Guid.NewGuid().ToByteArray())),
                    State = CollectionRunState.Completed,
                    StartedAtUtc = started,
                    CompletedAtUtc = started.AddMinutes(1),
                    ActorTenantId = Guid.NewGuid(),
                    ActorObjectId = Guid.NewGuid(),
                    CorrelationId = "synthetic"
                };
                db.CollectionRuns.Add(run);
                db.SectionRuns.Add(new SectionRun
                {
                    WorkspaceId = workspace,
                    RunId = run.Id,
                    SectionId = capability,
                    CapabilityId = capability,
                    ScopeJson = scopeJson,
                    ScopeHash = scopeHash,
                    Coverage = coverage,
                    ResultJson = "{}",
                    PublishedAtUtc = published ? started.AddMinutes(1) : null,
                    ObjectCount = 1
                });
            }
        }

        using var scope = app.Services.CreateScope();
        scope.ServiceProvider.GetRequiredService<IHttpContextAccessor>().HttpContext = new DefaultHttpContext
        {
            RequestServices = scope.ServiceProvider,
            User = new ClaimsPrincipal(new ClaimsIdentity(
            [
                new Claim("tid", DevelopmentAuthenticationHandler.SyntheticTenant.ToString()),
                new Claim("oid", DevelopmentAuthenticationHandler.Personas["reader"].ToString()),
                new Claim(ClaimTypes.Name, "reader")
            ], DevelopmentAuthenticationHandler.SchemeName))
        };
        var queries = scope.ServiceProvider.GetRequiredService<DiscoveryQueries>();
        var counts = await queries.CoverageDistributionAsync(project, environment, TestContext.Current.CancellationToken);
        counts.ShouldContain(new CoverageUnitCount("applicationsSso", CoverageUnitState.Partial, 25));
        counts.ShouldContain(new CoverageUnitCount("applicationsSso", CoverageUnitState.Complete, 1));
        counts.ShouldContain(new CoverageUnitCount("applicationsSso", CoverageUnitState.NotPublished, 1));
        counts.ShouldContain(new CoverageUnitCount("applicationsSso", CoverageUnitState.Failed, 1));
        counts.ShouldContain(new CoverageUnitCount("entra", CoverageUnitState.NotApplicable, 1));
        counts.ShouldContain(x => x.State == CoverageUnitState.NotCollected);
        var secondPage = await queries.CoverageUnitsAsync(project, environment, "applicationsSso", CoverageUnitState.Partial,
            new(20, 20), TestContext.Current.CancellationToken);
        secondPage.TotalCount.ShouldBe(25);
        secondPage.Items.Count.ShouldBe(5);
        secondPage.Items.ShouldAllBe(x => x.CapabilityId == "applicationsSso.applications" && x.State == CoverageUnitState.Partial);
        var allPartial = await queries.CoverageUnitsAsync(project, environment, "applicationsSso", CoverageUnitState.Partial,
            new(0, 100), TestContext.Current.CancellationToken);
        allPartial.Items.ShouldContain(x => x.Observation!.LastValidAtUtc == now.AddMinutes(1));
        var unpublished = await queries.CoverageUnitsAsync(project, environment, "applicationsSso", CoverageUnitState.NotPublished,
            new(), TestContext.Current.CancellationToken);
        unpublished.Items.ShouldHaveSingleItem().Observation!.Coverage.ShouldBeNull();
        var absent = await queries.CoverageUnitsAsync(project, environment, null, CoverageUnitState.NotCollected,
            new(0, 100), TestContext.Current.CancellationToken);
        absent.Items.ShouldAllBe(x => x.Observation == null && x.State == CoverageUnitState.NotCollected);
        await Should.ThrowAsync<AccessDeniedException>(() => queries.CoverageDistributionAsync(otherProject, environment));
        await Should.ThrowAsync<AccessDeniedException>(() => queries.CoverageDistributionAsync(project, Guid.NewGuid()));
        await Should.ThrowAsync<ArgumentException>(() => queries.CoverageUnitsAsync(project, environment, "invalid", null, new()));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Application_ranking_uses_one_snapshot_and_never_combines_duplicate_ids(bool sql)
    {
        if (sql && string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("CLARITY_TEST_SQL")))
        {
            Assert.Skip("SQL integration test skipped: set CLARITY_TEST_SQL to a disposable SQL Server (provided by CI).");
        }
        await using var app = new FoundationApplication(sql: sql);
        var (project, _) = await app.SeedAsync();
        var tenant = Guid.NewGuid();
        var environment = await SeedTenantAsync(app, project, tenant.ToString());
        var workspace = DevelopmentAuthenticationHandler.AlphaWorkspace;
        var context = new ApplicationUsageContext(ApplicationUsageFormat.SigninV2, tenant,
            new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero), new(2026, 2, 1, 0, 0, 0, TimeSpan.Zero),
            new(2026, 2, 2, 0, 0, 0, TimeSpan.Zero), "", [], 100, false, true);
        var snapshot = new ApplicationUsageSnapshot
        {
            WorkspaceId = workspace,
            ProjectId = project,
            EnvironmentId = environment,
            ContextJson = JsonSerializer.Serialize(context, ContractJson.Options),
            DiagnosticsJson = JsonSerializer.Serialize(new ApplicationUsageDiagnostics([], 0, 18, 18, 0, [], false), ContractJson.Options),
            InterpretationHash = new string('c', 64),
            ContentHash = new string('d', 64),
            BlobName = $"{workspace:N}/synthetic.csv",
            ActorTenantId = Guid.NewGuid(),
            ActorObjectId = Guid.NewGuid(),
            CorrelationId = "synthetic"
        };
        var duplicate = Guid.NewGuid().ToString();
        await using (var db = app.CreateUnscopedContext())
        {
            db.ApplicationUsageSnapshots.Add(snapshot);
            db.ApplicationUsageRows.AddRange(Enumerable.Range(1, 18).Select(line => new ApplicationUsageRow
            {
                WorkspaceId = workspace,
                SnapshotId = snapshot.Id,
                Line = line,
                AppId = line <= 2 ? duplicate : line == 3 ? null : Guid.NewGuid().ToString(),
                AppDisplayName = $"Synthetic {line}",
                IdentifiableUsers = line == 4 ? null : line,
                SuccessfulEvents = line == 5 ? null : line * 10
            }));
            await db.SaveChangesAsync(TestContext.Current.CancellationToken);
        }
        using var scope = app.Services.CreateScope();
        scope.ServiceProvider.GetRequiredService<IHttpContextAccessor>().HttpContext = new DefaultHttpContext
        {
            RequestServices = scope.ServiceProvider,
            User = new ClaimsPrincipal(new ClaimsIdentity(
            [
                new Claim("tid", DevelopmentAuthenticationHandler.SyntheticTenant.ToString()),
                new Claim("oid", DevelopmentAuthenticationHandler.Personas["reader"].ToString()),
                new Claim(ClaimTypes.Name, "reader")
            ], DevelopmentAuthenticationHandler.SchemeName))
        };
        var service = scope.ServiceProvider.GetRequiredService<ApplicationUsageService>();
        var ranks = await service.RankingAsync(project, snapshot.Id, ApplicationUsageMetric.SuccessfulEvents, TestContext.Current.CancellationToken);
        ranks.Select(x => x.Count).ShouldBe(Enumerable.Range(9, 10).Reverse().Select(x => (long)x * 10));
        ranks.ShouldNotContain(x => x.AppId == duplicate);
        (await service.RowsAsync(project, snapshot.Id, new(), duplicate, TestContext.Current.CancellationToken)).TotalCount.ShouldBe(2);
        await Should.ThrowAsync<ArgumentException>(() => service.RankingAsync(project, snapshot.Id, ApplicationUsageMetric.MixedEvents));
    }

    [Fact]
    public async Task EveryDiscoveryBoundaryRejectsOtherWorkspaceAndReaderMutations()
    {
        await using var app = new FoundationApplication();
        var (alpha, beta) = await app.SeedAsync();
        var environment = await SeedEnvironmentAsync(app, alpha);
        using var manager = await app.CreatePersonaClientAsync("manager");
        using var reader = await app.CreatePersonaClientAsync("reader");
        var input = new ScriptInput(Guid.NewGuid(), new("domain", "example.test"), ["ad.users"], null);
        foreach (var (client, project) in new[] { (manager, beta), (reader, alpha) })
        {
            var root = $"/api/projects/{project}/discovery";
            (await client.PostAsJsonAsync($"{root}/{environment}/requests", input, TestContext.Current.CancellationToken)).StatusCode.ShouldBe(HttpStatusCode.Forbidden);
            (await client.PostAsJsonAsync($"{root}/{environment}/connection", new ConnectionInput("Synthetic"), TestContext.Current.CancellationToken)).StatusCode.ShouldBe(HttpStatusCode.Forbidden);
            (await client.PostAsJsonAsync($"{root}/{environment}/graph", new GraphInput(Guid.NewGuid(), Guid.NewGuid(), new("tenant", "synthetic"), ["entra.users"]),
                TestContext.Current.CancellationToken)).StatusCode.ShouldBe(HttpStatusCode.Forbidden);
            (await client.PostAsync($"{root}/{environment}/upload", new ByteArrayContent([1, 2]), TestContext.Current.CancellationToken)).StatusCode.ShouldBe(HttpStatusCode.Forbidden);
            (await client.PostAsync($"{root}/{environment}/reports/m365.mailboxUsageDetail/1.0.0?scopeKind=tenant&scopeValue=x&attested=true",
                new ByteArrayContent([1, 2]), TestContext.Current.CancellationToken)).StatusCode.ShouldBe(HttpStatusCode.Forbidden);
            (await client.PostAsync($"{root}/runs/{Guid.NewGuid()}/confirm", null, TestContext.Current.CancellationToken)).StatusCode.ShouldBe(HttpStatusCode.Forbidden);
            foreach (var action in new[] { "cancel", "retry" })
            {
                (await client.PostAsync($"{root}/jobs/{Guid.NewGuid()}/{action}", null, TestContext.Current.CancellationToken)).StatusCode.ShouldBe(HttpStatusCode.Forbidden);
            }
        }
        foreach (var path in new[]
        {
            $"{environment}/runs", $"{environment}/requests", $"{environment}/coverage", $"{environment}/connection", "jobs",
            $"runs/{Guid.NewGuid()}/preview", $"runs/{Guid.NewGuid()}/download",
            $"requests/{Guid.NewGuid()}/parameters", $"requests/{Guid.NewGuid()}/bundle"
        })
        {
            (await manager.GetAsync($"/api/projects/{beta}/discovery/{path}", TestContext.Current.CancellationToken)).StatusCode.ShouldBe(HttpStatusCode.Forbidden);
        }
        using var admin = await app.CreatePersonaClientAsync("platform-admin");
        (await admin.GetAsync($"/api/projects/{alpha}/discovery/{environment}/coverage", TestContext.Current.CancellationToken)).StatusCode.ShouldBe(HttpStatusCode.Forbidden);
    }

    [Fact]
    public async Task CurrentScriptBundlesAreVersionedAndRequireAccessToTheirEnvironment()
    {
        await using var app = new FoundationApplication();
        var (alpha, beta) = await app.SeedAsync();
        var environment = await SeedEnvironmentAsync(app, alpha);
        var tenant = await SeedTenantAsync(app, alpha, Guid.NewGuid().ToString());
        using var manager = await app.CreatePersonaClientAsync("manager");
        using var reader = await app.CreatePersonaClientAsync("reader");
        var path = $"/api/projects/{alpha}/discovery/{environment}/scripts/clarity.ad/bundle";
        foreach (var client in new[] { manager, reader })
        {
            using var response = await client.GetAsync(path, TestContext.Current.CancellationToken);
            response.StatusCode.ShouldBe(HttpStatusCode.OK);
            response.Content.Headers.ContentType!.MediaType.ShouldBe("application/zip");
            response.Content.Headers.ContentDisposition!.ToString().ShouldContain("Clarity.Discovery.AD.1.0.0.zip");
            (await response.Content.ReadAsByteArrayAsync(TestContext.Current.CancellationToken)).ShouldBe(ScriptBundle.BuildAd());
        }

        (await manager.GetAsync($"/api/projects/{beta}/discovery/{environment}/scripts/clarity.ad/bundle", TestContext.Current.CancellationToken))
            .StatusCode.ShouldBe(HttpStatusCode.Forbidden);
        (await manager.GetAsync($"/api/projects/{alpha}/discovery/{Guid.NewGuid()}/scripts/clarity.ad/bundle", TestContext.Current.CancellationToken))
            .StatusCode.ShouldBe(HttpStatusCode.Forbidden);
        (await manager.GetAsync($"/api/projects/{alpha}/discovery/{tenant}/scripts/clarity.ad/bundle", TestContext.Current.CancellationToken))
            .StatusCode.ShouldBe(HttpStatusCode.BadRequest);

        await using var db = app.CreateUnscopedContext();
        (await db.AuditEvents.CountAsync(x => x.Action == "ScriptBundleDownloaded", TestContext.Current.CancellationToken)).ShouldBe(2);
    }

    [Fact]
    public async Task GraphSetupBundleRequiresTenantAccessAndIsAuditedForReadersAndManagers()
    {
        await using var app = new FoundationApplication();
        var (alpha, beta) = await app.SeedAsync();
        var tenant = await SeedTenantAsync(app, alpha, Guid.NewGuid().ToString());
        using var manager = await app.CreatePersonaClientAsync("manager");
        using var reader = await app.CreatePersonaClientAsync("reader");
        using var admin = await app.CreatePersonaClientAsync("platform-admin");
        var path = $"/api/projects/{alpha}/discovery/{tenant}/graph/setup/bundle";
        foreach (var client in new[] { manager, reader })
        {
            using var response = await client.GetAsync(path, TestContext.Current.CancellationToken);
            response.StatusCode.ShouldBe(HttpStatusCode.OK);
            response.Headers.CacheControl!.NoStore.ShouldBeTrue();
            response.Content.Headers.ContentType!.MediaType.ShouldBe("application/zip");
            response.Content.Headers.ContentDisposition!.ToString().ShouldContain("Clarity.Graph.Setup.1.0.0.zip");
            (await response.Content.ReadAsByteArrayAsync(TestContext.Current.CancellationToken)).ShouldBe(ScriptBundle.BuildGraphSetup().Content);
        }
        (await admin.GetAsync(path, TestContext.Current.CancellationToken)).StatusCode.ShouldBe(HttpStatusCode.Forbidden);
        (await manager.GetAsync($"/api/projects/{beta}/discovery/{tenant}/graph/setup/bundle", TestContext.Current.CancellationToken))
            .StatusCode.ShouldBe(HttpStatusCode.Forbidden);
        var page = WebUtility.HtmlDecode(await manager.GetStringAsync($"/projects/{alpha}/discovery", TestContext.Current.CancellationToken));
        page.ShouldContain("Préparer l’application de collecte");
        page.ShouldContain("Télécharger le kit Graph 1.0.0");
        page.ShouldContain("Initialize-ClarityCollector.ps1");
        page.ShouldContain("Set-ClarityClientAccess.ps1");
        page.ShouldContain("Organization.Read.All");
        var forest = await SeedEnvironmentAsync(app, alpha);
        (await manager.GetAsync($"/api/projects/{alpha}/discovery/{forest}/graph/setup/bundle", TestContext.Current.CancellationToken))
            .StatusCode.ShouldBe(HttpStatusCode.BadRequest);
        await using var db = app.CreateUnscopedContext();
        (await db.AuditEvents.CountAsync(x => x.Action == "GraphSetupBundleDownloaded", TestContext.Current.CancellationToken)).ShouldBe(2);
    }

    [Fact]
    public async Task ApplicationUsageQueryDownloadRequiresTenantMembershipAndIsAudited()
    {
        await using var app = new FoundationApplication();
        var (alpha, beta) = await app.SeedAsync();
        var tenant = await SeedTenantAsync(app, alpha, Guid.NewGuid().ToString());
        var forest = await SeedEnvironmentAsync(app, alpha);
        using var manager = await app.CreatePersonaClientAsync("manager");
        using var reader = await app.CreatePersonaClientAsync("reader");
        using var admin = await app.CreatePersonaClientAsync("platform-admin");
        var path = $"/api/projects/{alpha}/discovery/{tenant}/application-usage/query";
        foreach (var client in new[] { manager, reader })
        {
            using var response = await client.GetAsync(path, TestContext.Current.CancellationToken);
            response.StatusCode.ShouldBe(HttpStatusCode.OK);
            response.Headers.CacheControl!.NoStore.ShouldBeTrue();
            response.Content.Headers.ContentType!.MediaType.ShouldBe("text/plain");
            response.Content.Headers.ContentDisposition!.ToString().ShouldContain("Clarity.ApplicationSignins.2.0.0.kql");
            (await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken)).ShouldBe(ScriptBundle.ApplicationUsageQuery());
        }
        (await admin.GetAsync(path, TestContext.Current.CancellationToken)).StatusCode.ShouldBe(HttpStatusCode.Forbidden);
        (await manager.GetAsync($"/api/projects/{beta}/discovery/{tenant}/application-usage/query", TestContext.Current.CancellationToken))
            .StatusCode.ShouldBe(HttpStatusCode.Forbidden);
        (await manager.GetAsync($"/api/projects/{alpha}/discovery/{forest}/application-usage/query", TestContext.Current.CancellationToken))
            .StatusCode.ShouldBe(HttpStatusCode.BadRequest);
        (await manager.GetAsync($"/api/projects/{alpha}/discovery/application-usage/{Guid.NewGuid()}/download", TestContext.Current.CancellationToken))
            .StatusCode.ShouldBe(HttpStatusCode.Forbidden);
        await using var db = app.CreateUnscopedContext();
        (await db.AuditEvents.CountAsync(x => x.Action == "ApplicationUsageQueryDownloaded", TestContext.Current.CancellationToken)).ShouldBe(2);
    }

    [Fact]
    public async Task ApplicationUsageResolutionCountsAllRowsAndMatchesOnlyCurrentSameTenantIdentities()
    {
        await using var app = new FoundationApplication(discoveryStorage: true);
        var (project, _) = await app.SeedAsync();
        var tenant = Guid.NewGuid();
        var environment = await SeedTenantAsync(app, project, tenant.ToString());
        var otherEnvironment = await SeedTenantAsync(app, project, Guid.NewGuid().ToString());
        var workspace = DevelopmentAuthenticationHandler.AlphaWorkspace;
        var context = new ApplicationUsageContext(ApplicationUsageFormat.Legacy, tenant,
            new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero), new(2026, 2, 1, 0, 0, 0, TimeSpan.Zero),
            new(2026, 2, 2, 0, 0, 0, TimeSpan.Zero), "", [], 100, false, true);
        var paired = Guid.NewGuid().ToString();
        var ambiguous = Guid.NewGuid().ToString();
        var foreign = Guid.NewGuid().ToString();
        var snapshot = new ApplicationUsageSnapshot
        {
            WorkspaceId = workspace,
            ProjectId = project,
            EnvironmentId = environment,
            ContextJson = JsonSerializer.Serialize(context, ContractJson.Options),
            DiagnosticsJson = JsonSerializer.Serialize(new ApplicationUsageDiagnostics([], 0, 25, 25, 0, [], false), ContractJson.Options),
            InterpretationHash = new string('a', 64),
            ContentHash = new string('b', 64),
            BlobName = $"{workspace:N}/synthetic.csv",
            ActorTenantId = DevelopmentAuthenticationHandler.SyntheticTenant,
            ActorObjectId = DevelopmentAuthenticationHandler.Personas["manager"],
            CorrelationId = "synthetic"
        };
        await using (var db = app.CreateUnscopedContext())
        {
            db.ApplicationUsageSnapshots.Add(snapshot);
            db.ApplicationUsageRows.AddRange(Enumerable.Range(1, 25).Select(line => new ApplicationUsageRow
            {
                WorkspaceId = workspace,
                SnapshotId = snapshot.Id,
                Line = line,
                AppId = line <= 2 ? paired : line == 3 ? ambiguous : line == 4 ? foreign : Guid.NewGuid().ToString(),
                AppDisplayName = line == 25 ? "Last synthetic application" : $"Synthetic application {line}",
                MixedEvents = line,
                IdentifiableUsers = 1
            }));
            AddKey(environment, paired, "application");
            AddKey(environment, paired, "servicePrincipal");
            AddKey(environment, ambiguous, "application");
            AddKey(environment, ambiguous, "application");
            AddKey(otherEnvironment, foreign, "application");
            await db.SaveChangesAsync(TestContext.Current.CancellationToken);

            void AddKey(Guid env, string appId, string type)
            {
                var item = new InventoryObject { WorkspaceId = workspace, EnvironmentId = env, Type = type, Presence = InventoryPresence.Observed };
                db.InventoryObjects.Add(item);
                db.AlternateKeyPeriods.Add(new AlternateKeyPeriod
                {
                    WorkspaceId = workspace,
                    EnvironmentId = env,
                    ObjectId = item.Id,
                    ObservationId = Guid.NewGuid(),
                    Namespace = "appId",
                    Type = type,
                    OriginalValue = appId,
                    NormalizedValue = appId
                });
            }
        }

        using var serviceScope = app.Services.CreateScope();
        var accessor = serviceScope.ServiceProvider.GetRequiredService<IHttpContextAccessor>();
        accessor.HttpContext = new DefaultHttpContext
        {
            RequestServices = serviceScope.ServiceProvider,
            User = new ClaimsPrincipal(new ClaimsIdentity(
            [
                new Claim("tid", DevelopmentAuthenticationHandler.SyntheticTenant.ToString()),
                new Claim("oid", DevelopmentAuthenticationHandler.Personas["reader"].ToString()),
                new Claim(ClaimTypes.Name, "reader")
            ], DevelopmentAuthenticationHandler.SchemeName))
        };
        var service = serviceScope.ServiceProvider.GetRequiredService<ApplicationUsageService>();
        var preview = await service.PreviewAsync(project, snapshot.Id, TestContext.Current.CancellationToken);
        preview.Resolution.ShouldBe(new ApplicationUsageResolutionCounts(2, 22, 1));
        preview.Rows.Count.ShouldBe(20);
        preview.Rows[0].RegistrationId.ShouldNotBeNull();
        preview.Rows[0].ServicePrincipalId.ShouldNotBeNull();
        preview.Rows[2].Match.ShouldBe(ApplicationUsageMatch.Ambiguous);
        preview.Rows[3].Match.ShouldBe(ApplicationUsageMatch.Unresolved);
        var lastPage = await service.RowsAsync(project, snapshot.Id, new(20, 20), TestContext.Current.CancellationToken);
        lastPage.TotalCount.ShouldBe(25);
        lastPage.Items.Count.ShouldBe(5);
        lastPage.Items[^1].Row.AppDisplayName.ShouldBe("Last synthetic application");
        var searched = await service.RowsAsync(project, snapshot.Id, new(Search: "Last synthetic"), TestContext.Current.CancellationToken);
        searched.TotalCount.ShouldBe(1);
        searched.Items.Single().Row.Line.ShouldBe(25);
        var ranks = await service.RankingAsync(project, snapshot.Id, ApplicationUsageMetric.MixedEvents, TestContext.Current.CancellationToken);
        ranks.Count.ShouldBe(10);
        ranks.Select(x => x.Count).ShouldBe(Enumerable.Range(16, 10).Reverse().Select(x => (long)x));
        ranks.ShouldNotContain(x => x.AppId == paired);
        var filtered = await service.RowsAsync(project, snapshot.Id, new(), paired, TestContext.Current.CancellationToken);
        filtered.TotalCount.ShouldBe(2);
        filtered.Items.ShouldAllBe(x => x.Row.AppId == paired);
        await Should.ThrowAsync<ArgumentException>(() => service.RankingAsync(project, snapshot.Id, ApplicationUsageMetric.SuccessfulEvents));
        await Should.ThrowAsync<ArgumentException>(() => service.RowsAsync(project, snapshot.Id, new(), "not-an-app-id"));
        await Should.ThrowAsync<AccessDeniedException>(() => service.RankingAsync(Guid.NewGuid(), snapshot.Id, ApplicationUsageMetric.Users));
        await Should.ThrowAsync<AccessDeniedException>(() => service.ConfirmAsync(project, snapshot.Id));
    }

    [Fact]
    public async Task FrenchDiscoveryScreensShowRealActionsAndUnknownCoverageWithoutInventingData()
    {
        await using var app = new FoundationApplication();
        var (alpha, _) = await app.SeedAsync();
        await SeedEnvironmentAsync(app, alpha);
        using var client = await app.CreatePersonaClientAsync("manager");
        var collections = WebUtility.HtmlDecode(await client.GetStringAsync($"/projects/{alpha}/discovery?view=Collections", TestContext.Current.CancellationToken));
        collections.ShouldContain("Connexions");
        collections.ShouldContain("Créer une demande de script AD");
        collections.ShouldContain("Télécharger le ZIP du script AD 1.0.0");
        collections.ShouldContain("Demandes de scripts");
        collections.ShouldContain("Historique des résultats");
        collections.ShouldContain("Faites configurer SQL et le stockage Blob privé");
        collections.ShouldNotContain("Aucune collecte ni import n'est encore lancé");
        collections.ShouldNotContain("Importer un rapport administratif");
        var coverage = WebUtility.HtmlDecode(await client.GetStringAsync($"/projects/{alpha}/discovery?view=Coverage", TestContext.Current.CancellationToken));
        coverage.ShouldContain("AD · unités d'organisation");
        coverage.ShouldContain("Synthèse par famille");
        coverage.ShouldContain("Synthèse de la couverture par famille");
        coverage.ShouldContain("Inconnu · à collecter");
        coverage.ShouldContain("0 confirmé signifie une lecture complète");
        using var noToken = app.CreateClient();
        (await noToken.PostAsJsonAsync($"/api/projects/{alpha}/discovery/{Guid.NewGuid()}/requests",
            new ScriptInput(Guid.NewGuid(), new("domain", "example.test"), ["ad.users"], null), TestContext.Current.CancellationToken))
            .StatusCode.ShouldBe(HttpStatusCode.BadRequest);
    }

    [Fact]
    [Trait("Recette", "R04")]
    public async Task SqlSeparateMachineJourneyDownloadsUploadsPreviewsConfirmsAndPreservesCoverage()
    {
        if (string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("CLARITY_TEST_SQL")))
        {
            Assert.Skip("SQL integration test skipped: set CLARITY_TEST_SQL to a disposable SQL Server (provided by CI).");
        }
        await using var app = new FoundationApplication(sql: true, discoveryStorage: true);
        var (alpha, _) = await app.SeedAsync();
        var environment = await SeedEnvironmentAsync(app, alpha);
        using var requester = await app.CreatePersonaClientAsync("manager");
        var root = $"/api/projects/{alpha}/discovery";
        var requestId = Guid.NewGuid();
        var request = await requester.PostAsJsonAsync($"{root}/{environment}/requests",
            new ScriptInput(requestId, new("domain", "example.test"), ["ad.users"], null), TestContext.Current.CancellationToken);
        request.StatusCode.ShouldBe(HttpStatusCode.OK);
        (await requester.GetByteArrayAsync($"{root}/requests/{requestId}/bundle", TestContext.Current.CancellationToken)).ShouldBe(ScriptBundle.BuildAd());
        var parameters = await requester.GetFromJsonAsync<ScriptParameters>($"{root}/requests/{requestId}/parameters", TestContext.Current.CancellationToken);
        parameters!.RequestId.ShouldBe(requestId);
        var date = DateTimeOffset.UtcNow;
        var package = new DiscoveryPackage(new PackageManifest("1.0", Guid.NewGuid(), "clarity.ad", "1.0.0", "AdForest", "forest.example.test",
            parameters.Scope, date, date, new Dictionary<string, string>(), "Synthetic separate machine", requestId),
            [new("ad.users", "user", "ad.objectGUID", "synthetic-user", date,
                new Dictionary<string, JsonElement> { ["displayName"] = JsonSerializer.SerializeToElement("Synthetic") })], [],
            [new("ad.users", "ad.users", CoverageStatus.Complete, parameters.Scope, ["displayName"], [], 1, 0, [], [])]);
        using var zip = new MemoryStream();
        await PackageZipWriter.WriteAsync(package, zip, TestContext.Current.CancellationToken);
        using var otherMachine = await app.CreatePersonaClientAsync("consultant");
        var upload = await otherMachine.PostAsync($"{root}/{environment}/upload", new ByteArrayContent(zip.ToArray()), TestContext.Current.CancellationToken);
        upload.StatusCode.ShouldBe(HttpStatusCode.OK);
        var runId = await upload.Content.ReadFromJsonAsync<Guid>(TestContext.Current.CancellationToken);
        var preview = await otherMachine.GetFromJsonAsync<PreviewView>($"{root}/runs/{runId}/preview", TestContext.Current.CancellationToken);
        preview!.NewObjects.ShouldBe(1);
        await using (var db = app.CreateUnscopedContext()) { (await db.ObjectObservations.CountAsync(TestContext.Current.CancellationToken)).ShouldBe(0); }
        (await otherMachine.PostAsync($"{root}/runs/{runId}/confirm", null, TestContext.Current.CancellationToken)).StatusCode.ShouldBe(HttpStatusCode.OK);
        string connection;
        await using (var db = app.CreateUnscopedContext()) { connection = db.Database.GetConnectionString()!; }
        var store = app.Services.GetRequiredService<IArtifactStore>();
        var processor = new CollectionJobProcessor(new SqlJobQueue(connection, TimeProvider.System),
            [new ImportJobHandler(store, new(new(), new()), new(), DiscoveryCatalog.Load(), new())], NullLogger<CollectionJobProcessor>.Instance);
        await processor.ProcessOneAsync(TestContext.Current.CancellationToken);
        var coverage = await otherMachine.GetFromJsonAsync<PageResult<CoverageView>>($"{root}/{environment}/coverage", TestContext.Current.CancellationToken);
        coverage!.Items.ShouldHaveSingleItem().LastValidRunId.ShouldBe(runId);
        coverage.Items[0].ObjectCount.ShouldBe(1);
        var lastValid = coverage.Items[0].LastValidAtUtc;
        var failed = package with
        {
            Manifest = package.Manifest with { RunId = Guid.NewGuid(), RequestId = null, StartedAtUtc = date.AddMinutes(1), CompletedAtUtc = date.AddMinutes(1) },
            Objects = [],
            Results = [package.Results[0] with { Status = CoverageStatus.Failed, ObjectCount = null, RelationshipCount = null, Errors = [new("MissingRead", "Synthetic missing read permission.")] }]
        };
        using var failedZip = new MemoryStream();
        await PackageZipWriter.WriteAsync(failed, failedZip, TestContext.Current.CancellationToken);
        var failedUpload = await otherMachine.PostAsync($"{root}/{environment}/upload", new ByteArrayContent(failedZip.ToArray()), TestContext.Current.CancellationToken);
        var failedId = await failedUpload.Content.ReadFromJsonAsync<Guid>(TestContext.Current.CancellationToken);
        coverage = await otherMachine.GetFromJsonAsync<PageResult<CoverageView>>($"{root}/{environment}/coverage", TestContext.Current.CancellationToken);
        coverage!.Items[0].Coverage.ShouldBeNull();
        coverage.Items[0].LastValidAtUtc.ShouldBe(lastValid);
        await AssertDirectoryInventoryAsync(package.Manifest.CompletedAtUtc, "0");
        (await otherMachine.PostAsync($"{root}/runs/{failedId}/confirm", null, TestContext.Current.CancellationToken)).StatusCode.ShouldBe(HttpStatusCode.OK);
        await processor.ProcessOneAsync(TestContext.Current.CancellationToken);
        coverage = await otherMachine.GetFromJsonAsync<PageResult<CoverageView>>($"{root}/{environment}/coverage", TestContext.Current.CancellationToken);
        coverage!.Items[0].Coverage.ShouldBe(CoverageStatus.Failed);
        coverage.Items[0].LastValidAtUtc.ShouldBe(lastValid);
        await AssertDirectoryInventoryAsync(failed.Manifest.CompletedAtUtc, "1");
        (await otherMachine.GetByteArrayAsync($"{root}/runs/{runId}/download", TestContext.Current.CancellationToken)).ShouldBe(zip.ToArray());
        await using var check = app.CreateUnscopedContext();
        (await check.ObjectObservations.CountAsync(TestContext.Current.CancellationToken)).ShouldBe(1);
        (await check.CollectionRequests.SingleAsync(TestContext.Current.CancellationToken)).State.ShouldBe(CollectionRequestState.Integrated);
        var overview = WebUtility.HtmlDecode(await otherMachine.GetStringAsync($"/projects/{alpha}/overview", TestContext.Current.CancellationToken));
        overview.ShouldContain("population=true");
        overview.ShouldContain("Unités de licence activées connues");
        overview.ShouldContain("Dernier résultat publié");
        var id = (await check.InventoryObjects.SingleAsync(TestContext.Current.CancellationToken)).Id;
        var inventory = WebUtility.HtmlDecode(await otherMachine.GetStringAsync($"/projects/{alpha}/inventory?population=true&object={id}", TestContext.Current.CancellationToken));
        inventory.ShouldContain("Identifiant interne de la fiche");
        inventory.ShouldContain("synthetic-user");
        inventory.ShouldContain("Historique des observations");
        var queue = WebUtility.HtmlDecode(await otherMachine.GetStringAsync($"/projects/{alpha}/inventory?view=Mappings", TestContext.Current.CancellationToken));
        queue.ShouldContain("Prévisualiser la validation");

        async Task AssertDirectoryInventoryAsync(DateTimeOffset observedAt, string sectionsToVerify)
        {
            var directory = new AngleSharp.Html.Parser.HtmlParser().ParseDocument(await otherMachine.GetStringAsync(
                $"/clients/{DevelopmentAuthenticationHandler.AlphaWorkspace}/projects", TestContext.Current.CancellationToken));
            var projectRow = directory.QuerySelectorAll("tbody tr").Single(row => row.TextContent.Contains("Alpha audit", StringComparison.Ordinal));
            var cells = projectRow.QuerySelectorAll("td");
            cells[3].TextContent.Trim().ShouldBe(observedAt.ToString("u"));
            cells[4].TextContent.Trim().ShouldBe(sectionsToVerify);
        }
    }

    [Fact]
    public async Task PreviewNeverSerializesPrivateGraphContinuations()
    {
        await using var app = new FoundationApplication();
        var (alpha, _) = await app.SeedAsync();
        var id = await SeedEnvironmentAsync(app, alpha);
        var scope = new CollectionScope("domain", "example.test");
        await using var db = app.CreateUnscopedContext();
        db.CollectionRuns.Add(new CollectionRun
        {
            WorkspaceId = DevelopmentAuthenticationHandler.AlphaWorkspace,
            ProjectId = alpha,
            EnvironmentId = id,
            ExternalRunId = Guid.NewGuid(),
            ProducerId = "clarity.graph.entra",
            ProducerVersion = "1.0.0",
            ScopeJson = DiscoveryScope.Serialize(scope),
            ScopeHash = DiscoveryScope.Hash(scope),
            ContentHash = new string('0', 64),
            ManifestJson = "{}",
            ContinuationJson = "private-delta-marker",
            CorrelationId = "synthetic"
        });
        await db.SaveChangesAsync(TestContext.Current.CancellationToken);
        using var reader = await app.CreatePersonaClientAsync("reader");
        var json = await reader.GetStringAsync($"/api/projects/{alpha}/discovery/{id}/runs", TestContext.Current.CancellationToken);
        json.ShouldNotContain("private-delta-marker");
        json.ShouldNotContain("continuationJson");
    }

    [Fact]
    public async Task FrenchReportCardOffersOnlySupportedTenantProfilesWithTheirColumnsAndDeclaredLimits()
    {
        await using var app = new FoundationApplication();
        var (alpha, _) = await app.SeedAsync();
        await SeedTenantAsync(app, alpha, Guid.NewGuid().ToString());
        using var client = await app.CreatePersonaClientAsync("manager");
        var page = WebUtility.HtmlDecode(await client.GetStringAsync($"/projects/{alpha}/discovery?view=Collections", TestContext.Current.CancellationToken));
        page.ShouldContain("Importer un rapport administratif");
        page.ShouldContain("Profil d'import");
        page.ShouldContain("Microsoft 365 · détail d'utilisation des boîtes aux lettres · v1.0.0");
        page.ShouldContain("Microsoft 365 · détail d'utilisation des comptes OneDrive · v1.0.0");
        page.ShouldContain("Microsoft 365 · détail d'utilisation des sites SharePoint · v1.0.0");
        page.ShouldContain("Colonnes obligatoires");
        page.ShouldContain("Report Refresh Date");
        page.ShouldContain("User Principal Name → m365report.upn");
        page.ShouldContain("Couverture déclarée et limites");
        page.ShouldContain("une ligne absente ne prouve ni suppression ni inexistence");
        page.ShouldContain("Faites configurer SQL et le stockage Blob privé");
        page.ShouldNotContain("Je confirme que ce rapport provient de ce tenant");
    }

    [Fact]
    public async Task SqlReportJourneyStreamsPreviewsConfirmsAndPublishesAPartialReportThroughTheHttpBoundary()
    {
        if (string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("CLARITY_TEST_SQL")))
        {
            Assert.Skip("SQL integration test skipped: set CLARITY_TEST_SQL to a disposable SQL Server (provided by CI).");
        }
        await using var app = new FoundationApplication(sql: true, discoveryStorage: true);
        var (alpha, _) = await app.SeedAsync();
        var tenant = Guid.NewGuid().ToString();
        var environment = await SeedTenantAsync(app, alpha, tenant);
        using var consultant = await app.CreatePersonaClientAsync("consultant");
        var page = WebUtility.HtmlDecode(await consultant.GetStringAsync($"/projects/{alpha}/discovery?view=Collections", TestContext.Current.CancellationToken));
        page.ShouldContain("Je confirme que ce rapport provient de ce tenant");
        var root = $"/api/projects/{alpha}/discovery";
        var report = $"{root}/{environment}/reports/m365.mailboxUsageDetail/1.0.0?scopeKind=tenant&scopeValue={tenant}";
        var csv = System.Text.Encoding.UTF8.GetBytes(string.Join("\r\n", MailboxHeader,
            "2026-05-31,adele.vance@contoso.example,Adele Vance,False,,2021-03-04,2026-05-30,1520,2147483648,105226698752,106300440576,107374182400,42,10485760,32212254720,True,7",
            "2026-05-31,lee.gu@contoso.example,Lee Gu,False,,2020-02-02,2026-05-28,10,12 MB,105226698752,106300440576,107374182400,1,1024,32212254720,False,7", ""));

        var refused = await consultant.PostAsync($"{report}&attested=false", new ByteArrayContent(csv), TestContext.Current.CancellationToken);
        refused.StatusCode.ShouldBe(HttpStatusCode.BadRequest);
        var problem = await refused.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);
        problem.ShouldNotContain(DevelopmentAuthenticationHandler.AlphaWorkspace.ToString("N"));
        problem.ShouldNotContain("adele.vance", Case.Insensitive);

        var upload = await consultant.PostAsync($"{report}&attested=true", new ByteArrayContent(csv), TestContext.Current.CancellationToken);
        upload.StatusCode.ShouldBe(HttpStatusCode.OK);
        var runId = await upload.Content.ReadFromJsonAsync<Guid>(TestContext.Current.CancellationToken);
        var preview = await consultant.GetFromJsonAsync<PreviewView>($"{root}/runs/{runId}/preview", TestContext.Current.CancellationToken);
        preview!.Run.ProducerId.ShouldBe("report.m365.mailboxUsageDetail");
        preview.Report!.ProfileVersion.ShouldBe("1.0.0");
        preview.Report.UsableRows.ShouldBe(1);
        preview.Report.RejectedRows.ShouldBe(1);
        preview.Report.Issues.ShouldHaveSingleItem().ShouldBe(new ReportRowIssue(3, "Storage Used (Byte)", "InvalidBytes"));
        preview.Sections.ShouldHaveSingleItem().Status.ShouldBe(CoverageStatus.Partial);
        preview.Objects.ShouldHaveSingleItem().ExternalId.ShouldBe("adele.vance@contoso.example");
        await using (var db = app.CreateUnscopedContext()) { (await db.ObjectObservations.CountAsync(TestContext.Current.CancellationToken)).ShouldBe(0); }

        (await consultant.PostAsync($"{root}/runs/{runId}/confirm", null, TestContext.Current.CancellationToken)).StatusCode.ShouldBe(HttpStatusCode.OK);
        string connection;
        await using (var db = app.CreateUnscopedContext()) { connection = db.Database.GetConnectionString()!; }
        var store = app.Services.GetRequiredService<IArtifactStore>();
        var processor = new CollectionJobProcessor(new SqlJobQueue(connection, TimeProvider.System),
            [new ImportJobHandler(store, new(new(), new()), new(), DiscoveryCatalog.Load(), new())], NullLogger<CollectionJobProcessor>.Instance);
        (await processor.ProcessOneAsync(TestContext.Current.CancellationToken)).ShouldBeTrue();
        var coverage = await consultant.GetFromJsonAsync<PageResult<CoverageView>>($"{root}/{environment}/coverage", TestContext.Current.CancellationToken);
        var section = coverage!.Items.ShouldHaveSingleItem();
        section.CapabilityId.ShouldBe("exchange.mailboxUsage");
        section.Coverage.ShouldBe(CoverageStatus.Partial);
        section.ObjectCount.ShouldBe(1);
        (await consultant.GetByteArrayAsync($"{root}/runs/{runId}/download", TestContext.Current.CancellationToken)).ShouldBe(csv);
        await using var check = app.CreateUnscopedContext();
        var mailbox = await check.InventoryObjects.SingleAsync(TestContext.Current.CancellationToken);
        mailbox.LastObservedAtUtc.ShouldBe(new DateTimeOffset(2026, 5, 31, 0, 0, 0, TimeSpan.Zero));
        var sheet = WebUtility.HtmlDecode(await consultant.GetStringAsync($"/projects/{alpha}/inventory?object={mailbox.Id}", TestContext.Current.CancellationToken));
        sheet.ShouldContain("adele.vance@contoso.example");
        sheet.ShouldContain("Historique des observations");
    }

    internal const string MailboxHeader = "Report Refresh Date,User Principal Name,Display Name,Is Deleted,Deleted Date,Created Date,Last Activity Date,"
        + "Item Count,Storage Used (Byte),Issue Warning Quota (Byte),Prohibit Send Quota (Byte),Prohibit Send/Receive Quota (Byte),"
        + "Deleted Item Count,Deleted Item Size (Byte),Deleted Item Quota (Byte),Has Archive,Report Period";

    private static async Task<Guid> SeedTenantAsync(FoundationApplication app, Guid project, string tenant)
    {
        await using var db = app.CreateUnscopedContext();
        var environment = new ProjectEnvironment
        {
            WorkspaceId = DevelopmentAuthenticationHandler.AlphaWorkspace,
            ProjectId = project,
            Kind = EnvironmentKind.M365Tenant,
            ExternalId = tenant
        };
        db.Environments.Add(environment);
        await db.SaveChangesAsync();
        return environment.Id;
    }

    private static async Task<Guid> SeedEnvironmentAsync(FoundationApplication app, Guid project)
    {
        await using var db = app.CreateUnscopedContext();
        var environment = new ProjectEnvironment
        {
            WorkspaceId = DevelopmentAuthenticationHandler.AlphaWorkspace,
            ProjectId = project,
            Kind = EnvironmentKind.AdForest,
            ExternalId = "forest.example.test"
        };
        db.Environments.Add(environment);
        await db.SaveChangesAsync();
        return environment.Id;
    }
}

internal sealed class TestArtifactStore : IArtifactStore
{
    private readonly ConcurrentDictionary<string, byte[]> blobs = new(StringComparer.Ordinal);
    internal int Count => blobs.Count;
    public async Task<StoredArtifact> SaveAsync(Guid workspaceId, Stream source, long maxBytes, CancellationToken cancellationToken)
    {
        using var output = new MemoryStream();
        await source.CopyToAsync(output, cancellationToken);
        var bytes = output.ToArray();
        if (bytes.LongLength > maxBytes) { throw new ContractException("CompressedSizeLimit", "zip"); }
        var name = $"{workspaceId:N}/{Guid.NewGuid():N}.zip";
        blobs[name] = bytes;
        return new(name, Convert.ToHexStringLower(SHA256.HashData(bytes)), bytes.Length);
    }
    public Task<Stream> OpenAsync(Guid workspaceId, string blobName, CancellationToken cancellationToken)
    {
        if (!blobName.StartsWith($"{workspaceId:N}/", StringComparison.Ordinal)) { throw new AccessDeniedException(); }
        return Task.FromResult<Stream>(new MemoryStream(blobs[blobName]));
    }
    public Task DeleteAsync(Guid workspaceId, string blobName, CancellationToken cancellationToken)
    {
        if (!blobName.StartsWith($"{workspaceId:N}/", StringComparison.Ordinal)) { throw new AccessDeniedException(); }
        blobs.TryRemove(blobName, out _);
        return Task.CompletedTask;
    }
    public IAsyncEnumerable<StoredFile> ListAsync(Guid workspaceId, CancellationToken cancellationToken) =>
        blobs.Keys.Where(k => k.StartsWith($"{workspaceId:N}/", StringComparison.Ordinal)).Select(k => new StoredFile(k, DateTimeOffset.UtcNow))
            .ToAsyncEnumerable();
}
