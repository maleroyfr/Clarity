using Bunit;
using Clarity.Core;
using Clarity.Infrastructure;
using Clarity.Web.Components.Shared;
using Clarity.Web.Services;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.FluentUI.AspNetCore.Components;
using Shouldly;

namespace Clarity.Web.Tests;

public class PlanningTimelineTests : BunitContext
{
    public PlanningTimelineTests()
    {
        Services.AddLogging();
        Services.AddLocalization();
        Services.AddFluentUIComponents();
        JSInterop.Mode = JSRuntimeMode.Loose;
    }

    [Fact]
    public void Unsupported_ranges_report_the_scale_limit_without_attempting_navigation_on_a_missing_chart()
    {
        var item = new PlanItem
        {
            Name = "Long synthetic programme",
            Kind = PlanItemKind.Phase,
            StartDate = new(2000, 1, 1),
            EndDate = new(2100, 12, 31)
        };
        var component = Render<PlanningGantt>(p => p.Add(x => x.State, new([item], [], [])));
        component.Markup.ShouldContain("Période trop longue");
        component.Markup.ShouldNotContain("Le cadrage automatique est indisponible");
        component.FindAll(".gantt").ShouldBeEmpty();
    }

    [Fact]
    public async Task Collapsing_a_phase_hides_only_its_children_and_restores_them_without_losing_content()
    {
        var plan = DevelopmentDemoData.Plan(0, DateOnly.FromDateTime(DateTime.Today));
        var parent = plan.Items.First(i => i.Kind == PlanItemKind.Phase && i.Status == PlanStatus.InProgress);
        var child = plan.Items.First(i => i.ParentId == parent.Id);
        var component = Render<PlanningGantt>(p => p.Add(x => x.State, new(plan.Items, plan.Dependencies, [])));
        var visible = component.FindAll("[data-plan-row]").Count;
        visible.ShouldBeLessThan(plan.Items.Count);
        var toggle = component.FindComponents<FluentButton>().Single(b => b.Markup.Contains($"data-plan-toggle=\"{parent.Id}\"", StringComparison.Ordinal));
        await component.InvokeAsync(() => toggle.Instance.OnClick.InvokeAsync(new()));
        component.FindAll($"[data-plan-row='{child.Id}']").ShouldBeEmpty();
        component.Find($"[data-plan-toggle='{parent.Id}']").GetAttribute("aria-expanded").ShouldBe("false");
        component.Markup.ShouldContain("Vague pilote");
        await component.InvokeAsync(() => toggle.Instance.OnClick.InvokeAsync(new()));
        component.Find($"[data-plan-row='{child.Id}']").TextContent.ShouldContain(child.Name);
        component.FindAll("[data-plan-row]").Count.ShouldBe(visible);
    }

    [Theory]
    [InlineData(true, "Modifier")]
    [InlineData(false, "Consulter")]
    public async Task Named_row_actions_select_the_exact_item_and_distinguish_edit_from_read_only_details(bool edit, string verb)
    {
        var plan = DevelopmentDemoData.Plan(0, DateOnly.FromDateTime(DateTime.Today));
        Guid? selected = null;
        var component = Render<PlanningGantt>(p => p.Add(x => x.State, new(plan.Items, plan.Dependencies, []))
            .Add(x => x.CanEdit, edit).Add(x => x.Selected, id => selected = id));
        var item = plan.Items[0];
        component.Find($"[data-plan-details='{item.Id}']").GetAttribute("aria-label").ShouldBe($"{verb} {item.Name}");
        component.FindAll("[data-plan-edit]").Count.ShouldBe(edit ? component.FindAll("[data-plan-row]").Count : 0);
        var button = component.FindComponents<FluentButton>().Single(b => b.Markup.Contains($"data-plan-details=\"{item.Id}\"", StringComparison.Ordinal));
        await component.InvokeAsync(() => button.Instance.OnClick.InvokeAsync(new()));
        selected.ShouldBe(item.Id);
    }

    [Fact]
    public void Undated_tasks_and_dependency_warnings_remain_visible_with_a_readable_empty_state()
    {
        var plan = DevelopmentDemoData.Plan(0, DateOnly.FromDateTime(DateTime.Today));
        var component = Render<PlanningGantt>(p => p.Add(x => x.State, new(plan.Items, plan.Dependencies, [])));
        component.FindAll(".undated").ShouldNotBeEmpty();
        component.FindAll(".warning").ShouldHaveSingleItem();
        component.Markup.ShouldContain("Bloqué");
        component.Markup.ShouldContain("Chevauchement à vérifier");
        component.Render(p => p.Add(x => x.State, new PlanState([], [], [])));
        component.Markup.ShouldContain("Aucun élément planifié");
        component.FindAll("[data-plan-row]").ShouldBeEmpty();
    }
}
