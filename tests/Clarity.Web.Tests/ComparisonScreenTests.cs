using System.Net;
using Clarity.Contracts;
using Clarity.Core;
using Clarity.Infrastructure;
using Clarity.Web.Security;
using Shouldly;

namespace Clarity.Web.Tests;

public sealed class ComparisonScreenTests
{
    [Fact]
    public async Task AuditOnlyDoesNotExposeTheTargetComparisonEvenThroughItsDirectLink()
    {
        await using var app = new FoundationApplication();
        await app.SeedAsync();
        var audit = new Project { WorkspaceId = DevelopmentAuthenticationHandler.AlphaWorkspace, Name = "Synthetic audit", Scenario = ProjectScenario.AuditOnly };
        await using (var db = app.CreateUnscopedContext())
        {
            db.Projects.Add(audit);
            await db.SaveChangesAsync(TestContext.Current.CancellationToken);
        }
        using var reader = await app.CreatePersonaClientAsync("reader");
        var html = WebUtility.HtmlDecode(await reader.GetStringAsync($"/projects/{audit.Id}/comparison?view=target", TestContext.Current.CancellationToken));
        html.ShouldContain("Collectes successives");
        html.ShouldNotContain("Comparaison source-cible");
        html.ShouldNotContain("Résultats source-cible");
    }

