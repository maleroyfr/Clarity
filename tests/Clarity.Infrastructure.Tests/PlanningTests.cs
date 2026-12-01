using Clarity.Core;
using Clarity.Infrastructure;
using ClosedXML.Excel;
using Microsoft.EntityFrameworkCore;
using Shouldly;

namespace Clarity.Infrastructure.Tests;

public sealed class PlanningTests
{
    private static readonly DateOnly Start = new(2026, 3, 2);

    [SqlFact]
    public async Task TimelineIsIdempotentVersionedAcyclicScopedAndReadOnlyForReaders()
    {
        await using var fixture = await DiscoveryFixture.CreateAsync();
        var project = fixture.Project.Id;
        var plan = Service(fixture);
        var operation = Guid.NewGuid();
        var framing = new PlanSaveInput(operation, null, 0, new(PlanItemKind.Phase, " Cadrage ", Start, Start.AddDays(10), "ignored", null));
        var phase = await plan.SaveAsync(project, framing);
        (await plan.SaveAsync(project, framing)).ShouldBe(phase);
        await Should.ThrowAsync<ConflictException>(() => plan.SaveAsync(project, framing with { Item = framing.Item with { Name = "Other" } }));
        var wave = await plan.SaveAsync(project, new(Guid.NewGuid(), null, 0, new(PlanItemKind.Wave, "Pilote", Start.AddDays(5), Start.AddDays(12),
            "Vague 1", null)));
        await Should.ThrowAsync<ConflictException>(() => plan.SaveAsync(project, new(Guid.NewGuid(), null, 0,
            new(PlanItemKind.Wave, "Doublon", Start, Start.AddDays(1), "Vague 1", null))));
        var golive = await plan.SaveAsync(project, new(Guid.NewGuid(), null, 0, new(PlanItemKind.Milestone, "Go", Start.AddDays(20), null, null, null)));
        await Should.ThrowAsync<ConflictException>(() => plan.SaveAsync(project, new(Guid.NewGuid(), phase, 0,
            new(PlanItemKind.Phase, "Cadrage", Start, Start.AddDays(11), null, null))));

        var edge = Guid.NewGuid();
        await plan.AddDependencyAsync(project, edge, phase, wave);
        await plan.AddDependencyAsync(project, edge, phase, wave);
        await plan.AddDependencyAsync(project, Guid.NewGuid(), wave, golive);
        await Should.ThrowAsync<ArgumentException>(() => plan.AddDependencyAsync(project, Guid.NewGuid(), golive, phase));


        var rows = (await plan.ListAsync(project, new())).Items;
        rows.Select(r => r.Name).ShouldBe(["Cadrage", "Pilote", "Go"]);
        rows[0].WaveLabel.ShouldBeNull();
        rows[1].StartsEarly.ShouldBeTrue();
        rows[1].Predecessors.ShouldBe(["Cadrage"]);
        rows[2].StartsEarly.ShouldBeFalse();
        var snapshot = await plan.SnapshotAsync(project, Start.AddDays(6));
        (snapshot.Current.Count, snapshot.Next?.Id, snapshot.Total).ShouldBe((2, (Guid?)golive, 3));

        var other = new Project { WorkspaceId = fixture.Workspace.Id, Name = "Synthetic other" };
        await using (var db = await fixture.Factory.CreateDbContextAsync())
        {
            db.Projects.Add(other);
            await db.SaveChangesAsync();
        }
        await Should.ThrowAsync<AccessDeniedException>(() => plan.AddDependencyAsync(other.Id, Guid.NewGuid(), phase, wave));
        await Should.ThrowAsync<AccessDeniedException>(() => plan.SaveAsync(other.Id, new(Guid.NewGuid(), phase, 1,
            new(PlanItemKind.Phase, "Stolen", Start, Start, null, null))));
        await plan.DeleteAsync(other.Id, phase, 1);
        (await plan.ReadAsync(other.Id)).Items.ShouldBeEmpty();

        await plan.DeleteAsync(project, wave, 1);
        var state = await plan.ReadAsync(project);
        state.Items.Select(i => i.Id).ShouldBe([phase, golive]);
        state.Dependencies.ShouldBeEmpty();

        await using (var db = await fixture.Factory.CreateDbContextAsync())
        {
            await db.Members.ExecuteUpdateAsync(update => update.SetProperty(x => x.Role, WorkspaceRole.Reader));
            (await db.AuditEvents.CountAsync(a => a.Action.StartsWith("Plan"))).ShouldBe(6);
        }
        (await plan.ListAsync(project, new())).TotalCount.ShouldBe(2);
        await Should.ThrowAsync<AccessDeniedException>(() => plan.SaveAsync(project, new(Guid.NewGuid(), null, 0,
            new(PlanItemKind.Milestone, "Reader", Start, null, null, null))));
        await Should.ThrowAsync<AccessDeniedException>(() => plan.DeleteAsync(project, phase, 1));
    }

