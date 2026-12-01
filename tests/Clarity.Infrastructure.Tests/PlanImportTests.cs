using Clarity.Contracts;
using Clarity.Core;
using ClosedXML.Excel;
using Shouldly;

namespace Clarity.Infrastructure.Tests;

public sealed class PlanImportTests
{
    [Fact]
    public void WeekGridReadsBoldGroupsAndFilledDaysUnderIsoWeeks()
    {
        using var workbook = new XLWorkbook();
        var sheet = workbook.AddWorksheet("Chronogramme");
        sheet.Cell(1, 4).Value = "S16";
        sheet.Range(1, 4, 1, 8).Merge();
        sheet.Cell(1, 9).Value = "S17";
        sheet.Range(1, 9, 1, 13).Merge();
        sheet.Cell(2, 1).Value = "Tâches à accomplir";
        sheet.Cell(2, 2).Value = "Responsable";
        sheet.Cell(2, 3).Value = "Etat";
        string[] letters = ["L", "M", "M", "J", "V"];
        for (var i = 0; i < 10; i++) { sheet.Cell(2, 4 + i).Value = letters[i % 5]; }
        sheet.Cell(3, 1).Value = "Cadrage";
        sheet.Cell(3, 1).Style.Font.Bold = true;
        Fill(sheet, 3, 4, 8);
        sheet.Cell(4, 1).Value = "Kick-off";
        sheet.Cell(4, 2).Value = "Equipe A";
        sheet.Cell(4, 3).Value = "Terminé";
        Fill(sheet, 4, 5, 5);
        sheet.Cell(5, 1).Value = "Atelier";
        sheet.Cell(5, 3).Value = "en cours";
        Fill(sheet, 5, 9, 10);
        sheet.Cell(6, 1).Value = "Revue";
        sheet.Cell(6, 3).Value = "peut-être";

        var preview = PlanImport.Read(Save(workbook), new(null, 2026));

        (preview.Sheet, preview.WeekGrid).ShouldBe(("Chronogramme", true));
        preview.Rows.Select(r => (r.Parent, r.Item.Kind, r.Item.Name, r.Item.StartDate, r.Item.EndDate, r.Item.Status)).ShouldBe([
            (null, PlanItemKind.Phase, "Cadrage", new DateOnly(2026, 4, 13), new DateOnly(2026, 4, 17), PlanStatus.NotStarted),
            (0, PlanItemKind.Task, "Kick-off", new DateOnly(2026, 4, 14), new DateOnly(2026, 4, 14), PlanStatus.Done),
            (0, PlanItemKind.Task, "Atelier", new DateOnly(2026, 4, 20), new DateOnly(2026, 4, 21), PlanStatus.InProgress),
            (0, PlanItemKind.Task, "Revue", null, null, PlanStatus.NotStarted)]);
        preview.Rows[1].Item.Owner.ShouldBe("Equipe A");
        preview.Warnings.ShouldBe([new PlanImportWarning(6, PlanImportIssue.UnknownStatus, "peut-être")]);
        foreach (var row in preview.Rows) { Should.NotThrow(() => PlanningRules.Normalize(row.Item with { ParentId = row.Parent is null ? null : Guid.NewGuid() })); }
    }

    [Fact]
    public void RunbookReadsPhasesActionsAndDurations()
    {
        using var workbook = new XLWorkbook();
        var sheet = workbook.AddWorksheet("Runbook");
        string[] headers = ["Tasks", "Actions", "Who", "Status", "Duration", "Comments"];
        for (var i = 0; i < headers.Length; i++) { sheet.Cell(1, i + 1).Value = headers[i]; }
        sheet.Cell(2, 1).Value = "Pre-cutover";
        sheet.Cell(2, 2).Value = "Freeze changes";
        sheet.Cell(2, 3).Value = "Ops";
        sheet.Cell(2, 4).Value = "Done";
        sheet.Cell(2, 5).Value = TimeSpan.FromMinutes(5);
        sheet.Cell(2, 5).Style.NumberFormat.Format = "h:mm";
        sheet.Cell(3, 2).Value = "Run delta sync";
        sheet.Cell(3, 4).Value = "WIP";
        sheet.Cell(3, 5).Value = "4:00";
        sheet.Cell(3, 6).Value = "Check the report";
        sheet.Cell(4, 1).Value = "Cutover";
        sheet.Cell(4, 2).Value = "Switch MX";
        sheet.Cell(4, 5).Value = 1.5;

        var preview = PlanImport.Read(Save(workbook), new(null, 2026));

        preview.WeekGrid.ShouldBeFalse();
        preview.Rows.Select(r => (r.Parent, r.Item.Kind, r.Item.Name, r.Item.Status, r.Item.EffortMinutes)).ShouldBe([
            (null, PlanItemKind.Phase, "Pre-cutover", PlanStatus.Done, null),
            (0, PlanItemKind.Task, "Freeze changes", PlanStatus.Done, 5),
            (0, PlanItemKind.Task, "Run delta sync", PlanStatus.InProgress, 240),
            (null, PlanItemKind.Phase, "Cutover", PlanStatus.NotStarted, null),
            (3, PlanItemKind.Task, "Switch MX", PlanStatus.NotStarted, 90)]);
        (preview.Rows[1].Item.Owner, preview.Rows[2].Item.Notes).ShouldBe(("Ops", "Check the report"));
        preview.Warnings.ShouldBeEmpty();
        Should.Throw<ContractException>(() => PlanImport.Read(Save(workbook), new("Absente", 2026))).Code.ShouldBe("PlanSheet");
    }

    [Fact]
    public void UnreadableFilesAreRejectedAndUnrelatedSheetsIgnored()
    {
        var error = Should.Throw<ContractException>(() => PlanImport.Read(new MemoryStream("not a workbook"u8.ToArray()), new(null, 2026)));
        error.Code.ShouldBe("PlanWorkbook");

        using var workbook = new XLWorkbook();
        workbook.AddWorksheet("Budget").Cell(1, 1).Value = "Montant";
        var preview = PlanImport.Read(Save(workbook), new(null, 2026));
        (preview.Sheets.Count, preview.Sheet, preview.Rows.Count).ShouldBe((0, (string?)null, 0));
    }

    private static void Fill(IXLWorksheet sheet, int row, int first, int last) =>
        sheet.Range(row, first, row, last).Style.Fill.BackgroundColor = XLColor.FromArgb(0x4F, 0x81, 0xBD);

    private static MemoryStream Save(XLWorkbook workbook)
    {
        var stream = new MemoryStream();
        workbook.SaveAs(stream);
        stream.Position = 0;
        return stream;
    }
}