    [Fact]
    public async Task ComparisonScreenShowsFrenchTotalsAndCoverageAndHidesCompareControlsFromReaders()
    {
        await using var app = new FoundationApplication();
        var (alpha, beta) = await app.SeedAsync();
        var workspace = DevelopmentAuthenticationHandler.AlphaWorkspace;
        var environment = new ProjectEnvironment
        {
            WorkspaceId = workspace,
            ProjectId = alpha,
            Kind = EnvironmentKind.M365Tenant,
            ExternalId = "00000000-0000-0000-0000-000000000321"
        };
        var scope = new CollectionScope("tenant", environment.ExternalId);
        CollectionRun Run(DateTimeOffset started, string hash) => new()
        {
            WorkspaceId = workspace,
            ProjectId = alpha,
            EnvironmentId = environment.Id,
            ExternalRunId = Guid.NewGuid(),
            Channel = CollectionChannel.Graph,
            ProducerId = "clarity.graph.teams",
            ProducerVersion = "1.0.0",
            ScopeJson = DiscoveryScope.Serialize(scope),
            ScopeHash = DiscoveryScope.Hash(scope),
            ManifestJson = "{}",
            ContentHash = hash,
            State = CollectionRunState.Completed,
            StartedAtUtc = started,
            CompletedAtUtc = started,
            CorrelationId = "synthetic"
        };
        var baseline = Run(new(2026, 6, 1, 0, 0, 0, TimeSpan.Zero), new string('a', 64));
        var later = Run(new(2026, 6, 15, 0, 0, 0, TimeSpan.Zero), new string('b', 64));
        ComparisonUnit[] units =
        [
            new("teams.teams", "tenant", environment.ExternalId, UnitComparison.Comparable, CoverageStatus.Complete, CoverageStatus.Complete, 2, 2, 1, 1, 0),
            new("teams.sites", "tenant", environment.ExternalId, UnitComparison.NotExhaustive, CoverageStatus.Complete, CoverageStatus.Partial, 2, 1, 0, 0, 1)
        ];
        var comparison = new RunComparison
        {
            WorkspaceId = workspace,
            ProjectId = alpha,
            EnvironmentId = environment.Id,
            BaselineRunId = baseline.Id,
            LaterRunId = later.Id,
            OperationId = Guid.NewGuid(),
            ActorTenantId = DevelopmentAuthenticationHandler.SyntheticTenant,
            ActorObjectId = DevelopmentAuthenticationHandler.Personas["consultant"],
            ComputedAtUtc = DateTimeOffset.UtcNow,
            Added = 25,
            Modified = 1,
            Removed = 3,
            NotObserved = 1,
            Unchanged = 1,
            RelationsAdded = 1,
            RelationsRemoved = 1,
            RelationsUnknown = 1,
            UnitsJson = System.Text.Json.JsonSerializer.Serialize(units, ContractJson.Options)
        };
        await using (var db = app.CreateUnscopedContext())
        {
            db.AddRange(environment, baseline, later, comparison);
            db.AddRange(Enumerable.Repeat(RunChange.Added, 25).Concat(
                [RunChange.Modified, RunChange.Removed, RunChange.Removed, RunChange.Removed, RunChange.NotObserved])
                .Select(change => new RunComparisonItem
                {
                    WorkspaceId = workspace,
                    ComparisonId = comparison.Id,
                    EnvironmentId = environment.Id,
                    ObjectId = Guid.NewGuid(),
                    Type = "team",
                    DisplayName = $"Synthetic {change}",
                    Change = change
                }));
            await db.SaveChangesAsync(TestContext.Current.CancellationToken);
        }
        var service = app.CreateRunComparison("consultant");
        var chartCounts = await service.ChangeCountsAsync(alpha, comparison.Id, "", false, TestContext.Current.CancellationToken);
        chartCounts.Sum(c => c.Count).ShouldBe(30);
        (await service.ItemsAsync(alpha, comparison.Id, RunChange.Added, false, new(), TestContext.Current.CancellationToken))
            .ShouldSatisfyAllConditions(page => page.Items.Count.ShouldBe(20), page => page.TotalCount.ShouldBe(25));
        (await service.ChangeCountsAsync(alpha, comparison.Id, "Removed", false, TestContext.Current.CancellationToken))
            .Single().ShouldBe(new ComparisonChangeCount(RunChange.Removed, 3));
        var token = TestContext.Current.CancellationToken;
        using var consultant = await app.CreatePersonaClientAsync("consultant");
        var html = WebUtility.HtmlDecode(await consultant.GetStringAsync($"/projects/{alpha}/comparison", token));
        html.ShouldContain("Collectes successives");
        html.ShouldContain("Comparer deux collectes");
        html.ShouldContain("Supprimé : 3");
        html.ShouldContain("Non observé (couverture non exhaustive) : 1");
        html.ShouldContain("Couverture non exhaustive");
        html.ShouldContain("jamais supprimé");
        html.ShouldContain("Décisions à revoir");
        html.ShouldContain("fluent-horizontal-bar-chart");
        html.ShouldContain("Évolutions par catégorie, nombre d’objets");
        html.ShouldContain("Supprimé : 3");

        using var reader = await app.CreatePersonaClientAsync("reader");
        var readOnly = WebUtility.HtmlDecode(await reader.GetStringAsync($"/projects/{alpha}/comparison", token));
        readOnly.ShouldContain("Supprimé : 3");
        readOnly.ShouldNotContain("Comparer deux collectes");
        var foreign = WebUtility.HtmlDecode(await consultant.GetStringAsync($"/projects/{beta}/comparison", token));
        foreign.ShouldNotContain("Supprimé : 3");
    }

