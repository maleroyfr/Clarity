using System.Security.Claims;
using Bunit;
using Clarity.Contracts;
using Clarity.Core;
using Clarity.Infrastructure;
using Clarity.Web.Components.Layout;
using Clarity.Web.Components.Shared;
using Clarity.Web.Services;
using Microsoft.AspNetCore.Components;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.FluentUI.AspNetCore.Components;
using Microsoft.JSInterop;
using Shouldly;

namespace Clarity.Web.Tests;

public class ComponentTests : BunitContext
{
    public ComponentTests()
    {
        Services.AddLogging();
        Services.AddLocalization();
        Services.AddFluentUIComponents();
        Services.AddSingleton<IFluentLocalizer, FluentUiLocalizer>();
        JSInterop.Mode = JSRuntimeMode.Loose;
    }

    [Fact]
    public void Profile_uses_account_claims_without_exposing_development_actions()
    {
        var user = new ClaimsPrincipal(new ClaimsIdentity(
            [new Claim("name", "Taylor Example"), new Claim("preferred_username", "alias"), new Claim("email", "taylor@example.invalid")], "test"));
        var profile = Render<AccountMenu>(p => p.Add(x => x.User, user));
        profile.Find("button[aria-haspopup='dialog']").GetAttribute("aria-label").ShouldNotBeNull().ShouldContain("Taylor Example");
        var details = profile.FindComponent<FluentProfilePopover>().Instance;
        details.EMail.ShouldBe("taylor@example.invalid");
        details.ImageInitials.ShouldBe("TE");
        profile.FindAll("form[action='/development/persona']").ShouldBeEmpty();
    }

    [Fact]
    public void Profile_without_name_or_email_has_a_localized_account_label()
    {
        var profile = Render<AccountMenu>(p => p.Add(x => x.User, new ClaimsPrincipal(new ClaimsIdentity([], "test"))));
        profile.Find("button[aria-haspopup='dialog']").GetAttribute("aria-label").ShouldNotBeNull().ShouldContain("Compte connecté");
        profile.FindAll("img").ShouldBeEmpty();
    }

    [Fact]
    public void Empty_state_preserves_accessible_action_and_label()
    {
        var component = Render<EmptyState>(parameters => parameters
            .Add(x => x.Title, "Aucun dossier").Add(x => x.Description, "Déclarez votre source.")
            .AddChildContent("<a href='/'>Créer un dossier</a>"));
        var section = component.Find("section");
        component.Find($"#{section.GetAttribute("aria-labelledby")} h2").TextContent.ShouldBe("Aucun dossier");
        component.Find("a").TextContent.ShouldBe("Créer un dossier");
    }

    [Fact]
    public async Task Detail_panel_can_be_closed_with_escape()
    {
        var closed = false;
        var component = Render<DetailPanel>(parameters => parameters
            .Add(x => x.Title, "Dossier").Add(x => x.Close, () => closed = true));
        var drawer = component.Find("fluent-drawer");
        component.Find($"#{drawer.GetAttribute("aria-labelledby")} h2").TextContent.ShouldBe("Dossier");
        var dialog = component.FindComponent<FluentDialog>().Instance;
        dialog.PreventDismissOnEscape.ShouldBeFalse();
        component.FindComponent<FluentKeyCode>().Instance.PreventDefaultOnly.ShouldBe([KeyCode.Escape]);
        await component.InvokeAsync(() => component.FindComponent<FluentKeyCode>().Instance.OnKeyDown.InvokeAsync(new() { Key = KeyCode.Escape }));
        JSInterop.Invocations["Microsoft.FluentUI.Blazor.Components.Dialog.Hide"].ShouldHaveSingleItem();
        await drawer.TriggerEventAsync("ondialogtoggle", new DialogToggleEventArgs { Id = dialog.Id!, OldState = "open", NewState = "closed", Type = "toggle" });
        closed.ShouldBeTrue();
    }

