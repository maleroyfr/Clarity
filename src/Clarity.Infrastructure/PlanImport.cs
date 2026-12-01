using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using Clarity.Contracts;
using Clarity.Core;
using ClosedXML.Excel;

namespace Clarity.Infrastructure;

public enum PlanImportIssue
{
    DefaultPhase, UnknownStatus, UnreadableEffort, UnreadableDate, Truncated, AmbiguousWeek, WaveWithoutDates, UnknownParent, TooManyRows,
    WaveRenamed
}

public sealed record PlanImportWarning(int? Line, PlanImportIssue Issue, string? Value = null);

/// <summary>One element read from the workbook; <see cref="Parent"/> is the index of its phase among the rows.</summary>
public sealed record PlanImportRow(int Line, int? Parent, PlanItemInput Item);

/// <summary>The sheets that look like a timeline, the selected one and what would be imported from it.</summary>
public sealed record PlanImportPreview(IReadOnlyList<string> Sheets, string? Sheet, IReadOnlyList<PlanImportRow> Rows,
    IReadOnlyList<PlanImportWarning> Warnings, bool WeekGrid);

/// <param name="Sheet">The sheet to read; the first sheet with a recognized header when null.</param>
/// <param name="Year">The year of the first week number of a week grid (S16, S17...), which spreadsheets usually omit.</param>
public sealed record PlanImportOptions(string? Sheet, int Year);

/// <summary>
/// Reads a client timeline workbook (.xlsx) in memory. Two layouts are recognized from their header row: a Gantt where task periods are
/// coloured cells under ISO week numbers (S16, S17...) and optional day letters, and a runbook listing tasks, actions, owners, statuses
/// and durations. Rows in bold, or the "Tasks" column of a runbook, open a phase; following rows are its tasks. Formulas are never
/// evaluated: only cached values, formats and fills are read. Nothing is stored or logged.
/// </summary>
public static partial class PlanImport
{
    public const long MaxBytes = 5 * 1024 * 1024;
    private const int HeaderScan = 20;
    private const int MaxRows = 2000;
    private const int MaxColumns = 800;
    private const string File = "planning.xlsx";

    private enum Field { Name, Action, Owner, Status, Effort, Notes, Start, End, Kind, Parent, Wave }

    private static readonly Dictionary<string, Field> Synonyms = new(StringComparer.Ordinal)
    {
        ["tache"] = Field.Name,
        ["taches"] = Field.Name,
        ["taches a accomplir"] = Field.Name,
        ["task"] = Field.Name,
        ["tasks"] = Field.Name,
        ["activite"] = Field.Name,
        ["activites"] = Field.Name,
        ["etape"] = Field.Name,
        ["etapes"] = Field.Name,
        ["libelle"] = Field.Name,
        ["nom"] = Field.Name,
        ["name"] = Field.Name,
        ["intitule"] = Field.Name,
        ["action"] = Field.Action,
        ["actions"] = Field.Action,
        ["responsable"] = Field.Owner,
        ["responsables"] = Field.Owner,
        ["who"] = Field.Owner,
        ["qui"] = Field.Owner,
        ["owner"] = Field.Owner,
        ["acteur"] = Field.Owner,
        ["porteur"] = Field.Owner,
        ["etat"] = Field.Status,
        ["statut"] = Field.Status,
        ["status"] = Field.Status,
        ["avancement"] = Field.Status,
        ["duree"] = Field.Effort,
        ["duration"] = Field.Effort,
        ["charge"] = Field.Effort,
        ["effort"] = Field.Effort,
        ["commentaire"] = Field.Notes,
        ["commentaires"] = Field.Notes,
        ["comment"] = Field.Notes,
        ["comments"] = Field.Notes,
        ["remarque"] = Field.Notes,
        ["remarques"] = Field.Notes,
        ["notes"] = Field.Notes,
        ["note"] = Field.Notes,
        ["debut"] = Field.Start,
        ["date de debut"] = Field.Start,
        ["start"] = Field.Start,
        ["start date"] = Field.Start,
        ["date"] = Field.Start,
        ["fin"] = Field.End,
        ["date de fin"] = Field.End,
        ["end"] = Field.End,
        ["end date"] = Field.End,
        ["echeance"] = Field.End,
        ["type"] = Field.Kind,
        ["nature"] = Field.Kind,
        ["phase"] = Field.Parent,
        ["lot"] = Field.Parent,
        ["parent"] = Field.Parent,
        ["vague"] = Field.Wave,
        ["wave"] = Field.Wave
    };

