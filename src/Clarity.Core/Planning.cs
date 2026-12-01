using System.Globalization;

namespace Clarity.Core;

public enum PlanItemKind { Phase, Wave, Milestone, Task }

public enum PlanStatus { NotStarted, InProgress, Done, Blocked }

/// <summary>
/// An element of the project timeline. A phase or a migration wave groups tasks and spans a period, a milestone is a single date
/// and a task is an action of a phase or wave, with an owner, a status and an estimated effort. Phases and tasks may stay undated,
/// as in a cutover runbook. A wave is linked to scope decisions by its <see cref="WaveLabel"/>, which uses the same normalization as
/// <see cref="ScopeDecision.Wave"/>.
/// </summary>
public sealed class PlanItem : WorkspaceEntity
{
    public Guid ProjectId { get; init; }
    public PlanItemKind Kind { get; set; }
    public required string Name { get; set; }
    public string Notes { get; set; } = "";
    public DateOnly? StartDate { get; set; }
    public DateOnly? EndDate { get; set; }
    public string? WaveLabel { get; set; }
    /// <summary>The phase or wave a task or milestone belongs to; phases and waves are top-level.</summary>
    public Guid? ParentId { get; set; }
    public string? Owner { get; set; }
    public PlanStatus Status { get; set; }
    public int? EffortMinutes { get; set; }
    /// <summary>Order among the elements of the same parent, as in the source spreadsheet; dates order top-level elements first.</summary>
    public int Position { get; set; }
    public long Revision { get; set; }
    /// <summary>The client operation that produced the current revision, so a replayed save is recognized.</summary>
    public Guid OperationId { get; set; }
    public DateTimeOffset UpdatedAtUtc { get; set; }
}

/// <summary>A finish-to-start dependency: the successor is expected to start once the predecessor has ended.</summary>
public sealed class PlanDependency : WorkspaceEntity
{
    public Guid ProjectId { get; init; }
    public Guid PredecessorId { get; init; }
    public Guid SuccessorId { get; init; }
}

public sealed record PlanItemInput(PlanItemKind Kind, string Name, DateOnly? StartDate, DateOnly? EndDate, string? WaveLabel, string? Notes,
    Guid? ParentId = null, string? Owner = null, PlanStatus Status = PlanStatus.NotStarted, int? EffortMinutes = null);

public static partial class PlanningRules
{
    public const int MaxItems = 500;
    public const int MaxNotes = 2000;
    public const int MaxName = 200;
    public const int MaxOwner = 200;
    /// <summary>About one thousand hours, far above any single action of a runbook.</summary>
    public const int MaxEffortMinutes = 60_000;
    private static readonly DateOnly Earliest = new(2000, 1, 1);
    private static readonly DateOnly Latest = new(2100, 12, 31);

    /// <summary>
    /// Validates and normalizes an input. A milestone has one date, a wave a start and an end; a phase or task is either undated or
    /// starts on a date and ends on or after it (a task without an end lasts one day). Only tasks and milestones have a parent, and a
    /// task always has one.
    /// </summary>
    public static PlanItemInput Normalize(PlanItemInput input)
    {
        ArgumentNullException.ThrowIfNull(input);
        var name = Collapse(input.Name);
        var notes = input.Notes?.Trim() ?? "";
        var owner = Collapse(input.Owner);
        if (!Enum.IsDefined(input.Kind) || !Enum.IsDefined(input.Status) || name.Length is < 1 or > MaxName || notes.Length > MaxNotes
            || owner.Length > MaxOwner || input.EffortMinutes is < 0 or > MaxEffortMinutes || input.ParentId == Guid.Empty
            || !InRange(input.StartDate) || !InRange(input.EndDate))
        {
            throw new ArgumentException("Invalid timeline element.");
        }
        var start = input.StartDate;
        var end = input.Kind switch
        {
            PlanItemKind.Milestone => null,
            PlanItemKind.Task when start is not null => input.EndDate ?? start,
            _ => input.EndDate
        };
        var dated = input.Kind switch
        {
            PlanItemKind.Milestone => start is not null,
            PlanItemKind.Wave => start is not null && end >= start,
            _ => start is null ? end is null : end >= start
        };
        if (!dated) { throw new ArgumentException("The dates of the timeline element are inconsistent."); }
        var parent = input.Kind is PlanItemKind.Task or PlanItemKind.Milestone ? input.ParentId : null;
        if (input.Kind == PlanItemKind.Task && parent is null) { throw new ArgumentException("A task belongs to a phase or a wave."); }
        var wave = input.Kind == PlanItemKind.Wave ? ScopeRules.Wave(input.WaveLabel) : null;
        if (input.Kind == PlanItemKind.Wave && wave is null)
        {
            throw new ArgumentException("A wave needs the label used by scope decisions.");
        }
        return new(input.Kind, name, start, end, wave, notes, parent, owner.Length == 0 ? null : owner, input.Status, input.EffortMinutes);
    }