    [Fact]
    public async Task Open_action_keeps_context_and_uses_a_semantic_button()
    {
        var opened = 0;
        var component = Render<OpenButton>(p => p.Add(x => x.Label, "Preuve : Synthetic user")
            .Add(x => x.OnClick, () => opened++));
        var button = component.Find("fluent-button");
        button.GetAttribute("aria-label").ShouldBe("Preuve : Synthetic user");
        component.FindComponent<FluentButton>().Instance.Tooltip.ShouldBe("Preuve : Synthetic user");
        await button.ClickAsync(new());
        opened.ShouldBe(1);
    }

    [Fact]
    public async Task Script_command_copies_the_visible_command()
    {
        const string command = @".\ad\Collect-AD.ps1 -ParameterFile .\parameters.json -OutputPath .\result.zip";
        var component = Render<CopyCommand>(p => p.Add(x => x.Command, command));

        await component.Find("fluent-button").ClickAsync(new());

        JSInterop.Invocations["navigator.clipboard.writeText"].ShouldHaveSingleItem().Arguments[0].ShouldBe(command);
        component.Find("[role='status']").TextContent.ShouldBe("Commande copiée");
    }

    [Fact]
    public async Task Script_command_keeps_manual_copy_available_when_clipboard_access_fails()
    {
        const string command = "synthetic command";
        JSInterop.SetupVoid("navigator.clipboard.writeText", command).SetException(new JSException("Clipboard unavailable"));
        var component = Render<CopyCommand>(p => p.Add(x => x.Command, command));

        await component.Find("fluent-button").ClickAsync(new());

        component.Find("code").TextContent.ShouldBe(command);
        System.Net.WebUtility.HtmlDecode(component.Markup).ShouldContain("Copie impossible. Sélectionnez et copiez la commande.");
    }

    [Fact]
    public async Task Directory_search_publishes_trimmed_queries_and_accepts_external_navigation()
    {
        var queries = new List<string>();
        var component = Render<DirectorySearch>(p => p.Add(x => x.Value, "Alpha")
            .Add(x => x.ValueChanged, value => queries.Add(value)));
        var input = component.FindComponent<FluentTextInput>().Instance;
        input.Value.ShouldBe("Alpha");
        await component.InvokeAsync(() => input.ValueChanged.InvokeAsync(" Beta "));
        queries.ShouldBe(["Beta"]);
        component.Render(p => p.Add(x => x.Value, "Gamma"));
        component.FindComponent<FluentTextInput>().Instance.Value.ShouldBe("Gamma");
        await component.InvokeAsync(() => input.ValueChanged.InvokeAsync(""));
        queries.ShouldBe(["Beta", ""]);
    }

    [Fact]
    public async Task Coverage_summary_groups_states_and_selects_a_family_state_filter()
    {
        CoverageSummaryTable.Selection? selected = null;
        CoverageUnitCount[] counts =
        [
            new("applicationsSso", CoverageUnitState.Partial, 3),
            new("applicationsSso", CoverageUnitState.Failed, 1),
            new("entra", CoverageUnitState.NotCollected, 2)
        ];
        var component = Render<CoverageSummaryTable>(p => p
            .Add(x => x.Load, _ => Task.FromResult<IReadOnlyList<CoverageUnitCount>>(counts))
            .Add(x => x.SelectedChanged, selection => selected = selection));

        component.WaitForAssertion(() =>
        {
            component.Markup.ShouldContain("Applications et SSO");
            component.Markup.ShouldContain("Échec · 1");
            component.Markup.ShouldContain("Partielle · 3");
            component.Markup.ShouldContain("Inconnu · à collecter · 2");
        });

        await component.Find("fluent-button[aria-label*='Applications et SSO'][aria-label*='Partielle']").ClickAsync(new());

        selected.ShouldBe(new CoverageSummaryTable.Selection("applicationsSso", CoverageUnitState.Partial));
    }

    [Fact]
    public void Business_resources_do_not_use_em_dashes()
    {
        var text = Services.GetRequiredService<Microsoft.Extensions.Localization.IStringLocalizer<UiStrings>>();
        var resources = text.GetAllStrings(includeParentCultures: true).ToArray();
        resources.ShouldNotBeEmpty();
        resources.Where(x => x.Value.Contains('\u2014')).Select(x => x.Name).ShouldBeEmpty();
    }

