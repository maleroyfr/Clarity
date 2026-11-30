using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Clarity.Contracts;
using Clarity.Core;
using Clarity.Web.Security;
using Clarity.Web.Services;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;

namespace Clarity.Web.Tests;

public class DevelopmentDemoTests
{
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