    private static readonly Dictionary<string, PlanStatus> Statuses = new(StringComparer.Ordinal)
    {
        ["a faire"] = PlanStatus.NotStarted,
        ["todo"] = PlanStatus.NotStarted,
        ["to do"] = PlanStatus.NotStarted,
        ["non demarre"] = PlanStatus.NotStarted,
        ["not started"] = PlanStatus.NotStarted,
        ["planifie"] = PlanStatus.NotStarted,
        ["en cours"] = PlanStatus.InProgress,
        ["in progress"] = PlanStatus.InProgress,
        ["ongoing"] = PlanStatus.InProgress,
        ["wip"] = PlanStatus.InProgress,
        ["termine"] = PlanStatus.Done,
        ["terminee"] = PlanStatus.Done,
        ["fait"] = PlanStatus.Done,
        ["faite"] = PlanStatus.Done,
        ["done"] = PlanStatus.Done,
        ["ok"] = PlanStatus.Done,
        ["complete"] = PlanStatus.Done,
        ["completed"] = PlanStatus.Done,
        ["realise"] = PlanStatus.Done,
        ["valide"] = PlanStatus.Done,
        ["closed"] = PlanStatus.Done,
        ["bloque"] = PlanStatus.Blocked,
        ["bloquee"] = PlanStatus.Blocked,
        ["blocked"] = PlanStatus.Blocked,
        ["en attente"] = PlanStatus.Blocked,
        ["on hold"] = PlanStatus.Blocked,
        ["ko"] = PlanStatus.Blocked
    };

    private static readonly Dictionary<string, PlanItemKind> Kinds = new(StringComparer.Ordinal)
    {
        ["phase"] = PlanItemKind.Phase,
        ["lot"] = PlanItemKind.Phase,
        ["groupe"] = PlanItemKind.Phase,
        ["group"] = PlanItemKind.Phase,
        ["vague"] = PlanItemKind.Wave,
        ["wave"] = PlanItemKind.Wave,
        ["jalon"] = PlanItemKind.Milestone,
        ["milestone"] = PlanItemKind.Milestone,
        ["tache"] = PlanItemKind.Task,
        ["task"] = PlanItemKind.Task,
        ["action"] = PlanItemKind.Task
    };

    public static PlanImportPreview Read(Stream content, PlanImportOptions options)
    {
        ArgumentNullException.ThrowIfNull(content);
        ArgumentNullException.ThrowIfNull(options);
        if (options.Year is < 2000 or > 2099) { throw new ArgumentException("Invalid timeline year."); }
        XLWorkbook workbook;
        try { workbook = new XLWorkbook(content); }
        catch (Exception error) when (error is not OperationCanceledException)
        {
            throw new ContractException("PlanWorkbook", File);
        }
        using (workbook)
        {
            var candidates = new List<(IXLWorksheet Sheet, Layout Layout)>();
            foreach (var sheet in workbook.Worksheets.Where(s => s.Visibility == XLWorksheetVisibility.Visible))
            {
                if (Detect(sheet, options.Year) is { } layout) { candidates.Add((sheet, layout)); }
            }
            var names = candidates.Select(c => c.Sheet.Name).ToList();
            if (candidates.Count == 0) { return new(names, null, [], [], false); }
            var chosen = options.Sheet is null ? candidates[0]
                : candidates.FirstOrDefault(c => string.Equals(c.Sheet.Name, options.Sheet, StringComparison.Ordinal));
            if (chosen.Sheet is null) { throw new ContractException("PlanSheet", File); }
            var warnings = new List<PlanImportWarning>();
            var rows = Rows(chosen.Sheet, chosen.Layout, warnings);
            return new(names, chosen.Sheet.Name, rows, warnings, chosen.Layout.Grid is not null);
        }
    }