    [Theory]
    [InlineData(ScenarioStepState.Waiting, BadgeColor.Warning, "En attente")]
    [InlineData(ScenarioStepState.Done, BadgeColor.Success, "Terminé")]
    [InlineData(CoverageStatus.Failed, BadgeColor.Danger, "Échec")]
    [InlineData(CoverageStatus.Partial, BadgeColor.Warning, "Partiel")]
    [InlineData(CollectionRunState.Pending, BadgeColor.Warning, "En attente")]
    [InlineData(CollectionRunState.Cancelled, BadgeColor.Warning, "Annulé")]
    [InlineData(ScopeValue.Include, BadgeColor.Informative, "Inclus")]
    [InlineData(ScopeValue.ToArbitrate, BadgeColor.Warning, "À arbitrer")]
    public void Status_badges_keep_text_and_distinguish_attention_from_failure(Enum status, BadgeColor color, string label)
    {
        var component = Render<StatusBadge>(p => p.Add(x => x.Status, status));
        var badge = component.FindComponent<FluentBadge>().Instance;
        badge.Color.ShouldBe(color);
        badge.Appearance.ShouldBe(BadgeAppearance.Tint);
        badge.Content.ShouldNotBeNull().ShouldContain(label);
    }

    [Fact]
    public async Task Onboarding_validates_preserves_back_navigation_and_cancel_creates_nothing()
    {
        var calls = 0;
        var closed = false;
        var component = Render<ClientOnboarding>(p => p.Add(x => x.Create, (id, name, grant) =>
        {
            calls++;
            return Task.FromResult(new ClientWorkspace { Id = id, Name = name });
        }).Add(x => x.Close, () => closed = true));

        await component.Find("#onboarding-next").ClickAsync(new());
        component.FindComponent<FluentTextInput>().Instance.MessageState.ShouldBe(MessageState.Error);
        component.FindComponent<FluentTextInput>().Instance.Message.ShouldNotBeNull().ShouldContain("200");
        await component.InvokeAsync(() => component.FindComponent<FluentTextInput>().Instance.ValueChanged.InvokeAsync(" Contoso "));
        await component.Find("#onboarding-next").ClickAsync(new());
        var checkbox = component.FindComponent<FluentCheckbox>().Instance;
        checkbox.Value.ShouldBeFalse();
        await component.InvokeAsync(() => checkbox.ValueChanged.InvokeAsync(true));
        await component.Find("#onboarding-next").ClickAsync(new());
        component.FindComponent<FluentGrid>().Markup.ShouldContain("Contoso");
        await component.Find("#onboarding-back").ClickAsync(new());
        component.FindComponent<FluentCheckbox>().Instance.Value.ShouldBeTrue();
        await component.Find("#onboarding-back").ClickAsync(new());
        component.FindComponent<FluentTextInput>().Instance.Value.ShouldBe(" Contoso ");
        await component.Find("#onboarding-cancel").ClickAsync(new());
        calls.ShouldBe(0);
        closed.ShouldBeTrue();
    }

