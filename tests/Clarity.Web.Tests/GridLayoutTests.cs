using System.Linq.Expressions;
using System.Net;
using System.Net.Http.Json;
using Bunit;
using Clarity.Core;
using Clarity.Web.Components.Shared;
using Clarity.Web.Security;
using Microsoft.AspNetCore.Components;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.FluentUI.AspNetCore.Components;
using Shouldly;

namespace Clarity.Web.Tests;

public class GridLayoutTests : BunitContext
{
    public GridLayoutTests()
    {
        Services.AddLogging();
        Services.AddLocalization();
        Services.AddFluentUIComponents();
        JSInterop.Mode = JSRuntimeMode.Loose;
    }

    [Fact]
    public void Ordinary_rows_use_native_centered_single_line_layout_and_sort_menu()
    {
        var component = Render<ClarityGrid<Row>>(p => p
            .Add(x => x.Columns, Columns)
            .Add(x => x.Load, (_, _) => Task.FromResult(new PageResult<Row>([new("Long synthetic client name")], 1))));
        component.WaitForAssertion(() => component.FindAll("tbody td").Count.ShouldBe(1));
        var grid = component.FindComponent<FluentDataGrid<Row>>().Instance;
        grid.MultiLine.ShouldBeFalse();
        grid.RowSize.ShouldBe(DataGridRowSize.Medium);
        grid.HeaderCellAsButtonWithMenu.ShouldBeTrue();
        grid.AutoFit.ShouldBeTrue();
        component.FindAll("tbody td[multiline=true]").ShouldBeEmpty();
        component.Find("tbody td").TextContent.ShouldBe("Long synthetic client name");
    }

    [Fact]
    public void Rich_evidence_can_opt_into_multiline_without_losing_explicit_column_tracks()
    {
        var component = Render<ClarityGrid<Row>>(p => p
            .Add(x => x.Columns, Columns).Add(x => x.MultiLine, true)
            .Add(x => x.GridTemplateColumns, "minmax(12rem, 1fr)")
            .Add(x => x.Load, (_, _) => Task.FromResult(new PageResult<Row>([new("Full evidence")], 1))));
        component.WaitForAssertion(() => component.FindAll("tbody td[multiline=true]").Count.ShouldBe(1));
        var grid = component.FindComponent<FluentDataGrid<Row>>().Instance;
        grid.AutoFit.ShouldBeFalse();
        grid.GridTemplateColumns.ShouldBe("minmax(12rem, 1fr)");
    }

    [Fact]
    public async Task Shared_row_menu_preserves_client_specific_label_and_action()
    {
        var invoked = false;
        RenderFragment items = b =>
        {
            b.OpenComponent<FluentMenuItem>(0);
            b.AddComponentParameter(1, nameof(FluentMenuItem.Label), "Archiver");
            b.AddComponentParameter(2, nameof(FluentMenuItem.OnClick), EventCallback.Factory.Create<MenuItemEventArgs>(this, () => invoked = true));
            b.CloseComponent();
        };
        var component = Render<GridRowMenu>(p => p.Add(x => x.Label, "Actions pour Contoso").Add(x => x.ChildContent, items));
        component.Find("fluent-button[slot=trigger]").GetAttribute("aria-label").ShouldBe("Actions pour Contoso");
        await component.InvokeAsync(() => component.FindComponent<FluentMenuItem>().Instance.OnClick.InvokeAsync(new()));
        invoked.ShouldBeTrue();
    }

    [Fact]
    public async Task Environment_editor_is_not_offered_to_readers_consultants_or_archived_projects()
    {
        await using var app = new FoundationApplication();
        var (project, _) = await app.SeedAsync();
        var token = Xunit.TestContext.Current.CancellationToken;
        var parser = new AngleSharp.Html.Parser.HtmlParser();
        foreach (var persona in new[] { "reader", "consultant" })
        {
            using var user = await app.CreatePersonaClientAsync(persona);
            var page = parser.ParseDocument(await user.GetStringAsync($"/projects/{project}", token));
            page.QuerySelectorAll("main fluent-button").Select(b => b.TextContent.Trim()).ShouldNotContain("Ajouter une source");
        }
        using var manager = await app.CreatePersonaClientAsync("manager");
        var active = parser.ParseDocument(await manager.GetStringAsync($"/projects/{project}", token));
        active.QuerySelectorAll("main fluent-button").Select(b => b.TextContent.Trim()).ShouldContain("Ajouter une source");
        (await manager.PostAsJsonAsync($"/api/projects/{project}/archive", new { }, token)).StatusCode.ShouldBe(HttpStatusCode.OK);
        var archived = parser.ParseDocument(await manager.GetStringAsync($"/projects/{project}", token));
        archived.QuerySelectorAll("main fluent-button").Select(b => b.TextContent.Trim()).ShouldNotContain("Ajouter une source");
    }

    [Theory]
    [InlineData(null, "Inconnu")]
    [InlineData("", "Vide observé")]
    [InlineData("Synthetic user", "Synthetic user")]
    public async Task Inventory_names_distinguish_unknown_from_observed_empty(string? name, string expected)
    {
        await using var app = new FoundationApplication();
        var (project, _) = await app.SeedAsync();
        var environment = new ProjectEnvironment
        {
            WorkspaceId = DevelopmentAuthenticationHandler.AlphaWorkspace,
            ProjectId = project,
            Kind = EnvironmentKind.M365Tenant,
            Role = EnvironmentRole.Source,
            TargetState = TargetState.Existing,
            ExternalId = "10000000-0000-0000-0000-000000000001"
        };
        await using (var db = app.CreateUnscopedContext())
        {
            db.AddRange(environment, new InventoryObject
            {
                WorkspaceId = environment.WorkspaceId,
                EnvironmentId = environment.Id,
                Type = "user",
                DisplayName = name
            });
            await db.SaveChangesAsync(Xunit.TestContext.Current.CancellationToken);
        }
        using var reader = await app.CreatePersonaClientAsync("reader");
        var page = new AngleSharp.Html.Parser.HtmlParser().ParseDocument(
            await reader.GetStringAsync($"/projects/{project}/inventory", Xunit.TestContext.Current.CancellationToken));
        page.QuerySelector("tbody tr td")!.TextContent.Trim().ShouldBe(expected);
    }

    public sealed record Row(string Name);
    private static readonly RenderFragment Columns = b =>
    {
        b.OpenComponent<PropertyColumn<Row, string>>(0);
        b.AddComponentParameter(1, nameof(PropertyColumn<Row, string>.Property), (Expression<Func<Row, string>>)(r => r.Name));
        b.AddComponentParameter(2, nameof(PropertyColumn<Row, string>.Title), "Nom");
        b.AddComponentParameter(3, nameof(PropertyColumn<Row, string>.Sortable), true);
        b.CloseComponent();
    };
}