    private sealed record GridColumn(int Column, DateOnly Start, DateOnly End);

    private sealed record Layout(int HeaderRow, int DataRow, Dictionary<Field, int> Fields, IReadOnlyList<GridColumn>? Grid, bool AmbiguousWeeks);

    private static Layout? Detect(IXLWorksheet sheet, int year)
    {
        var used = sheet.LastCellUsed();
        if (used is null) { return null; }
        var lastColumn = Math.Min(used.Address.ColumnNumber, MaxColumns);
        var lastRow = Math.Min(used.Address.RowNumber, HeaderScan);
        (int Row, Dictionary<Field, int> Fields)? best = null;
        for (var row = 1; row <= lastRow; row++)
        {
            var fields = new Dictionary<Field, int>();
            for (var column = 1; column <= lastColumn; column++)
            {
                if (Synonyms.TryGetValue(Key(Text(sheet.Cell(row, column))), out var field)) { fields.TryAdd(field, column); }
            }
            if (fields.ContainsKey(Field.Name) && fields.Count >= 2 && (best is null || fields.Count > best.Value.Fields.Count))
            {
                best = (row, fields);
            }
        }
        if (best is not { } header) { return null; }
        var firstGridColumn = header.Fields.Values.Max() + 1;
        var (grid, weekRow, letterRow, ambiguous) = Grid(sheet, header.Row, firstGridColumn, lastColumn, year);
        var dataRow = Math.Max(header.Row, Math.Max(weekRow, letterRow)) + 1;
        return new(header.Row, dataRow, header.Fields, grid, ambiguous);
    }