    [Fact]
    public async Task Onboarding_saves_only_on_finish_and_blocks_duplicate_submission_and_dismissal()
    {
        var pending = new TaskCompletionSource<ClientWorkspace>(TaskCreationOptions.RunContinuationsAsynchronously);
        var calls = 0;
        var closed = false;
        var operation = Guid.Empty;
        var component = Render<ClientOnboarding>(p => p.Add(x => x.Create, (id, name, grant) =>
        {
            calls++;
            operation = id;
            name.ShouldBe("Contoso");
            grant.ShouldBeFalse();
            return pending.Task;
        }).Add(x => x.Close, () => closed = true));
        await component.InvokeAsync(() => component.FindComponent<FluentTextInput>().Instance.ValueChanged.InvokeAsync("Contoso"));
        await component.Find("#onboarding-next").ClickAsync(new());
        await component.Find("#onboarding-next").ClickAsync(new());
        calls.ShouldBe(0);

        var finish = component.Find("#onboarding-finish").ClickAsync(new());
        component.WaitForAssertion(() => calls.ShouldBe(1));
        component.FindComponent<FluentKeyCode>().Instance.PreventDefaultOnly.ShouldBe([KeyCode.Escape]);
        await component.InvokeAsync(() => component.FindComponent<FluentKeyCode>().Instance.OnKeyDown.InvokeAsync(new() { Key = KeyCode.Escape }));
        JSInterop.Invocations.ShouldNotContain(x => x.Identifier == "Microsoft.FluentUI.Blazor.Components.Dialog.Hide");
        await component.InvokeAsync(() => component.FindComponent<FluentWizard>().Instance.FinishAsync());
        await component.Find("#onboarding-cancel").ClickAsync(new());
        calls.ShouldBe(1);
        closed.ShouldBeFalse();
        pending.SetResult(new ClientWorkspace { Id = operation, Name = "Contoso" });
        await finish;
        component.Find("h3").TextContent.ShouldContain("Contoso");
        component.FindAll($"fluent-link[href='/clients/{operation}/projects?new=project']").ShouldBeEmpty();
        component.FindAll("#onboarding-finish").ShouldBeEmpty();
    }

    [Fact]
    public async Task Onboarding_surfaces_failure_and_retries_the_same_operation_with_explicit_creator_access()
    {
        var operations = new List<Guid>();
        var component = Render<ClientOnboarding>(p => p.Add(x => x.Create, (id, name, grant) =>
        {
            operations.Add(id);
            grant.ShouldBeTrue();
            return operations.Count == 1
                ? Task.FromException<ClientWorkspace>(new ConflictException())
                : Task.FromResult(new ClientWorkspace { Id = id, Name = name });
        }));
        await component.InvokeAsync(() => component.FindComponent<FluentTextInput>().Instance.ValueChanged.InvokeAsync("Contoso"));
        await component.Find("#onboarding-next").ClickAsync(new());
        await component.InvokeAsync(() => component.FindComponent<FluentCheckbox>().Instance.ValueChanged.InvokeAsync(true));
        await component.Find("#onboarding-next").ClickAsync(new());
        await component.Find("#onboarding-finish").ClickAsync(new());
        component.Find("[role='alert']").TextContent.ShouldContain("identifiant");
        component.FindComponent<FluentGrid>().Markup.ShouldContain("Contoso");
        await component.Find("#onboarding-finish").ClickAsync(new());
        operations.Count.ShouldBe(2);
        operations.Distinct().Count().ShouldBe(1);
        component.Find($"fluent-link[href='/clients/{operations[0]}/projects?new=project']").ShouldNotBeNull();
    }

    [Fact]
    public async Task Grid_forwards_paging_and_sorting_to_the_server_provider()
    {
        var requests = new List<PageRequest>();
        Task<PageResult<ClientWorkspace>> Load(PageRequest request, CancellationToken cancellationToken)
        {
            requests.Add(request);
            return Task.FromResult(new PageResult<ClientWorkspace>(
                [new ClientWorkspace { Name = "Synthetic" }], 41));
        }
        RenderFragment columns = builder =>
        {
            builder.OpenComponent<PropertyColumn<ClientWorkspace, string>>(0);
            builder.AddAttribute(1, "Property", (System.Linq.Expressions.Expression<Func<ClientWorkspace, string>>)(item => item.Name));
            builder.AddAttribute(2, "Title", "Nom");
            builder.AddAttribute(3, "Sortable", true);
            builder.CloseComponent();
        };
        var component = Render<ClarityGrid<ClientWorkspace>>(parameters => parameters
            .Add(x => x.Load, Load).Add(x => x.Columns, columns).Add(x => x.Search, "alpha"));
        component.WaitForAssertion(() => requests.ShouldNotBeEmpty());
        requests[^1].Count.ShouldBe(20);
        requests[^1].Search.ShouldBe("alpha");
        const string next = "fluent-button[aria-label='Page suivante']";
        component.WaitForAssertion(() => component.Find(next).HasAttribute("disabled-focusable").ShouldBeFalse());
        await component.Find(next).ClickAsync(new());
        component.WaitForAssertion(() => requests[^1].Start.ShouldBe(20));
        await component.InvokeAsync(() => component.FindComponent<FluentDataGrid<ClientWorkspace>>().Instance
            .SortByColumnAsync("Nom", DataGridSortDirection.Descending));
        component.WaitForAssertion(() => requests[^1].Descending.ShouldBeTrue());
        requests[^1].Sort.ShouldBe("Name");
    }