    public static void Validate(PlanItem item)
    {
        var normalized = Normalize(Input(item));
        if (!Matches(item, normalized) || item.Position < 0 || item.Revision < 1 || item.OperationId == Guid.Empty
            || item.ProjectId == Guid.Empty || item.ParentId == item.Id)
        {
            throw new ArgumentException("Invalid timeline element.");
        }
    }

    public static PlanItemInput Input(PlanItem item) =>
        new(item.Kind, item.Name, item.StartDate, item.EndDate, item.WaveLabel, item.Notes, item.ParentId, item.Owner, item.Status, item.EffortMinutes);

    public static bool Matches(PlanItem item, PlanItemInput normalized) => Input(item) == normalized with { Notes = normalized.Notes ?? "" };

    /// <summary>Whether a parent may hold children: only top-level phases and waves group tasks and milestones.</summary>
    public static bool CanParent(PlanItem parent) => parent.Kind is PlanItemKind.Phase or PlanItemKind.Wave && parent.ParentId is null;

    public static DateOnly? End(PlanItem item) => item.EndDate ?? item.StartDate;

    /// <summary>Whether adding the edge would close a cycle, given the existing finish-to-start edges.</summary>
    public static bool CreatesCycle(IEnumerable<(Guid Predecessor, Guid Successor)> edges, Guid predecessor, Guid successor)
    {
        if (predecessor == successor) { return true; }
        var next = edges.ToLookup(e => e.Predecessor, e => e.Successor);
        var seen = new HashSet<Guid>();
        var pending = new Stack<Guid>([successor]);
        while (pending.TryPop(out var current))
        {
            if (current == predecessor) { return true; }
            if (!seen.Add(current)) { continue; }
            foreach (var following in next[current]) { pending.Push(following); }
        }
        return false;
    }

    /// <summary>Dated successors that start before their dated predecessor ends; reported as warnings, never blocking a save.</summary>
    public static IReadOnlySet<Guid> EarlyStarts(IReadOnlyCollection<PlanItem> items, IEnumerable<PlanDependency> dependencies)
    {
        var byId = items.ToDictionary(i => i.Id);
        return dependencies
            .Where(d => byId.TryGetValue(d.PredecessorId, out var before) && byId.TryGetValue(d.SuccessorId, out var after)
                && after.StartDate < End(before))
            .Select(d => d.SuccessorId).ToHashSet();
    }

    /// <summary>The dated elements in progress on <paramref name="today"/> and the next dated element that starts after it.</summary>
    public static PlanSnapshot Snapshot(IEnumerable<PlanItem> items, DateOnly today)
    {
        var all = items.ToList();
        var ordered = all.Where(i => i.StartDate is not null).OrderBy(i => i.StartDate).ThenBy(i => i.Kind)
            .ThenBy(i => i.Name, StringComparer.Ordinal).ToList();
        return new(ordered.Where(i => i.StartDate <= today && End(i) >= today).ToList(), ordered.FirstOrDefault(i => i.StartDate > today),
            all.Count);
    }

    /// <summary>
    /// Orders elements as an outline: top-level elements by date (undated last) then position, each followed by its children by position.
    /// </summary>
    public static IReadOnlyList<PlanItem> Outline(IEnumerable<PlanItem> items)
    {
        var all = items.ToList();
        var ids = all.Select(i => i.Id).ToHashSet();
        var children = all.Where(i => i.ParentId is { } p && ids.Contains(p)).ToLookup(i => i.ParentId!.Value);
        var result = new List<PlanItem>(all.Count);
        foreach (var root in all.Where(i => i.ParentId is not { } p || !ids.Contains(p))
            .OrderBy(i => i.StartDate is null).ThenBy(i => i.StartDate).ThenBy(i => i.Position).ThenBy(i => i.Name, StringComparer.Ordinal)
            .ThenBy(i => i.Id))
        {
            result.Add(root);
            result.AddRange(children[root.Id].OrderBy(i => i.Position).ThenBy(i => i.StartDate).ThenBy(i => i.Id));
        }
        return result;
    }

    /// <summary>The period of an element, or of its dated children when a phase or wave is itself undated.</summary>
    public static (DateOnly Start, DateOnly End)? Span(PlanItem item, IEnumerable<PlanItem> children)
    {
        if (item.StartDate is { } start) { return (start, End(item)!.Value); }
        var dated = children.Where(c => c.StartDate is not null).ToList();
        return dated.Count == 0 ? null : (dated.Min(c => c.StartDate!.Value), dated.Max(c => End(c)!.Value));
    }

    /// <summary>Formats an effort as hours and minutes, the convention of migration runbooks (0:05, 4:00).</summary>
    public static string FormatEffort(int minutes) => string.Create(CultureInfo.InvariantCulture, $"{minutes / 60}:{minutes % 60:00}");