    /// <summary>Maps the columns right of the text fields to days, from ISO week numbers or date cells in the rows around the header.</summary>
    private static (List<GridColumn>? Columns, int WeekRow, int LetterRow, bool Ambiguous) Grid(IXLWorksheet sheet, int header, int first,
        int last, int firstYear)
    {
        var weekRow = 0;
        var letterRow = 0;
        var ambiguous = false;
        if (first > last) { return (null, 0, 0, false); }
        var bestCount = 0;
        for (var row = Math.Max(1, header - 2); row <= header + 2; row++)
        {
            var count = Enumerable.Range(first, last - first + 1).Count(c => WeekNumber(Head(sheet, row, c)) is not null || HeadDate(Head(sheet, row, c)) is not null);
            if (count > bestCount) { (bestCount, weekRow) = (count, row); }
        }
        if (bestCount == 0) { return (null, 0, 0, false); }
        var dates = Enumerable.Range(first, last - first + 1).Where(c => HeadDate(Head(sheet, weekRow, c)) is not null).ToList();
        if (dates.Count >= Enumerable.Range(first, last - first + 1).Count(c => WeekNumber(Head(sheet, weekRow, c)) is not null) && dates.Count > 0)
        {
            var columns = new List<GridColumn>();
            for (var i = 0; i < dates.Count; i++)
            {
                var start = HeadDate(Head(sheet, weekRow, dates[i]))!.Value;
                var step = i + 1 < dates.Count ? HeadDate(Head(sheet, weekRow, dates[i + 1]))!.Value.DayNumber - start.DayNumber
                    : i > 0 ? start.DayNumber - HeadDate(Head(sheet, weekRow, dates[i - 1]))!.Value.DayNumber : 1;
                columns.Add(new(dates[i], start, start.AddDays(Math.Max(1, step) - 1)));
            }
            return (columns, weekRow, 0, false);
        }
        var letterCount = 0;
        for (var row = Math.Max(1, header - 2); row <= header + 3; row++)
        {
            if (row == weekRow) { continue; }
            var count = Enumerable.Range(first, last - first + 1).Count(c => DayLetter(Text(sheet.Cell(row, c))) is not null);
            if (count > letterCount) { (letterCount, letterRow) = (count, row); }
        }
        var weeks = new List<(int Week, List<int> Columns)>();
        for (var column = first; column <= last; column++)
        {
            var week = WeekNumber(Head(sheet, weekRow, column));
            if (week is not null && (weeks.Count == 0 || !IsSameMerge(sheet, weekRow, column - 1, column))) { weeks.Add((week.Value, [column])); }
            else if (weeks.Count > 0 && (week is not null || letterRow > 0 && DayLetter(Text(sheet.Cell(letterRow, column))) is not null
                || IsSameMerge(sheet, weekRow, column - 1, column)))
            { weeks[^1].Columns.Add(column); }
        }
        var french = letterRow > 0 && Enumerable.Range(first, last - first + 1)
            .Any(c => DayLetter(Text(sheet.Cell(letterRow, c))) is 'L' or 'J' or 'V');
        var sequence = french ? "LMMJVSD" : "MTWTFSS";
        var result = new List<GridColumn>();
        var year = 0;
        var previous = 0;
        for (var w = 0; w < weeks.Count; w++)
        {
            var (week, columns) = weeks[w];
            if (week < previous) { year++; }
            previous = week;
            var targetYear = Math.Min(2099, firstYear + year);
            var monday = DateOnly.FromDateTime(ISOWeek.ToDateTime(targetYear, Math.Min(week, ISOWeek.GetWeeksInYear(targetYear)), DayOfWeek.Monday));
            var letters = letterRow > 0 ? new string([.. columns.Select(c => DayLetter(Text(sheet.Cell(letterRow, c))) ?? '?')]) : "";
            int offset;
            if (letters.Length == columns.Count && !letters.Contains('?', StringComparison.Ordinal))
            {
                var offsets = Enumerable.Range(0, 8 - letters.Length)
                    .Where(o => string.CompareOrdinal(sequence, o, letters, 0, letters.Length) == 0).ToList();
                if (offsets.Count == 0) { ambiguous = true; offset = 0; }
                else { offset = w == 0 && weeks.Count > 1 ? offsets[^1] : offsets[0]; }
                for (var i = 0; i < columns.Count; i++) { result.Add(new(columns[i], monday.AddDays(offset + i), monday.AddDays(offset + i))); }
            }
            else if (columns.Count == 1) { result.Add(new(columns[0], monday, monday.AddDays(6))); }
            else
            {
                if (columns.Count is not (5 or 7)) { ambiguous = true; }
                for (var i = 0; i < columns.Count; i++)
                {
                    var day = monday.AddDays(Math.Min(i, 6));
                    result.Add(new(columns[i], day, day));
                }
            }
        }
        return (result.Count == 0 ? null : result, weekRow, letterRow, ambiguous);
    }