    [Fact]
    public async Task Grid_ignores_failures_from_a_superseded_load()
    {
        var superseded = new TaskCompletionSource<PageResult<ClientWorkspace>>(TaskCreationOptions.RunContinuationsAsynchronously);
        var calls = 0;
        Task<PageResult<ClientWorkspace>> Load(PageRequest request, CancellationToken cancellationToken)
        {
            if (Interlocked.Increment(ref calls) > 1)
            {
                return Task.FromResult(new PageResult<ClientWorkspace>([new ClientWorkspace { Name = "Synthetic" }], 1));
            }
            // SQL providers report a cancelled command with their own token or as a provider exception.
            cancellationToken.Register(() => superseded.TrySetException(new TaskCanceledException()));
            return superseded.Task;
        }
        RenderFragment columns = builder =>
        {
            builder.OpenComponent<PropertyColumn<ClientWorkspace, string>>(0);
            builder.AddAttribute(1, "Property", (System.Linq.Expressions.Expression<Func<ClientWorkspace, string>>)(item => item.Name));
            builder.AddAttribute(2, "Title", "Nom");
            builder.CloseComponent();
        };
        var component = Render<ClarityGrid<ClientWorkspace>>(parameters => parameters.Add(x => x.Load, Load).Add(x => x.Columns, columns));
        component.WaitForAssertion(() => calls.ShouldBe(1));

        // A parent re-render while the first page is loading makes the grid start a new load and cancel the first.
        component.Render(parameters => parameters.Add(x => x.Load, Load).Add(x => x.Columns, columns));
        component.WaitForAssertion(() => superseded.Task.IsFaulted.ShouldBeTrue());
        await component.InvokeAsync(() => { });
        await component.InvokeAsync(() => { });

        component.FindAll("fluent-message-bar[intent='error']").ShouldBeEmpty();
        component.WaitForAssertion(() => component.Markup.ShouldContain("Synthetic"));
    }

    [Fact]
    public void Report_preview_shows_recognized_columns_rejected_rows_origin_and_declared_limits_in_french()
    {
        var tenant = Guid.NewGuid().ToString();
        var csv = string.Join('\n',
            DiscoveryEndpointTests.MailboxHeader + ",Extra Column",
            "2026-05-31,adele.vance@contoso.example,Adele Vance,False,,2021-03-04,2026-05-30,1520,2147483648,105226698752,106300440576,107374182400,42,10485760,32212254720,True,7,x",
            "2026-05-31,lee.gu@contoso.example,Lee Gu,False,,2020-02-02,2026-05-28,10,12 MB,105226698752,106300440576,107374182400,1,1024,32212254720,False,7,x",
            "2026-05-31,0123456789ABCDEF0123456789ABCDEF,FEDCBA9876543210FEDCBA9876543210,False,,2020-05-05,2026-05-27,5,1024,105226698752,106300440576,107374182400,0,0,32212254720,False,7,x");
        var profile = ReportProfiles.Default.Require("m365.mailboxUsageDetail", "1.0.0");
        var report = ReportAdapter.Convert(System.Text.Encoding.UTF8.GetBytes(csv), profile,
            new ReportContext(tenant, new("tenant", tenant), new string('a', 64)), ReportLimits.Default).Diagnostics;

        var text = System.Net.WebUtility.HtmlDecode(Render<ReportPreview>(parameters => parameters.Add(x => x.Report, report)).Markup);

        text.ShouldContain("Interprétation du rapport");
        text.ShouldContain("ne constitue pas une preuve de connexion Microsoft Graph");
        text.ShouldContain("Microsoft 365 · détail d'utilisation des boîtes aux lettres");
        text.ShouldContain("Rapport d'utilisation Microsoft 365 au format CSV, déposé par un consultant");
        text.ShouldContain("31/05/2026");
        text.ShouldContain("Lignes exploitables : 1");
        text.ShouldContain("Lignes rejetées : 1");
        text.ShouldContain("Lignes à identité masquée : 1");
        text.ShouldContain("<code>Storage Used (Byte)</code>");
        text.ShouldContain("Colonnes non reconnues (ignorées)");
        text.ShouldContain("Extra Column");
        text.ShouldContain("Ligne 3 · Storage Used (Byte) : taille invalide (nombre entier d'octets attendu)");
        text.ShouldContain("le masquage des rapports est actif");
        text.ShouldNotContain("0123456789ABCDEF0123456789ABCDEF");
    }

