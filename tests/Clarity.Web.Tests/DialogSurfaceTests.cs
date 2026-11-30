using Bunit;
using Clarity.Core;
using Clarity.Web.Components.Shared;
using Microsoft.AspNetCore.Components;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.FluentUI.AspNetCore.Components;
using Shouldly;

namespace Clarity.Web.Tests;

public class DialogSurfaceTests : BunitContext
{
    public DialogSurfaceTests()
    {
        Services.AddLogging();
        Services.AddLocalization();
        Services.AddFluentUIComponents();
        Services.AddSingleton<IFluentLocalizer, FluentUiLocalizer>();
        JSInterop.Mode = JSRuntimeMode.Loose;
    }

    [Fact]
    public async Task Modal_cancel_uses_native_close_and_notifies_the_owner_once()
    {
        var closed = 0;
        var component = Render<ModalPanel>(parameters => parameters
            .Add(x => x.Title, "Accès Contoso").Add(x => x.Close, () => closed++));
        var dialog = component.FindComponent<FluentDialog>().Instance;
        var element = component.Find("fluent-dialog");
        component.FindAll("fluent-drawer").ShouldBeEmpty();
        component.Find($"#{element.GetAttribute("aria-labelledby")} h2").TextContent.ShouldBe("Accès Contoso");
        component.Find("[slot='action']").TextContent.ShouldContain("Annuler");
        closed.ShouldBe(0);

        await component.InvokeAsync(() => component.FindComponent<FluentButton>().Instance.OnClick.InvokeAsync(new()));
        JSInterop.Invocations["Microsoft.FluentUI.Blazor.Components.Dialog.Hide"].ShouldHaveSingleItem();
        var change = new DialogToggleEventArgs { Id = dialog.Id!, OldState = "open", NewState = "closed", Type = "toggle" };
        await element.TriggerEventAsync("ondialogtoggle", change);
        await element.TriggerEventAsync("ondialogtoggle", change);
        closed.ShouldBe(1);
    }

    [Fact]
    public async Task Contextual_drawer_keeps_native_footer_and_updates_busy_dismissal()
    {
        RenderFragment actions = builder =>
        {
            builder.OpenComponent<FluentButton>(0);
            builder.AddAttribute(1, nameof(FluentButton.Label), "Sauvegarder");
            builder.CloseComponent();
        };
        var component = Render<DetailPanel>(parameters => parameters
            .Add(x => x.Title, "Contoso").Add(x => x.DismissDisabled, true).Add(x => x.Actions, actions));
        component.Find("[slot='action']").TextContent.ShouldContain("Sauvegarder");
        component.FindComponent<FluentKeyCode>().Instance.PreventDefaultOnly.ShouldBe([KeyCode.Escape]);
        await component.InvokeAsync(() => component.FindComponent<FluentKeyCode>().Instance.OnKeyDown.InvokeAsync(new() { Key = KeyCode.Escape }));
        JSInterop.Invocations.ShouldNotContain(x => x.Identifier == "Microsoft.FluentUI.Blazor.Components.Dialog.Hide");

        component.Render(parameters => parameters.Add(x => x.DismissDisabled, false));
        component.FindComponent<FluentDialog>().Instance.PreventDismissOnEscape.ShouldBeFalse();
        await component.InvokeAsync(() => component.FindComponent<FluentKeyCode>().Instance.OnKeyDown.InvokeAsync(new() { Key = KeyCode.Escape }));
        JSInterop.Invocations["Microsoft.FluentUI.Blazor.Components.Dialog.Hide"].ShouldHaveSingleItem();
    }