    private static List<PlanImportRow> Rows(IXLWorksheet sheet, Layout layout, List<PlanImportWarning> warnings)
    {
        if (layout.AmbiguousWeeks) { warnings.Add(new(null, PlanImportIssue.AmbiguousWeek)); }
        var rows = new List<PlanImportRow>();
        var phases = new Dictionary<string, int>(StringComparer.CurrentCultureIgnoreCase);
        var waves = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        int? current = null;
        int? fallback = null;
        var last = Math.Min(sheet.LastRowUsed()?.RowNumber() ?? 0, layout.DataRow + MaxRows);
        var f = layout.Fields;
        for (var r = layout.DataRow; r <= last; r++)
        {
            if (rows.Count >= PlanningRules.MaxItems) { warnings.Add(new(r, PlanImportIssue.TooManyRows)); break; }
            var row = sheet.Row(r);
            if (row.IsHidden) { continue; }
            var name = Clip(Value(sheet, r, f, Field.Name), PlanningRules.MaxName, r, warnings);
            var action = f.ContainsKey(Field.Action) ? Clip(Value(sheet, r, f, Field.Action), PlanningRules.MaxName, r, warnings) : "";
            var (start, end) = Period(sheet, r, layout, warnings);
            if (name.Length == 0 && action.Length == 0) { continue; }
            var owner = Clip(Value(sheet, r, f, Field.Owner), PlanningRules.MaxOwner, r, warnings);
            var notes = Clip(Value(sheet, r, f, Field.Notes), PlanningRules.MaxNotes, r, warnings);
            var status = Status(Value(sheet, r, f, Field.Status), r, warnings);
            var effort = f.TryGetValue(Field.Effort, out var effortColumn) ? Effort(sheet.Cell(r, effortColumn), r, warnings) : null;
            var kindText = Key(Value(sheet, r, f, Field.Kind));
            PlanItemKind? declared = Kinds.TryGetValue(kindText, out var k) ? k : null;
            bool group;
            if (f.ContainsKey(Field.Action)) { group = name.Length > 0; }
            else if (declared is not null) { group = declared is PlanItemKind.Phase or PlanItemKind.Wave; }
            else { group = sheet.Cell(r, f[Field.Name]).Style.Font.Bold; }
            if (group)
            {
                var kind = declared == PlanItemKind.Wave ? PlanItemKind.Wave : PlanItemKind.Phase;
                string? wave = null;
                if (kind == PlanItemKind.Wave)
                {
                    wave = ScopeRules.Wave(Value(sheet, r, f, Field.Wave)) ?? ScopeRules.Wave(name);
                    if (start is null || end is null || wave is null) { warnings.Add(new(r, PlanImportIssue.WaveWithoutDates, name)); kind = PlanItemKind.Phase; wave = null; }
                    else if (!waves.Add(wave)) { warnings.Add(new(r, PlanImportIssue.WaveRenamed, wave)); kind = PlanItemKind.Phase; wave = null; }
                }
                var groupNotes = f.ContainsKey(Field.Action) ? "" : notes;
                rows.Add(new(r, null, new(kind, name, start, start is null ? null : end, wave, groupNotes, Status: status,
                    Owner: f.ContainsKey(Field.Action) ? null : NullIfEmpty(owner))));
                current = rows.Count - 1;
                phases.TryAdd(name, current.Value);
                if (action.Length == 0) { continue; }
            }
            var parent = current;
            var parentName = Value(sheet, r, f, Field.Parent);
            if (!group && parentName.Length > 0)
            {
                if (phases.TryGetValue(parentName, out var named)) { parent = named; }
                else { warnings.Add(new(r, PlanImportIssue.UnknownParent, Clip(parentName, PlanningRules.MaxName, r, null))); }
            }
            if (parent is null)
            {
                if (fallback is null)
                {
                    rows.Add(new(r, null, new(PlanItemKind.Phase, Clip(sheet.Name, PlanningRules.MaxName, r, null), null, null, null, "")));
                    fallback = rows.Count - 1;
                    warnings.Add(new(null, PlanImportIssue.DefaultPhase, sheet.Name));
                }
                parent = fallback;
            }
            var taskName = action.Length > 0 ? action : name;
            var milestone = declared == PlanItemKind.Milestone && start is not null;
            rows.Add(new(r, parent, new(milestone ? PlanItemKind.Milestone : PlanItemKind.Task, taskName, start,
                milestone ? null : end, null, notes, Owner: NullIfEmpty(owner), Status: status, EffortMinutes: effort)));
        }
        return rows;
    }

