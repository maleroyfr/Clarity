using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Clarity.Contracts;
using Clarity.Core;
using Microsoft.EntityFrameworkCore;
using Shouldly;

namespace Clarity.Infrastructure.Tests;

[Collection("SQL lifecycle")]
public sealed class ApplicationUsageTests
{
    private static readonly Guid Tenant = Guid.Parse("00000000-0000-0000-0000-000000000123");
    private const string App = "00000000-0000-0000-0000-000000000011";
    private static readonly ApplicationUsageContext Context = new(ApplicationUsageFormat.Legacy, Tenant,
        new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero), new(2026, 2, 1, 0, 0, 0, TimeSpan.Zero),
        new(2026, 2, 2, 0, 0, 0, TimeSpan.Zero), "contoso.example", [], 2, false, true);

    [SqlFact]
    public async Task SanitizesBeforeStorageAndStagesIdempotentlyWithoutPublishingInventory()
    {
        await using var fixture = await DiscoveryFixture.CreateAsync();
        var environment = await AddTenantAsync(fixture);
        var store = new MemoryArtifactStore();
        var service = Service(fixture, store);
        var csv = Example();
        var ids = await Task.WhenAll(Enumerable.Range(0, 2).Select(_ => service.StageAsync(fixture.Project.Id, environment.Id,
            Context, new MemoryStream(csv))));
        ids.Distinct().ShouldHaveSingleItem();
        store.Count.ShouldBe(1);
        var preview = await service.PreviewAsync(fixture.Project.Id, ids[0]);
        preview.Snapshot.ConfirmedAtUtc.ShouldBeNull();
        preview.Rows.Single().Match.ShouldBe(ApplicationUsageMatch.Unresolved);
        preview.Rows.Single().Row.MixedEvents.ShouldBe(3);
        preview.Rows.Single().Row.SuccessfulEvents.ShouldBeNull();
        (preview.Diagnostics.DataRows, preview.Diagnostics.UsableRows, preview.Diagnostics.RejectedRows).ShouldBe((1, 1, 0));
        var raw = await service.DownloadAsync(fixture.Project.Id, ids[0]);
        await using var rawContent = raw.Content;
        using var copy = new MemoryStream();
        await rawContent.CopyToAsync(copy);
        var text = Encoding.UTF8.GetString(copy.ToArray());
        text.ShouldNotContain("adele@contoso.example");
        text.ShouldNotContain("DetailUsers");
        preview.Snapshot.ContentHash.ShouldBe(Convert.ToHexStringLower(SHA256.HashData(copy.ToArray())));
        await using var db = await fixture.Factory.CreateDbContextAsync();
        (await db.InventoryObjects.CountAsync()).ShouldBe(0);
        var snapshot = await db.ApplicationUsageSnapshots.SingleAsync();
        snapshot.ContextJson.ShouldNotContain("adele@contoso.example");
        snapshot.DiagnosticsJson.ShouldNotContain("adele@contoso.example");

        await Task.WhenAll(service.ConfirmAsync(fixture.Project.Id, ids[0]), service.ConfirmAsync(fixture.Project.Id, ids[0]));
        var confirmed = await service.PreviewAsync(fixture.Project.Id, ids[0]);
        confirmed.Snapshot.ConfirmedAtUtc.ShouldNotBeNull();
        (await db.AuditEvents.CountAsync(x => x.Action == "ApplicationUsageConfirmed")).ShouldBe(1);
        (await db.InventoryObjects.CountAsync()).ShouldBe(0);
    }

    [SqlFact]
    public async Task UserDetailIsRetainedOnlyWithConsentAndIsIsolatedByWorkspaceAndRole()
    {
        await using var fixture = await DiscoveryFixture.CreateAsync();
        var environment = await AddTenantAsync(fixture);
        var store = new MemoryArtifactStore();
        var service = Service(fixture, store);
        var id = await service.StageAsync(fixture.Project.Id, environment.Id, Context with { RetainUserDetails = true },
            new MemoryStream(Example()));
        var raw = await service.DownloadAsync(fixture.Project.Id, id);
        await using var content = raw.Content;
        using var reader = new StreamReader(content);
        (await reader.ReadToEndAsync()).ShouldContain("adele@contoso.example");

        var other = await fixture.OtherWorkspaceAsync();
        var outsider = new ApplicationUsageService(other.Factory, other.Access, other.Scope, store);
        await Should.ThrowAsync<AccessDeniedException>(() => outsider.PreviewAsync(fixture.Project.Id, id));
        await using (var isolated = await other.Factory.CreateDbContextAsync())
        {
            (await isolated.ApplicationUsageSnapshots.IgnoreQueryFilters().CountAsync()).ShouldBe(0);
            (await isolated.ApplicationUsageRows.IgnoreQueryFilters().CountAsync()).ShouldBe(0);
        }
        await using (var db = await fixture.Factory.CreateDbContextAsync())
        {
            await db.Members.ExecuteUpdateAsync(update => update.SetProperty(x => x.Role, WorkspaceRole.Reader));
        }
        await Should.ThrowAsync<AccessDeniedException>(() => service.ConfirmAsync(fixture.Project.Id, id));
        (await service.PreviewAsync(fixture.Project.Id, id)).Rows.ShouldHaveSingleItem();
    }

    [SqlFact]
    public async Task ConsentedSamplesFilterBeforeTheLimitAndShowOnlyResolvedUserScope()
    {
        await using var fixture = await DiscoveryFixture.CreateAsync();
        var environment = await AddTenantAsync(fixture);
        var ws = fixture.Workspace.Id;
        var includedId = Guid.NewGuid().ToString();
        var excludedId = Guid.NewGuid().ToString();
        var unknownId = Guid.NewGuid().ToString();
        var included = new InventoryObject { WorkspaceId = ws, EnvironmentId = environment.Id, Type = "user", Presence = InventoryPresence.Observed };
        var excluded = new InventoryObject { WorkspaceId = ws, EnvironmentId = environment.Id, Type = "user", Presence = InventoryPresence.Observed };
        await using (var db = await fixture.Factory.CreateDbContextAsync())
        {
            db.InventoryObjects.AddRange(included, excluded);
            db.ExternalKeys.AddRange(Key(included, includedId), Key(excluded, excludedId));
            db.ScopeDecisions.AddRange(Decision(included, ScopeValue.Include, "Wave 1"), Decision(excluded, ScopeValue.Exclude, null));
            await db.SaveChangesAsync();
        }
        var otherApp = Guid.NewGuid().ToString();
        var firstUsers = Enumerable.Repeat(includedId, 51).ToArray();
        var secondUsers = new[] { includedId, excludedId, unknownId };
        var csv = "AppDisplayName,AppId,NombreConnexions,UtilisateursUniques,PremiereConnexion,DerniereConnexion,DetailUsers\r\n"
            + Row(App, firstUsers) + Row(otherApp, secondUsers);
        var service = Service(fixture, new MemoryArtifactStore());
        var snapshot = await service.StageAsync(fixture.Project.Id, environment.Id,
            Context with { RetainUserDetails = true, SampleLimit = 60 }, new MemoryStream(Encoding.UTF8.GetBytes(csv)));
        var all = await service.PreviewAsync(fixture.Project.Id, snapshot);
        all.Samples.Count.ShouldBe(50);
        all.SamplesTruncated.ShouldBeTrue();
        var filtered = await service.PreviewAsync(fixture.Project.Id, snapshot, otherApp);
        filtered.Samples.Count.ShouldBe(3);
        filtered.SamplesTruncated.ShouldBeFalse();
        (filtered.Samples[0].UserObjectId, filtered.Samples[0].Scope, filtered.Samples[0].Wave)
            .ShouldBe((included.Id, ScopeValue.Include, "Wave 1"));
        (filtered.Samples[1].UserObjectId, filtered.Samples[1].Scope, filtered.Samples[1].Wave)
            .ShouldBe((excluded.Id, ScopeValue.Exclude, null));
        filtered.Samples[2].Match.ShouldBe(ApplicationUsageMatch.Unresolved);
        filtered.Samples[2].Scope.ShouldBeNull();
        var aggregate = await service.StageAsync(fixture.Project.Id, environment.Id,
            Context with { SampleLimit = 60 }, new MemoryStream(Encoding.UTF8.GetBytes(csv)));
        (await service.PreviewAsync(fixture.Project.Id, aggregate, otherApp)).Samples.ShouldBeEmpty();

        ExternalKey Key(InventoryObject user, string externalId) => new()
        {
            WorkspaceId = ws,
            EnvironmentId = environment.Id,
            ObjectId = user.Id,
            Namespace = "microsoft.graph",
            Type = "user",
            ExternalId = externalId
        };
        ScopeDecision Decision(InventoryObject user, ScopeValue value, string? wave) => new()
        {
            WorkspaceId = ws,
            ProjectId = fixture.Project.Id,
            EnvironmentId = environment.Id,
            ObjectId = user.Id,
            Value = value,
            Wave = wave,
            Fingerprint = new string('a', 64),
            Revision = 1
        };
        static string Row(string appId, string[] users)
        {
            var json = JsonSerializer.Serialize(users.Select(userId => new { UserId = userId }));
            return $"App,{appId},3,3,2026-01-02T00:00:00Z,2026-01-03T00:00:00Z,\"{json.Replace("\"", "\"\"")}\"\r\n";
        }
    }

    [SqlFact]
    public async Task EmptyExportCanBeConfirmedButWrongTenantAndAllRejectedRowsCannot()
    {
        await using var fixture = await DiscoveryFixture.CreateAsync();
        var environment = await AddTenantAsync(fixture);
        var service = Service(fixture, new MemoryArtifactStore());
        var header = "AppDisplayName,AppId,NombreConnexions,UtilisateursUniques,PremiereConnexion,DerniereConnexion\r\n";
        var empty = await service.StageAsync(fixture.Project.Id, environment.Id, Context, new MemoryStream(Encoding.UTF8.GetBytes(header)));
        await service.ConfirmAsync(fixture.Project.Id, empty);
        (await service.PreviewAsync(fixture.Project.Id, empty)).Snapshot.ConfirmedAtUtc.ShouldNotBeNull();
        var invalid = await service.StageAsync(fixture.Project.Id, environment.Id, Context,
            new MemoryStream(Encoding.UTF8.GetBytes(header + $"App,{App},bad,1,,\r\n")));
        (await Should.ThrowAsync<ContractException>(() => service.ConfirmAsync(fixture.Project.Id, invalid))).Code.ShouldBe("ReportNoUsableRows");
        (await Should.ThrowAsync<ContractException>(() => service.StageAsync(fixture.Project.Id, environment.Id,
            Context with { TenantId = Guid.NewGuid() }, new MemoryStream(Example())))).Code.ShouldBe("UsageEnvironmentMismatch");
    }

    [SqlFact]
    public async Task ReimportAfterRetentionCreatesNewSnapshotWithoutRevivingExpiredEvidence()
    {
        await using var fixture = await DiscoveryFixture.CreateAsync();
        var environment = await AddTenantAsync(fixture);
        var store = new MemoryArtifactStore();
        var service = Service(fixture, store);
        var first = await service.StageAsync(fixture.Project.Id, environment.Id, Context with { RetainUserDetails = true },
            new MemoryStream(Example()));
        await service.ConfirmAsync(fixture.Project.Id, first);
        await using (var db = await fixture.Factory.CreateDbContextAsync())
        {
            var old = await db.ApplicationUsageSnapshots.SingleAsync(x => x.Id == first);
            await store.DeleteAsync(fixture.Workspace.Id, old.BlobName, CancellationToken.None);
            old.PurgedAtUtc = DateTimeOffset.UtcNow;
            await db.SaveChangesAsync();
        }
        var second = await service.StageAsync(fixture.Project.Id, environment.Id, Context with { RetainUserDetails = true },
            new MemoryStream(Example()));
        second.ShouldNotBe(first);
        store.Count.ShouldBe(1);
        (await service.PreviewAsync(fixture.Project.Id, first)).Snapshot.PurgedAtUtc.ShouldNotBeNull();
        (await service.PreviewAsync(fixture.Project.Id, second)).Samples.ShouldHaveSingleItem();
        await Should.ThrowAsync<FileExpiredException>(() => service.DownloadAsync(fixture.Project.Id, first));
        await service.ConfirmAsync(fixture.Project.Id, second);
    }

    [SqlFact]
    public async Task ResolutionCountsAndPagesUseOnlyTheSelectedEnvironment()
    {
        await using var fixture = await DiscoveryFixture.CreateAsync();
        var environment = await AddTenantAsync(fixture);
        var workspace = fixture.Workspace.Id;
        var ambiguous = Guid.NewGuid().ToString();
        var foreign = Guid.NewGuid().ToString();
        var scope = new CollectionScope("tenant", Tenant.ToString());
        var run = new CollectionRun
        {
            WorkspaceId = workspace,
            ProjectId = fixture.Project.Id,
            EnvironmentId = environment.Id,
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
            SectionId = "synthetic",
            CapabilityId = "synthetic",
            ScopeJson = run.ScopeJson,
            ScopeHash = run.ScopeHash,
            ResultJson = "{}",
            Coverage = CoverageStatus.Complete
        };
        await using (var db = await fixture.Factory.CreateDbContextAsync())
        {
            db.AddRange(run, section);
            AddKey(environment.Id, App, "application");
            AddKey(environment.Id, App, "servicePrincipal");
            AddKey(environment.Id, ambiguous, "application");
            AddKey(environment.Id, ambiguous, "application");
            AddKey(fixture.Environment.Id, foreign, "application");
            await db.SaveChangesAsync();

            void AddKey(Guid env, string appId, string type)
            {
                var item = new InventoryObject { WorkspaceId = workspace, EnvironmentId = env, Type = type, Presence = InventoryPresence.Observed };
                var observation = new ObjectObservation { WorkspaceId = workspace, ObjectId = item.Id, SectionRunId = section.Id, AttributesJson = "{}" };
                db.AddRange(item, observation, new AlternateKeyPeriod
                {
                    WorkspaceId = workspace,
                    EnvironmentId = env,
                    ObjectId = item.Id,
                    ObservationId = observation.Id,
                    Namespace = "appId",
                    Type = type,
                    OriginalValue = appId,
                    NormalizedValue = appId
                });
            }
        }
        var header = "AppDisplayName,AppId,NombreConnexions,UtilisateursUniques,PremiereConnexion,DerniereConnexion\r\n";
        var csv = header + string.Join("", Enumerable.Range(1, 25).Select(line =>
            $"Synthetic {line},{(line <= 2 ? App : line == 3 ? ambiguous : foreign)},3,1,2026-01-02T00:00:00Z,2026-01-03T00:00:00Z\r\n"));
        var service = Service(fixture, new MemoryArtifactStore());
        var id = await service.StageAsync(fixture.Project.Id, environment.Id, Context, new MemoryStream(Encoding.UTF8.GetBytes(csv)));
        var preview = await service.PreviewAsync(fixture.Project.Id, id);
        preview.Resolution.ShouldBe(new ApplicationUsageResolutionCounts(2, 22, 1));
        preview.Rows[0].RegistrationId.ShouldNotBeNull();
        preview.Rows[0].ServicePrincipalId.ShouldNotBeNull();
        preview.Rows[2].Match.ShouldBe(ApplicationUsageMatch.Ambiguous);
        preview.Rows[3].Match.ShouldBe(ApplicationUsageMatch.Unresolved);
        var page = await service.RowsAsync(fixture.Project.Id, id, new(20, 20));
        page.TotalCount.ShouldBe(25);
        page.Items.Select(x => x.Row.Line).ShouldBe([22, 23, 24, 25, 26]);

        var prioritization = new ApplicationPrioritization(fixture.Factory, fixture.Access);
        await Should.ThrowAsync<AccessDeniedException>(() => prioritization.PageAsync(fixture.Project.Id, environment.Id, id, new()));
        await service.ConfirmAsync(fixture.Project.Id, id);
        var duplicated = await prioritization.PageAsync(fixture.Project.Id, environment.Id, id, new());
        duplicated.TotalCount.ShouldBe(4);
        duplicated.Items.All(row => row.Users == null).ShouldBeTrue();
        var single = await service.StageAsync(fixture.Project.Id, environment.Id, Context,
            new MemoryStream(Encoding.UTF8.GetBytes(header + $"Synthetic,{App},3,2,2026-01-02T00:00:00Z,2026-01-03T00:00:00Z\r\n")));
        await service.ConfirmAsync(fixture.Project.Id, single);
        (await prioritization.LatestSnapshotAsync(fixture.Project.Id, environment.Id))!.Id.ShouldBe(single);
        var ordered = await prioritization.PageAsync(fixture.Project.Id, environment.Id, single,
            new(0, 1, Sort: nameof(ApplicationPrioritizationRow.Users), Descending: true));
        ordered.TotalCount.ShouldBe(4);
        var first = ordered.Items.ShouldHaveSingleItem();
        first.Type.ShouldBe("application");
        first.Users.ShouldBe(2);
        first.MixedEvents.ShouldBe(3);
        first.SuccessfulEvents.ShouldBeNull();
        var all = await prioritization.PageAsync(fixture.Project.Id, environment.Id, single, new());
        all.Items.Count(row => row.Users.HasValue).ShouldBe(1);
        var other = await fixture.OtherWorkspaceAsync();
        var unauthorized = new ApplicationPrioritization(other.Factory, other.Access);
        await Should.ThrowAsync<AccessDeniedException>(() => unauthorized.PageAsync(fixture.Project.Id, environment.Id, single, new()));
    }

    private static ApplicationUsageService Service(DiscoveryFixture fixture, IArtifactStore store) =>
        new(fixture.Factory, fixture.Access, fixture.Scope, store);

    private static async Task<ProjectEnvironment> AddTenantAsync(DiscoveryFixture fixture)
    {
        var environment = new ProjectEnvironment
        {
            WorkspaceId = fixture.Workspace.Id,
            ProjectId = fixture.Project.Id,
            Kind = EnvironmentKind.M365Tenant,
            ExternalId = Tenant.ToString()
        };
        await using var db = await fixture.Factory.CreateDbContextAsync();
        db.Environments.Add(environment);
        await db.SaveChangesAsync();
        return environment;
    }

    private static byte[] Example() => Encoding.UTF8.GetBytes(
        "AppDisplayName,AppId,NombreConnexions,UtilisateursUniques,PremiereConnexion,DerniereConnexion,DetailUsers\r\n"
        + $"App,{App},3,1,2026-01-02T00:00:00Z,2026-01-03T00:00:00Z,"
        + "\"[{\"\"UPN\"\":\"\"adele@contoso.example\"\"}]\"\r\n");
}