    [SqlFact]
    public async Task TimelineEditsSupersedePendingExportsAndTheWorkbookListsWaveScope()
    {
        await using var fixture = await DiscoveryFixture.CreateAsync();
        var ids = await ScopeTests.PublishAsync(fixture);
        var project = fixture.Project.Id;
        var plan = Service(fixture);
        var store = new MemoryExportStore();
        var exports = ExportTests.Service(fixture, store);
        await ScopeTests.Service(fixture).ApplyAsync(project, new(Guid.NewGuid(), ScopeValue.Include, "Vague 1", "Selected", ObjectIds: [ids["alice"]]), 1);
        var stale = await exports.LaunchAsync(project, new(Guid.NewGuid(), new(EnvironmentRole.Source)));
        var phase = await plan.SaveAsync(project, new(Guid.NewGuid(), null, 0, new(PlanItemKind.Phase, "Cadrage", Start, Start.AddDays(4), null, null)));
        var wave = await plan.SaveAsync(project, new(Guid.NewGuid(), null, 0, new(PlanItemKind.Wave, "Pilote", Start.AddDays(5), Start.AddDays(12),
            "Vague 1", "=1+1")));
        await plan.AddDependencyAsync(project, Guid.NewGuid(), phase, wave);
        (await ExportTests.ProcessAsync(fixture, store)).ShouldBeTrue();
        var failed = (await exports.PageAsync(project, EnvironmentRole.Source, new())).Items.Single(x => x.Id == stale);
        (failed.State, failed.ErrorCode).ShouldBe((CollectionRunState.Failed, (string?)"SelectionSuperseded"));

        var current = await exports.LaunchAsync(project, new(Guid.NewGuid(), new(EnvironmentRole.Source, Wave: "Vague 2")));
        (await ExportTests.ProcessAsync(fixture, store)).ShouldBeTrue();
        var completed = (await exports.PageAsync(project, EnvironmentRole.Source, new())).Items.Single(x => x.Id == current);
        completed.State.ShouldBe(CollectionRunState.Completed);
        await using var stream = (await exports.DownloadAsync(project, current,
            completed.Artifacts.Single(a => a.Kind == ExportArtifactKind.Workbook).Id)).Content;
        using var workbook = new XLWorkbook(stream);
        var rows = workbook.Worksheet("Export_Sheet_Planning").RowsUsed(XLCellsUsedOptions.Contents).Skip(1).ToList();
        rows.Select(r => r.Cell(2).GetString()).ShouldBe(["Cadrage", "Pilote"]);
        rows[1].Cell(6).GetString().ShouldBe("Vague 1");
        rows[1].Cells(10, 13).Select(c => c.GetString()).ShouldBe(["1", "0", "Cadrage", "=1+1"]);
        rows[1].Cell(13).HasFormula.ShouldBeFalse();
    }