    private static (DateOnly? Start, DateOnly? End) Period(IXLWorksheet sheet, int r, Layout layout, List<PlanImportWarning> warnings)
    {
        DateOnly? start = null;
        DateOnly? end = null;
        if (layout.Fields.TryGetValue(Field.Start, out var startColumn)) { start = Date(sheet.Cell(r, startColumn), r, warnings); }
        if (layout.Fields.TryGetValue(Field.End, out var endColumn)) { end = Date(sheet.Cell(r, endColumn), r, warnings); }
        if (start is null && layout.Grid is not null)
        {
            foreach (var column in layout.Grid.Where(g => IsFilled(sheet.Cell(r, g.Column))))
            {
                if (start is null || column.Start < start) { start = column.Start; }
                if (end is null || column.End > end) { end = column.End; }
            }
        }
        if (start is null) { return (null, null); }
        if (end < start) { warnings.Add(new(r, PlanImportIssue.UnreadableDate)); end = start; }
        return (start, end);
    }

    private static DateOnly? Date(IXLCell cell, int r, List<PlanImportWarning> warnings)
    {
        var value = cell.CachedValue;
        if (value.IsDateTime) { return InRange(DateOnly.FromDateTime(value.GetDateTime()), r, warnings); }
        if (value.IsNumber && cell.Style.NumberFormat.NumberFormatId is >= 14 and <= 22 or >= 165)
        {
            try { return InRange(DateOnly.FromDateTime(DateTime.FromOADate(value.GetNumber())), r, warnings); }
            catch (ArgumentException) { }
        }
        var text = Text(cell);
        if (text.Length == 0) { return null; }
        string[] formats = ["dd/MM/yyyy", "d/M/yyyy", "yyyy-MM-dd", "dd/MM/yy", "d MMMM yyyy"];
        if (DateOnly.TryParseExact(text, formats, CultureInfo.GetCultureInfo("fr-FR"), DateTimeStyles.None, out var parsed))
        {
            return InRange(parsed, r, warnings);
        }
        warnings.Add(new(r, PlanImportIssue.UnreadableDate, Clip(text, 40, r, null)));
        return null;
    }

    private static DateOnly? InRange(DateOnly date, int r, List<PlanImportWarning> warnings)
    {
        if (date.Year is >= 2000 and <= 2100) { return date; }
        warnings.Add(new(r, PlanImportIssue.UnreadableDate));
        return null;
    }

    private static int? Effort(IXLCell cell, int r, List<PlanImportWarning> warnings)
    {
        var value = cell.CachedValue;
        double? minutes = null;
        if (value.IsTimeSpan) { minutes = value.GetTimeSpan().TotalMinutes; }
        else if (value.IsDateTime)
        {
            var date = value.GetDateTime();
            if (date < new DateTime(1900, 1, 2)) { minutes = (date - new DateTime(1899, 12, 30)).TotalMinutes; }
        }
        else if (value.IsNumber)
        {
            var format = cell.Style.NumberFormat.Format ?? "";
            var time = format.Contains('h', StringComparison.OrdinalIgnoreCase) || cell.Style.NumberFormat.NumberFormatId is 18 or 19 or 20 or 21 or 46;
            minutes = value.GetNumber() * (time ? 1440 : 60);
        }
        else
        {
            var text = Text(cell);
            if (text.Length == 0) { return null; }
            if (double.TryParse(text.Replace(',', '.'), NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var hours))
            {
                minutes = hours * 60;
            }
            else if (PlanningRules.TryParseEffort(text, out var parsed)) { return parsed; }
        }
        if (minutes is { } m && m >= 0 && m <= PlanningRules.MaxEffortMinutes) { return (int)Math.Round(m); }
        warnings.Add(new(r, PlanImportIssue.UnreadableEffort, Clip(Text(cell), 40, r, null)));
        return null;
    }

    private static PlanStatus Status(string text, int r, List<PlanImportWarning> warnings)
    {
        var key = Key(text);
        if (key.Length == 0) { return PlanStatus.NotStarted; }
        if (Statuses.TryGetValue(key, out var status)) { return status; }
        if (key.EndsWith('%') && int.TryParse(key[..^1].Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out var percent))
        {
            return percent switch { 0 => PlanStatus.NotStarted, >= 100 => PlanStatus.Done, _ => PlanStatus.InProgress };
        }
        warnings.Add(new(r, PlanImportIssue.UnknownStatus, Clip(text, 40, r, null)));
        return PlanStatus.NotStarted;
    }