    /// <summary>Reads an effort written as "h:mm", "1h30", "2h", "45 min" or a number of minutes.</summary>
    public static bool TryParseEffort(string? text, out int minutes)
    {
        minutes = 0;
        var value = (text ?? "").Trim().ToLowerInvariant().Replace(" ", "", StringComparison.Ordinal);
        var match = EffortPattern().Match(value);
        if (!match.Success) { return false; }
        int total;
        if (match.Groups["plain"].Success) { total = int.Parse(match.Groups["plain"].Value, CultureInfo.InvariantCulture); }
        else
        {
            var mins = match.Groups["m"].Success ? int.Parse(match.Groups["m"].Value, CultureInfo.InvariantCulture) : 0;
            if (mins >= 60) { return false; }
            total = int.Parse(match.Groups["h"].Value, CultureInfo.InvariantCulture) * 60 + mins;
        }
        if (total > MaxEffortMinutes) { return false; }
        minutes = total;
        return true;
    }

    [System.Text.RegularExpressions.GeneratedRegex(@"^(?:(?<h>\d{1,4})(?::(?<m>\d{2})|h(?<m>\d{1,2})?(?:min)?)|(?<plain>\d{1,5})(?:min|mn)?)$")]
    private static partial System.Text.RegularExpressions.Regex EffortPattern();
    private static bool InRange(DateOnly? date) => date is not { } d || d >= Earliest && d <= Latest;

    private static string Collapse(string? text) => string.Join(' ', (text ?? "").Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
}

public sealed record PlanSnapshot(IReadOnlyList<PlanItem> Current, PlanItem? Next, int Total);

public enum PlanScale { Day, Week, Month }

/// <summary>A column of the Gantt grid and the group (ISO week, month or year) shown above it.</summary>
public sealed record PlanColumn(DateOnly Start, DateOnly End, string Label, string Group);

/// <summary>Builds Gantt columns: working days grouped by ISO week (as in client spreadsheets), ISO weeks by month, or months by year.</summary>
public static class PlanCalendar
{
    public const int MaxColumns = 370;

    public static PlanScale FitScale(DateOnly from, DateOnly to, double width, CultureInfo culture) =>
        new[] { PlanScale.Day, PlanScale.Week }.FirstOrDefault(
            scale => Columns(from, to, scale, culture) is { } columns && columns.Count * 48 <= width, PlanScale.Month);

    /// <summary>The columns covering the period, or null when the scale would need more than <see cref="MaxColumns"/> columns.</summary>
    public static IReadOnlyList<PlanColumn>? Columns(DateOnly from, DateOnly to, PlanScale scale, CultureInfo culture)
    {
        ArgumentNullException.ThrowIfNull(culture);
        if (to < from) { (from, to) = (to, from); }
        var columns = new List<PlanColumn>();
        switch (scale)
        {
            case PlanScale.Day:
                for (var day = Monday(from); day <= to; day = day.AddDays(1))
                {
                    if (day.DayOfWeek is DayOfWeek.Saturday or DayOfWeek.Sunday) { continue; }
                    if (day < from && Monday(from) != Monday(day)) { continue; }
                    columns.Add(new(day, day, culture.DateTimeFormat.GetShortestDayName(day.DayOfWeek)[..1].ToUpper(culture), Week(day)));
                    if (columns.Count > MaxColumns) { return null; }
                }
                break;
            case PlanScale.Week:
                for (var monday = Monday(from); monday <= to; monday = monday.AddDays(7))
                {
                    var thursday = monday.AddDays(3);
                    columns.Add(new(monday, monday.AddDays(6), Week(monday), thursday.ToString("MMM yyyy", culture)));
                    if (columns.Count > MaxColumns) { return null; }
                }
                break;
            default:
                for (var month = new DateOnly(from.Year, from.Month, 1); month <= to; month = month.AddMonths(1))
                {
                    columns.Add(new(month, month.AddMonths(1).AddDays(-1), month.ToString("MMM", culture), month.Year.ToString(culture)));
                    if (columns.Count > MaxColumns) { return null; }
                }
                break;
        }
        return columns;
    }

    /// <summary>The first and last column touched by a period; a weekend-only period is shown on the nearest following working day.</summary>
    public static (int First, int Last)? Locate(IReadOnlyList<PlanColumn> columns, DateOnly start, DateOnly end)
    {
        ArgumentNullException.ThrowIfNull(columns);
        var first = -1;
        var last = -1;
        for (var i = 0; i < columns.Count; i++)
        {
            if (first < 0 && columns[i].End >= start) { first = i; }
            if (columns[i].Start <= end) { last = i; }
        }
        if (first < 0 || last < 0) { return null; }
        return (first, Math.Max(first, last));
    }

    public static string Week(DateOnly day) => string.Create(CultureInfo.InvariantCulture, $"S{ISOWeek.GetWeekOfYear(day.ToDateTime(TimeOnly.MinValue))}");

    public static DateOnly Monday(DateOnly day) => day.AddDays(-(((int)day.DayOfWeek + 6) % 7));
}