    [Fact]
    public void Report_preview_shows_both_identity_namespaces_for_mixed_onedrive_rows()
    {
        var tenant = Guid.NewGuid().ToString();
        var csv = string.Join('\n',
            "Report Refresh Date,Site Id,Site URL,Owner Display Name,Is Deleted,Last Activity Date,File Count,Active File Count,Storage Used (Byte),Storage Allocated (Byte),Owner Principal Name,Report Period",
            "2026-05-31,6f1c2a10-1111-4a8b-9c11-000000000001,https://contoso-my.sharepoint.com/personal/adele_vance_contoso_example,Adele Vance,False,2026-05-30,1200,35,5368709120,1099511627776,adele.vance@contoso.example,7",
            "2026-05-31,,https://contoso-my.sharepoint.com/personal/alex_wilber_contoso_example,Alex Wilber,False,,0,0,0,1099511627776,alex.wilber@contoso.example,7");
        var profile = ReportProfiles.Default.Require("m365.oneDriveUsageAccountDetail", "1.0.0");
        var report = ReportAdapter.Convert(System.Text.Encoding.UTF8.GetBytes(csv), profile,
            new ReportContext(tenant, new("tenant", tenant), new string('a', 64)), ReportLimits.Default).Diagnostics;

        var text = System.Net.WebUtility.HtmlDecode(Render<ReportPreview>(parameters => parameters.Add(x => x.Report, report)).Markup);

        text.ShouldContain("<code>Site Id → sharepoint.siteId</code>");
        text.ShouldContain("<code>Site URL → m365report.siteUrl</code>");
        text.ShouldContain("Lignes exploitables : 2");
        text.ShouldContain("Lignes rejetées : 0");
    }

    [Fact]
    public void Every_validated_section_and_published_script_producer_has_french_texts()
    {
        var text = Services.GetRequiredService<Microsoft.Extensions.Localization.IStringLocalizer<UiStrings>>();
        var catalog = DiscoveryCatalog.Load();
        foreach (var section in catalog.Sections.Values.Where(x => x.ProducerIds.Any(id => catalog.Producers[id].Readiness == "SyntheticValidated")))
        {
            text[$"Section_{section.Id}"].ResourceNotFound.ShouldBeFalse(section.Id);
        }
        foreach (var producer in ScriptBundle.Registry.ProducerIds)
        {
            text[$"Producer_{producer}"].ResourceNotFound.ShouldBeFalse(producer);
            // The unsuffixed script texts are the AD texts; every other family overrides them with "<key>_<producerId>".
            foreach (var key in producer == "clarity.ad" ? [] : new[] { "LocalScriptConnectionHint", "CreateScriptRequest", "DownloadScriptBundle", "ScriptCommandHint" })
            {
                text[$"{key}_{producer}"].ResourceNotFound.ShouldBeFalse($"{key}_{producer}");
            }
        }
    }

    [Fact]
    public void Exchange_object_types_and_issue_codes_have_a_french_label()
    {
        var text = Services.GetRequiredService<Microsoft.Extensions.Localization.IStringLocalizer<UiStrings>>();
        foreach (var key in new[] { "Issue_ExchangeReadFailed", "Issue_UnresolvedTrustees", "Issue_UnlinkedMailbox", "ObjectType_sharedMailbox", "ObjectType_resourceMailbox", "ObjectType_mailGroup" })
        {
            text[key].ResourceNotFound.ShouldBeFalse(key);
        }
    }

