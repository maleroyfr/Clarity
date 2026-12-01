using System.Text.Json;

namespace Clarity.Core;

public sealed record ApplicationScopeBasis(ScopeValue Value, string? Wave, Guid? PopulationId);
public sealed record ApplicationMappingBasis(Guid Id, Guid TargetObjectId, MappingState State);
public sealed record ApplicationPreparationBasis(ApplicationPreparationAction Action, string? Prerequisites);
public sealed record ApplicationDependencyBasis(SsoDependencyValue Value, SsoProtocol Protocol);
public sealed record ApplicationDecisionSnapshot(
    string Source,
    IReadOnlyDictionary<Guid, string> Linked,
    ApplicationScopeBasis? Scope,
    IReadOnlyList<ApplicationMappingBasis> Mappings,
    IReadOnlyDictionary<Guid, string> Targets,
    ApplicationPreparationBasis? Preparation,
    ApplicationDependencyBasis? Dependency,
    IReadOnlyDictionary<Guid, ApplicationScopeBasis?>? AssignedScope = null);

/// <summary>Comparable, versioned facts for a target-specific application decision, excluding usage.</summary>
public static class ApplicationDecisionBasis
{
    public const int Version = 1;
    public const string BasisToComplete = "applicationBasisToComplete";

    public static string Serialize(ApplicationDecisionSnapshot snapshot) =>
        JsonSerializer.Serialize(new
        {
            Version,
            snapshot.Source,
            Linked = snapshot.Linked.OrderBy(x => x.Key).ToDictionary(x => x.Key, x => x.Value),
            snapshot.Scope,
            Mappings = snapshot.Mappings.OrderBy(x => x.Id).ToArray(),
            Targets = snapshot.Targets.OrderBy(x => x.Key).ToDictionary(x => x.Key, x => x.Value),
            snapshot.Preparation,
            snapshot.Dependency,
            AssignedScope = snapshot.AssignedScope?.OrderBy(x => x.Key).ToDictionary(x => x.Key, x => x.Value)
        });

    public static IReadOnlyList<BasisChange> Changes(string? recorded, string current)
    {
        if (recorded is null || !TryRead(recorded, out var before) || !TryRead(current, out var after))
        {
            return [new(BasisToComplete, null, Version.ToString(System.Globalization.CultureInfo.InvariantCulture))];
        }

        var changes = new List<BasisChange>();
        AddEvidence("source", before.Source, after.Source);
        foreach (var (id, value) in after.Linked)
        {
            if (before.Linked.TryGetValue(id, out var old)) { AddEvidence($"linked:{id}", old, value); }
            else { changes.Add(new(BasisToComplete, null, $"linked:{id}")); }
        }
        Compare("scope", before.Scope, after.Scope);
        Compare("mapping", before.Mappings, after.Mappings);
        foreach (var (id, value) in after.Targets)
        {
            if (before.Targets.TryGetValue(id, out var old)) { AddEvidence($"target:{id}", old, value); }
            else { changes.Add(new(BasisToComplete, null, $"target:{id}")); }
        }
        Compare("preparation", before.Preparation, after.Preparation);
        Compare("dependency", before.Dependency, after.Dependency);
        if (after.AssignedScope is not null)
        {
            foreach (var (id, value) in after.AssignedScope)
            {
                if (before.AssignedScope?.TryGetValue(id, out var old) == true) { Compare($"assignedScope:{id}", old, value); }
                else { changes.Add(new(BasisToComplete, null, $"assignedScope:{id}")); }
            }
        }
        return changes;

        void AddEvidence(string prefix, string old, string value)
        {
            changes.AddRange(SsoDecisionBasis.Changes(old, value).Select(c =>
                c with { Field = c.Field == SsoDecisionBasis.BasisToComplete ? BasisToComplete : $"{prefix}:{c.Field}" }));
        }
        void Compare<T>(string field, T old, T value)
        {
            var oldJson = JsonSerializer.Serialize(old);
            var newJson = JsonSerializer.Serialize(value);
            if (!string.Equals(oldJson, newJson, StringComparison.Ordinal)) { changes.Add(new(field, oldJson, newJson)); }
        }
    }