    /// <summary>A cell coloured by the author: a fill pattern whose colour is not white or the default background.</summary>
    private static bool IsFilled(IXLCell cell)
    {
        var fill = cell.Style.Fill;
        if (fill.PatternType == XLFillPatternValues.None) { return false; }
        var color = fill.PatternType == XLFillPatternValues.Solid ? fill.BackgroundColor : fill.PatternColor;
        return color.ColorType switch
        {
            XLColorType.Color => color.Color is { A: > 0 } c && (c.R < 245 || c.G < 245 || c.B < 245),
            XLColorType.Theme => !(color.ThemeColor is XLThemeColor.Background1 && Math.Abs(color.ThemeTint) < 0.01),
            XLColorType.Indexed => color.Indexed is not (64 or 65 or 1 or 9),
            _ => true
        };
    }

    private static string Value(IXLWorksheet sheet, int r, Dictionary<Field, int> fields, Field field) =>
        fields.TryGetValue(field, out var column) ? Text(sheet.Cell(r, column)) : "";

    private static IXLCell Head(IXLWorksheet sheet, int row, int column)
    {
        var cell = sheet.Cell(row, column);
        return cell.IsMerged() ? cell.MergedRange().FirstCell() : cell;
    }

    private static bool IsSameMerge(IXLWorksheet sheet, int row, int left, int right) =>
        left >= 1 && sheet.Cell(row, right).IsMerged() && sheet.Cell(row, left).IsMerged()
        && sheet.Cell(row, right).MergedRange().RangeAddress.Equals(sheet.Cell(row, left).MergedRange().RangeAddress);

    private static int? WeekNumber(IXLCell cell)
    {
        var match = WeekPattern().Match(Key(Text(cell)));
        return match.Success && int.Parse(match.Groups[1].Value, CultureInfo.InvariantCulture) is var week and >= 1 and <= 53 ? week : null;
    }

    private static DateOnly? HeadDate(IXLCell cell)
    {
        var value = cell.CachedValue;
        return value.IsDateTime && value.GetDateTime().Year is >= 2000 and <= 2100 ? DateOnly.FromDateTime(value.GetDateTime()) : null;
    }

    private static char? DayLetter(string text) => text.Trim() is [var c] && char.ToUpperInvariant(c) is var u && "LMJVSDTWF".Contains(u) ? u : null;

    private static string Text(IXLCell cell)
    {
        var value = cell.CachedValue;
        var text = value.IsBlank ? "" : value.IsText ? value.GetText() : cell.GetFormattedString();
        return string.Join(' ', text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
    }

    /// <summary>Lower-case text without accents or trailing punctuation, for header and value synonyms.</summary>
    private static string Key(string text)
    {
        var decomposed = text.Trim().TrimEnd(':', '.', '*').Trim().ToLowerInvariant().Normalize(NormalizationForm.FormD);
        var builder = new StringBuilder(decomposed.Length);
        foreach (var c in decomposed.Where(c => CharUnicodeInfo.GetUnicodeCategory(c) != UnicodeCategory.NonSpacingMark))
        {
            builder.Append(c is '\'' or '’' ? ' ' : c);
        }
        return string.Join(' ', builder.ToString().Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
    }

    private static string Clip(string text, int max, int r, List<PlanImportWarning>? warnings)
    {
        if (text.Length <= max) { return text; }
        warnings?.Add(new(r, PlanImportIssue.Truncated));
        return text[..max].TrimEnd();
    }

    private static string? NullIfEmpty(string text) => text.Length == 0 ? null : text;

    [GeneratedRegex(@"^(?:s|w|sem|semaine|wk|week)\s*\.?\s*(\d{1,2})$")]
    private static partial Regex WeekPattern();
}