    [Fact]
    public void Every_scope_enum_value_has_a_french_label()
    {
        var text = Services.GetRequiredService<Microsoft.Extensions.Localization.IStringLocalizer<UiStrings>>();
        var keys = Enum.GetNames<ScopeValue>().Select(x => $"ScopeDecision_{x}")
            .Concat(Enum.GetNames<PopulationKind>().Select(x => $"PopulationKind_{x}"))
            .Concat(Enum.GetNames<PopulationKind>().Where(x => x != nameof(PopulationKind.ImportedList)).Select(x => $"PopulationCriterion_{x}"))
            .Concat(Enum.GetNames<ImportIdentifier>().Select(x => $"ImportIdentifier_{x}"))
            .Concat(Enum.GetNames<ImportResolution>().Select(x => $"ImportResolution_{x}"))
            .Concat(Enum.GetNames<DependencyFamily>().Select(x => $"DependencyFamily_{x}"))
            .Concat(Enum.GetNames<DependencySide>().Select(x => $"DependencySide_{x}"))
            .Concat(Enum.GetNames<DependencyClassification>().Select(x => $"DependencyClassification_{x}"))
            .Concat(Enum.GetNames<DependencyCoverage>().Select(x => $"DependencyCoverage_{x}"))
            .Concat(DependencyEngine.Relations.Select(x => $"Relation_{x}"))
            .Concat(Enum.GetNames<RunChange>().Select(x => $"RunChange_{x}"))
            .Concat(Enum.GetNames<UnitComparison>().Select(x => $"UnitComparison_{x}"))
            .Concat(Enum.GetNames<DecisionKind>().Select(x => $"DecisionKind_{x}"))
            .Concat(Enum.GetNames<CollectionChannel>().Select(x => $"Channel_{x}"))
            .Concat(Enum.GetNames<MappingState>().Concat(Enum.GetNames<AssociationRule>()))
            .Concat(Enum.GetNames<TargetOutcome>().Select(x => $"TargetOutcome_{x}"))
            .Concat(Enum.GetNames<CollisionKind>().Select(x => $"CollisionKind_{x}"))
            .Concat(Enum.GetNames<TargetRuleKind>().Select(x => $"TargetRuleKind_{x}"))
            .Concat(Enum.GetNames<TargetDataState>().Select(x => $"TargetDataState_{x}"))
            .Concat(TargetComparisonRules.Reasons.Select(x => $"TargetReason_{x}"))
            .Concat(TargetComparisonRules.ObjectTypes.Concat(TargetComparisonRules.DomainTypes).Select(x => $"ObjectType_{x}"))
            .Concat(new[] { "group", "mailGroup", "team", "teamChannel", "site", "oneDrive", "mailbox", "sharedMailbox", "resourceMailbox", "servicePrincipal",
                "mobileApp", "deviceConfiguration", "deviceCompliancePolicy", "managedDevice", "device", "user" }.Select(x => $"ObjectType_{x}"));
        foreach (var key in keys)
        {
            text[key].ResourceNotFound.ShouldBeFalse(key);
        }
    }

    [Fact]
    public void Every_supported_report_profile_and_declared_limit_has_a_french_label()
    {
        var text = Services.GetRequiredService<Microsoft.Extensions.Localization.IStringLocalizer<UiStrings>>();
        foreach (var profile in ReportProfiles.Default.Supported)
        {
            text[$"ReportProfile_{profile.Id}"].ResourceNotFound.ShouldBeFalse(profile.Id);
            text[$"ReportProfileHint_{profile.Id}"].ResourceNotFound.ShouldBeFalse(profile.Id);
            foreach (var limit in profile.Coverage.Limits)
            {
                text[$"ReportLimit_{limit.Code}"].ResourceNotFound.ShouldBeFalse(limit.Code);
            }
        }
    }
}