    [Fact]
    public async Task SourceTargetScreenShowsPlannedTargetsAsNotComparedAndHidesRuleControlsFromReaders()
    {
        await using var app = new FoundationApplication();
        var (alpha, beta) = await app.SeedAsync();
        var workspace = DevelopmentAuthenticationHandler.AlphaWorkspace;
        ProjectEnvironment Environment(string tenant, EnvironmentRole role, TargetState state) => new()
        {
            WorkspaceId = workspace,
            ProjectId = alpha,
            Kind = EnvironmentKind.M365Tenant,
            ExternalId = tenant,
            Role = role,
            TargetState = state,
            Hypotheses = state == TargetState.Planned ? "Synthetic tenant to create" : ""
        };
        var source = Environment("00000000-0000-0000-0000-000000000411", EnvironmentRole.Source, TargetState.Existing);
        var target = Environment("00000000-0000-0000-0000-000000000413", EnvironmentRole.Target, TargetState.Planned);
        var consultantId = DevelopmentAuthenticationHandler.Personas["consultant"];
        var rule = new TargetMappingRule
        {
            WorkspaceId = workspace,
            ProjectId = alpha,
            ObjectType = "user",
            Kind = TargetRuleKind.ComputedUpn,
            SourceField = "userPrincipalName",
            TargetField = "userPrincipalName",
            TargetDomain = "target.example",
            Priority = 1,
            Justification = "Synthetic computed UPN rule",
            OperationId = Guid.NewGuid(),
            CreatedByTenantId = DevelopmentAuthenticationHandler.SyntheticTenant,
            CreatedByObjectId = consultantId
        };
        var comparison = new TargetComparison
        {
            WorkspaceId = workspace,
            ProjectId = alpha,
            SourceEnvironmentId = source.Id,
            TargetEnvironmentId = target.Id,
            Data = TargetDataState.Planned,
            OperationId = Guid.NewGuid(),
            ActorTenantId = DevelopmentAuthenticationHandler.SyntheticTenant,
            ActorObjectId = consultantId,
            ComputedAtUtc = DateTimeOffset.UtcNow,
            NotCompared = 3,
            RulesJson = System.Text.Json.JsonSerializer.Serialize(new[] { new TargetRuleInput(rule.Id, "user", rule.Kind, rule.SourceField,
                rule.TargetField, rule.TargetDomain, 1) }, ContractJson.Options),
            CoverageJson = "[]"
        };
        await using (var db = app.CreateUnscopedContext())
        {
            db.AddRange(source, target, rule, comparison);
            db.AddRange(Enumerable.Range(0, 3).Select(i => new TargetComparisonItem
            {
                WorkspaceId = workspace,
                ComparisonId = comparison.Id,
                SourceEnvironmentId = source.Id,
                TargetEnvironmentId = target.Id,
                SourceObjectId = Guid.NewGuid(),
                ObjectType = "user",
                Label = $"Synthetic source {i}",
                Outcome = TargetOutcome.NotCompared,
                Reason = "TargetPlanned"
            }));
            await db.SaveChangesAsync(TestContext.Current.CancellationToken);
        }
        var token = TestContext.Current.CancellationToken;
        using var consultant = await app.CreatePersonaClientAsync("consultant");
        var html = WebUtility.HtmlDecode(await consultant.GetStringAsync($"/projects/{alpha}/comparison?view=target", token));
        html.ShouldContain("Comparaison source-cible");
        html.ShouldContain("Synthetic computed UPN rule");
        html.ShouldContain("UPN cible calculé");
        html.ShouldContain("Comparer la source et la cible");
        html.ShouldContain("Cible prévue");
        html.ShouldContain("Non comparé : 3");
        html.ShouldContain("Hypothèses de la cible : Synthetic tenant to create");
        html.ShouldContain("Associations source-cible");
        html.ShouldContain("fluent-horizontal-bar-chart");
        html.ShouldContain("Résultats source-cible, nombre d’objets source");
        html.ShouldNotContain("Comparer deux collectes");

        using var reader = await app.CreatePersonaClientAsync("reader");
        var readOnly = WebUtility.HtmlDecode(await reader.GetStringAsync($"/projects/{alpha}/comparison?view=target", token));
        readOnly.ShouldContain("Non comparé : 3");
        readOnly.ShouldNotContain("Comparer la source et la cible");
        readOnly.ShouldNotContain("Retirer la règle");
        var foreign = WebUtility.HtmlDecode(await consultant.GetStringAsync($"/projects/{beta}/comparison?view=target", token));
        foreign.ShouldNotContain("Synthetic computed UPN rule");
    }
}