    public static bool CanClearReview(string? flaggedJson, string? recorded, string current)
    {
        if (flaggedJson is null || recorded is null || !TryRead(recorded, out var before) || !TryRead(current, out var after))
        { return false; }
        var flagged = JsonSerializer.Deserialize<List<BasisChange>>(flaggedJson);
        if (flagged is not { Count: > 0 } || flagged.Any(c => c.Field == BasisToComplete)) { return false; }
        foreach (var change in flagged.Where(c => !c.Field.StartsWith("source:", StringComparison.Ordinal)
            && !c.Field.StartsWith("linked:", StringComparison.Ordinal) && !c.Field.StartsWith("target:", StringComparison.Ordinal)))
        {
            if (change.Field.StartsWith("assignedScope:", StringComparison.Ordinal))
            {
                if (!Guid.TryParse(change.Field["assignedScope:".Length..], out var id)
                    || before.AssignedScope?.TryGetValue(id, out var old) != true
                    || after.AssignedScope?.TryGetValue(id, out var currentScope) != true || !Equals(old, currentScope))
                { return false; }
                continue;
            }
            var matches = change.Field switch
            {
                "scope" => Equals(before.Scope, after.Scope),
                "mapping" => before.Mappings.SequenceEqual(after.Mappings),
                "preparation" => Equals(before.Preparation, after.Preparation),
                "dependency" => Equals(before.Dependency, after.Dependency),
                _ => false
            };
            if (!matches) { return false; }
        }
        foreach (var group in flagged.Where(c => c.Field.StartsWith("source:", StringComparison.Ordinal)
            || c.Field.StartsWith("linked:", StringComparison.Ordinal) || c.Field.StartsWith("target:", StringComparison.Ordinal))
            .GroupBy(c => Prefix(c.Field)))
        {
            string? old;
            string? now;
            if (group.Key == "source") { old = before.Source; now = after.Source; }
            else
            {
                var separator = group.Key.IndexOf(':');
                if (!Guid.TryParse(group.Key[(separator + 1)..], out var id)) { return false; }
                var oldSet = group.Key.StartsWith("linked:", StringComparison.Ordinal) ? before.Linked : before.Targets;
                var newSet = group.Key.StartsWith("linked:", StringComparison.Ordinal) ? after.Linked : after.Targets;
                oldSet.TryGetValue(id, out old);
                newSet.TryGetValue(id, out now);
            }
            if (old is null || now is null) { return false; }
            var original = group.Select(c => c with { Field = c.Field[(group.Key.Length + 1)..] }).ToList();
            if (!SsoDecisionBasis.CanClearReview(JsonSerializer.Serialize(original), old, now)) { return false; }
        }
        return true;

        static string Prefix(string field)
        {
            var first = field.IndexOf(':');
            if (field.StartsWith("source:", StringComparison.Ordinal)) { return field[..first]; }
            var second = field.IndexOf(':', first + 1);
            return second < 0 ? field : field[..second];
        }
    }

    public static IReadOnlyList<BasisChange> PendingChanges(string? recorded, string current, string? flaggedJson)
    {
        var changes = Changes(recorded, current).ToList();
        if (flaggedJson is null) { return changes; }
        var previous = JsonSerializer.Deserialize<List<BasisChange>>(flaggedJson) ?? [];
        foreach (var old in previous.Where(old => !changes.Contains(old)))
        {
            if (old.Field != BasisToComplete && changes.Any(change => change.Field == old.Field)) { continue; }
            if (!CanClearReview(JsonSerializer.Serialize(new[] { old }), recorded, current)) { changes.Add(old); }
        }
        return changes;
    }

    private static bool TryRead(string json, out ApplicationDecisionSnapshot snapshot)
    {
        using var document = JsonDocument.Parse(json);
        if (!document.RootElement.TryGetProperty("Version", out var version) || version.GetInt32() != Version)
        {
            snapshot = null!;
            return false;
        }
        snapshot = JsonSerializer.Deserialize<ApplicationDecisionSnapshot>(json)!;
        return snapshot is not null;
    }
}