    [SqlFact]
    public async Task WorkbookImportIsReplayableReplacesOnRequestAndKeepsTasksOutOfTheOverview()
    {
        await using var fixture = await DiscoveryFixture.CreateAsync();
        var project = fixture.Project.Id;
        var plan = Service(fixture);
        var manual = await plan.SaveAsync(project, new(Guid.NewGuid(), null, 0, new(PlanItemKind.Wave, "Pilote", Start, Start.AddDays(4),
            "Vague 1", null)));
        var options = new PlanImportOptions(null, 2026);

        var preview = await plan.PreviewImportAsync(project, Runbook(), options, replace: false);
        preview.Rows.Select(r => (r.Item.Kind, r.Item.Name)).ShouldBe([(PlanItemKind.Phase, "Cadrage"), (PlanItemKind.Task, "Kick-off"),
            (PlanItemKind.Task, "Atelier")]);
        (await plan.ReadAsync(project)).Items.Count.ShouldBe(1);

        var operation = Guid.NewGuid();
        (await plan.ImportAsync(project, operation, Runbook(), options, replace: false)).ShouldBe(3);
        (await plan.ImportAsync(project, operation, Runbook(), options, replace: false)).ShouldBe(3);
        var items = (await plan.ReadAsync(project)).Items;
        items.Count.ShouldBe(4);
        var phase = items.Single(i => i.Name == "Cadrage");
        items.Where(i => i.Kind == PlanItemKind.Task).ShouldAllBe(i => i.ParentId == phase.Id);
        items.Single(i => i.Name == "Kick-off").ShouldSatisfyAllConditions(
            i => i.Owner.ShouldBe("Equipe A"), i => i.Status.ShouldBe(PlanStatus.Done), i => i.EffortMinutes.ShouldBe(90));
        var snapshot = await plan.SnapshotAsync(project, Start.AddDays(1));
        (snapshot.Current.Select(i => i.Id).Single(), snapshot.Total).ShouldBe((manual, 4));

        await plan.DeleteAsync(project, phase.Id, phase.Revision);
        (await plan.ReadAsync(project)).Items.Select(i => i.Id).ShouldBe([manual]);

        (await plan.ImportAsync(project, Guid.NewGuid(), Runbook(), options, replace: true)).ShouldBe(3);
        (await plan.ReadAsync(project)).Items.ShouldNotContain(i => i.Id == manual);
        await using (var db = await fixture.Factory.CreateDbContextAsync())
        {
            (await db.AuditEvents.CountAsync(a => a.Action == "Plan.Imported")).ShouldBe(1);
            (await db.AuditEvents.CountAsync(a => a.Action == "Plan.Replaced")).ShouldBe(1);
            await db.Members.ExecuteUpdateAsync(update => update.SetProperty(x => x.Role, WorkspaceRole.Reader));
        }
        await Should.ThrowAsync<AccessDeniedException>(() => plan.ImportAsync(project, Guid.NewGuid(), Runbook(), options, replace: false));
        await Should.ThrowAsync<AccessDeniedException>(() => plan.PreviewImportAsync(project, Runbook(), options, replace: false));
    }

    private static MemoryStream Runbook()
    {
        using var workbook = new XLWorkbook();
        var sheet = workbook.AddWorksheet("Runbook");
        string[] headers = ["Tasks", "Actions", "Who", "Status", "Duration"];
        for (var i = 0; i < headers.Length; i++) { sheet.Cell(1, i + 1).Value = headers[i]; }
        sheet.Cell(2, 1).Value = "Cadrage";
        sheet.Cell(2, 2).Value = "Kick-off";
        sheet.Cell(2, 3).Value = "Equipe A";
        sheet.Cell(2, 4).Value = "Fait";
        sheet.Cell(2, 5).Value = "1:30";
        sheet.Cell(3, 2).Value = "Atelier";
        var stream = new MemoryStream();
        workbook.SaveAs(stream);
        stream.Position = 0;
        return stream;
    }
    internal static PlanningService Service(DiscoveryFixture fixture) => new(fixture.Factory, fixture.Access, fixture.Scope);
}