    [Fact]
    public async Task Modal_escape_uses_the_current_busy_state_without_remounting_content()
    {
        var component = Render<ModalPanel>(p => p.Add(x => x.Title, "Synthetic").Add(x => x.Busy, false));
        var dialog = component.FindComponent<FluentDialog>().Instance;
        component.Render(p => p.Add(x => x.Busy, true));
        var keys = component.FindComponent<FluentKeyCode>().Instance;
        keys.PreventDefaultOnly.ShouldBe([KeyCode.Escape]);
        keys.StopPropagation.ShouldBeTrue();
        await component.InvokeAsync(() => keys.OnKeyDown.InvokeAsync(new() { Key = KeyCode.Escape }));
        JSInterop.Invocations.ShouldNotContain(x => x.Identifier == "Microsoft.FluentUI.Blazor.Components.Dialog.Hide");
        component.Render(p => p.Add(x => x.Busy, false));
        component.FindComponent<FluentDialog>().Instance.ShouldBeSameAs(dialog);
        await component.InvokeAsync(() => keys.OnKeyDown.InvokeAsync(new() { Key = KeyCode.Escape }));
        JSInterop.Invocations["Microsoft.FluentUI.Blazor.Components.Dialog.Hide"].ShouldHaveSingleItem();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Archive_confirmation_requires_an_explicit_choice_before_returning(bool confirm)
    {
        var provider = Render<FluentDialogProvider>();
        var result = await OpenArchiveAsync(provider);
        result.IsCompleted.ShouldBeFalse();
        provider.Find("h2").TextContent.ShouldBe("Archiver Contoso");
        provider.FindComponent<FluentDialog>().Instance.Instance!.Options.Footer.PrimaryAction.ShortCut.ShouldBe("");
        await provider.InvokeAsync(() => provider.FindComponents<FluentButton>()[confirm ? 1 : 0].Instance.OnClick.InvokeAsync(new()));
        (await result.WaitAsync(TimeSpan.FromSeconds(5), Xunit.TestContext.Current.CancellationToken)).Cancelled.ShouldBe(!confirm);
    }

    private async Task<Task<DialogResult>> OpenArchiveAsync(IRenderedComponent<FluentDialogProvider> provider)
    {
        Task<DialogResult> result = default!;
        await provider.InvokeAsync(() =>
        {
            result = Services.GetRequiredService<IDialogService>().ShowDialogAsync<ArchiveConfirmation>(options =>
            {
                options.Parameters[nameof(ArchiveConfirmation.Title)] = "Archiver Contoso";
                options.Parameters[nameof(ArchiveConfirmation.Message)] = "Le client sera archivé.";
            });
        });
        provider.WaitForElement("fluent-dialog");
        return result;
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Active_project_deletion_requires_archival_without_offering_confirmation(bool storage)
    {
        var archived = 0;
        var component = Render<ProjectDeletionPanel>(p => p
            .Add(x => x.Project, new Project { Name = "Synthetic audit" })
            .Add(x => x.StorageAvailable, storage).Add(x => x.Archive, () => archived++));
        component.Find("fluent-message-bar").TextContent.ShouldContain("Archivez d’abord ce dossier.");
        component.FindAll("form").ShouldBeEmpty();
        component.FindAll("fluent-button[type=submit]").ShouldBeEmpty();
        archived.ShouldBe(0);
        var button = component.FindComponents<FluentButton>().Single(b => b.Find("fluent-button").TextContent.Trim() == "Archiver");
        await component.InvokeAsync(() => button.Instance.OnClick.InvokeAsync(new()));
        archived.ShouldBe(1);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Missing_storage_blocks_archived_and_retry_confirmation_without_mutation(bool deleting)
    {
        var project = new Project { Name = "Synthetic audit" };
        project.Archive();
        if (deleting) { project.BeginDeletion(); }
        var component = Render<ProjectDeletionPanel>(p => p.Add(x => x.Project, project));
        component.Find("fluent-message-bar").TextContent.ShouldContain("Suppression indisponible.");
        component.Find("fluent-message-bar").TextContent.ShouldContain("Aucune demande n’a été envoyée.");
        component.FindAll("form").ShouldBeEmpty();
        component.FindAll("fluent-button[type=submit]").ShouldBeEmpty();
    }

    [Theory]
    [InlineData("synthetic audit", false)]
    [InlineData("Synthetic", false)]
    [InlineData(" Synthetic audit ", true)]
    public async Task Deletion_confirmation_matches_the_exact_name_and_locks_while_busy(string confirmation, bool enabled)
    {
        var project = new Project { Name = "Synthetic audit" };
        project.Archive();
        var component = Render<ProjectDeletionPanel>(p => p.Add(x => x.Project, project).Add(x => x.StorageAvailable, true));
        await component.InvokeAsync(() => component.FindComponent<FluentTextInput>().Instance.ValueChanged.InvokeAsync(confirmation));
        var submit = component.FindComponents<FluentButton>().Single(x => x.Instance.Type == ButtonType.Submit);
        submit.Instance.Disabled.ShouldBe(!enabled);
        component.Render(p => p.Add(x => x.Busy, true));
        submit.Instance.Disabled.ShouldBeTrue();
        component.FindComponent<DetailPanel>().Instance.DismissDisabled.ShouldBeTrue();
    }
}
