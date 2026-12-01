namespace Clarity.Core;

public enum PlanItemKind { Phase, Wave, Milestone }

/// <summary>
/// A dated element of the project timeline: a phase or a migration wave spans a period, a milestone is a single date.
/// A wave is linked to scope decisions by its <see cref="WaveLabel"/>, which uses the same normalization as <see cref="ScopeDecision.Wave"/>.
/// </summary>
public sealed class PlanItem : WorkspaceEntity
{
    public Guid ProjectId { get; init; }
    public PlanItemKind Kind { get; set; }
    public required string Name { get; set; }
    public string Notes { get; set; } = "";
    public DateOnly StartDate { get; set; }
    public DateOnly? EndDate { get; set; }
    public string? WaveLabel { get; set; }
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

public sealed record PlanItemInput(PlanItemKind Kind, string Name, DateOnly StartDate, DateOnly? EndDate, string? WaveLabel, string? Notes);

public static class PlanningRules
{
    public const int MaxItems = 500;
    public const int MaxNotes = 2000;
    private static readonly DateOnly Earliest = new(2000, 1, 1);
    private static readonly DateOnly Latest = new(2100, 12, 31);

    /// <summary>Validates and normalizes an input: a milestone has no end date, a phase or wave ends on or after its start.</summary>
    public static PlanItemInput Normalize(PlanItemInput input)
    {
        ArgumentNullException.ThrowIfNull(input);
        var name = input.Name?.Trim() ?? "";
        var notes = input.Notes?.Trim() ?? "";
        if (!Enum.IsDefined(input.Kind) || name.Length is < 1 or > 200 || notes.Length > MaxNotes
            || input.StartDate < Earliest || input.StartDate > Latest)
        {
            throw new ArgumentException("Invalid timeline element.");
        }
        DateOnly? end = input.Kind == PlanItemKind.Milestone ? null : input.EndDate;
        if (input.Kind != PlanItemKind.Milestone && (end is not { } value || value < input.StartDate || value > Latest))
        {
            throw new ArgumentException("A phase or wave needs an end date on or after its start date.");
        }
        var wave = input.Kind == PlanItemKind.Wave ? ScopeRules.Wave(input.WaveLabel) : null;
        if (input.Kind == PlanItemKind.Wave && wave is null)
        {
            throw new ArgumentException("A wave needs the label used by scope decisions.");
        }
        return new(input.Kind, name, input.StartDate, end, wave, notes);
    }

    public static void Validate(PlanItem item)
    {
        var normalized = Normalize(new(item.Kind, item.Name, item.StartDate, item.EndDate, item.WaveLabel, item.Notes));
        if (normalized.Name != item.Name || normalized.EndDate != item.EndDate || normalized.WaveLabel != item.WaveLabel
            || item.Revision < 1 || item.OperationId == Guid.Empty || item.ProjectId == Guid.Empty)
        {
            throw new ArgumentException("Invalid timeline element.");
        }
    }

    public static bool Matches(PlanItem item, PlanItemInput normalized) =>
        item.Kind == normalized.Kind && item.Name == normalized.Name && item.StartDate == normalized.StartDate
        && item.EndDate == normalized.EndDate && item.WaveLabel == normalized.WaveLabel && item.Notes == normalized.Notes;

    public static DateOnly End(PlanItem item) => item.EndDate ?? item.StartDate;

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

    /// <summary>Successors that start before their predecessor ends; reported as warnings, never blocking a save.</summary>
    public static IReadOnlySet<Guid> EarlyStarts(IReadOnlyCollection<PlanItem> items, IEnumerable<PlanDependency> dependencies)
    {
        var byId = items.ToDictionary(i => i.Id);
        return dependencies
            .Where(d => byId.TryGetValue(d.PredecessorId, out var before) && byId.TryGetValue(d.SuccessorId, out var after)
                && after.StartDate < End(before))
            .Select(d => d.SuccessorId).ToHashSet();
    }

    /// <summary>The elements in progress on <paramref name="today"/> and the next element that starts after it.</summary>
    public static PlanSnapshot Snapshot(IEnumerable<PlanItem> items, DateOnly today)
    {
        var ordered = items.OrderBy(i => i.StartDate).ThenBy(i => i.Kind).ThenBy(i => i.Name, StringComparer.Ordinal).ToList();
        return new(ordered.Where(i => i.StartDate <= today && End(i) >= today).ToList(), ordered.FirstOrDefault(i => i.StartDate > today),
            ordered.Count);
    }
}

public sealed record PlanSnapshot(IReadOnlyList<PlanItem> Current, PlanItem? Next, int Total);
