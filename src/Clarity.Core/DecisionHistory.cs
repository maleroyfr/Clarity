using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Clarity.Core;

/// <summary>One current critical value an independent decision was based on.</summary>
public sealed record BasisValue(string Field, string ValueJson, bool Conflicting);

/// <summary>A critical field whose value differs between the recorded basis and the current inventory; null means absent.</summary>
public sealed record BasisChange(string Field, string? Before, string? After);

/// <summary>
/// The exact critical facts a scope decision or an assessment was recorded against. Its SHA-256 is the decision fingerprint, so a stored
/// basis both proves the fingerprint and explains which fields changed when a refresh makes the decision due for review.
/// </summary>
public static class DecisionBasis
{
    public const string PresenceField = "presence";

    public static string Serialize(InventoryPresence presence, IEnumerable<BasisValue> values)
    {
        var fields = values.OrderBy(v => v.Field, StringComparer.Ordinal).ThenBy(v => v.ValueJson, StringComparer.Ordinal)
            .Select(v => new { v.Field, v.ValueJson, v.Conflicting }).ToList();
        return JsonSerializer.Serialize(new { Presence = presence, fields });
    }

    public static string Fingerprint(string basis) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(basis)));

    /// <summary>Changed critical fields, or null when the decision predates recorded bases and the change cannot be explained.</summary>
    public static IReadOnlyList<BasisChange>? Changes(string? recorded, string current)
    {
        if (recorded is null) { return null; }
        var (beforePresence, before) = Parse(recorded);
        var (afterPresence, after) = Parse(current);
        var changes = new List<BasisChange>();
        if (beforePresence != afterPresence)
        { changes.Add(new(PresenceField, ((InventoryPresence)beforePresence).ToString(), ((InventoryPresence)afterPresence).ToString())); }
        foreach (var field in before.Keys.Union(after.Keys, StringComparer.Ordinal).Order(StringComparer.Ordinal))
        {
            var old = before.GetValueOrDefault(field);
            var now = after.GetValueOrDefault(field);
            if (old != now) { changes.Add(new(field, old, now)); }
        }
        return changes;
    }

    private static (int Presence, Dictionary<string, string> Fields) Parse(string basis)
    {
        using var document = JsonDocument.Parse(basis);
        var root = document.RootElement;
        var fields = root.GetProperty("fields").EnumerateArray()
            .Select(f => (Field: f.GetProperty("Field").GetString()!, Value: f.GetProperty("ValueJson").GetString()!,
                Conflicting: f.GetProperty("Conflicting").GetBoolean()))
            .GroupBy(f => f.Field, StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => string.Join(" | ", g.Select(f => f.Conflicting ? "⚠ " + f.Value : f.Value)), StringComparer.Ordinal);
        return (root.GetProperty("Presence").GetInt32(), fields);
    }
}

/// <summary>Versioned, evidence-aware basis for an application dependency qualification.</summary>
public static class SsoDecisionBasis
{
    public const int Version = 2;
    public const string BasisToComplete = "ssoBasisToComplete";
    public static readonly string[] Fields =
    [
        .. DecisionReview.SsoFields,
        "isFallbackPublicClient", "identifierUriHashes", "webRedirectUriHashes", "spaRedirectUriHashes",
        "publicClientRedirectUriHashes", "appRoleDefinitions", "exposedScopes", "requestedPermissions",
        "appOwnerOrganizationId", "applicationTemplateId"
    ];
    public static readonly string[] Relations =
    [
        "servicePrincipalForApplication", "appRoleAssignmentPrincipal", "appRoleAssignmentResource",
        "applicationOwner", "servicePrincipalOwner", "delegatedGrantClient", "delegatedGrantResource",
        "delegatedGrantPrincipal"
    ];

    public static string Serialize(InventoryPresence presence, IEnumerable<BasisValue> values)
    {
        var fields = values.OrderBy(v => v.Field, StringComparer.Ordinal).ThenBy(v => v.ValueJson, StringComparer.Ordinal)
            .Select(v => new { v.Field, v.ValueJson, v.Conflicting }).ToList();
        return JsonSerializer.Serialize(new { Version, Presence = presence, fields });
    }

    /// <summary>
    /// Missing, null or conflicting current evidence cannot prove a change. Newly available evidence requires a
    /// justified completion of the basis, while a legacy basis is never silently treated as a current one.
    /// </summary>
    public static IReadOnlyList<BasisChange> Changes(string? recorded, string current)
    {
        if (recorded is null || !IsCurrent(recorded))
        { return [new(BasisToComplete, null, Version.ToString(System.Globalization.CultureInfo.InvariantCulture))]; }
        var (oldPresence, before) = Parse(recorded);
        var (newPresence, after) = Parse(current);
        var changes = new List<BasisChange>();
        if (oldPresence != newPresence && (oldPresence == InventoryPresence.Deleted || newPresence == InventoryPresence.Deleted))
        { changes.Add(new(DecisionBasis.PresenceField, oldPresence.ToString(), newPresence.ToString())); }
        foreach (var (field, value) in after.OrderBy(x => x.Key, StringComparer.Ordinal))
        {
            if (value.Conflicting || value.ValueJson == "null") { continue; }
            if (!before.TryGetValue(field, out var previous) || previous.Conflicting || previous.ValueJson == "null")
            { changes.Add(new(BasisToComplete, null, field)); }
            else if (!string.Equals(previous.ValueJson, value.ValueJson, StringComparison.Ordinal))
            { changes.Add(new(field, previous.ValueJson, value.ValueJson)); }
        }
        return changes;
    }

    public static bool IsCurrent(string basis)
    {
        using var document = JsonDocument.Parse(basis);
        return document.RootElement.TryGetProperty("Version", out var version) && version.TryGetInt32(out var number) && number == Version;
    }

    public static bool RequiresReview(string? recorded, string current) => Changes(recorded, current).Count > 0;

    public static bool CanClearReview(string? flaggedChangesJson, string? recorded, string current)
    {
        if (flaggedChangesJson is null || recorded is null || !IsCurrent(recorded)) { return false; }
        var flagged = JsonSerializer.Deserialize<List<BasisChange>>(flaggedChangesJson);
        if (flagged is not { Count: > 0 } || flagged.Any(change => change.Field == BasisToComplete)) { return false; }
        var (recordedPresence, before) = Parse(recorded);
        var (currentPresence, after) = Parse(current);
        foreach (var change in flagged)
        {
            if (change.Field == DecisionBasis.PresenceField)
            {
                if (currentPresence != recordedPresence) { return false; }
            }
            else if (!before.ContainsKey(change.Field) || !after.TryGetValue(change.Field, out var value)
                || value.Conflicting || value.ValueJson == "null" || value.ValueJson != before[change.Field].ValueJson)
            {
                return false;
            }
        }
        return true;
    }

    private static (InventoryPresence Presence, Dictionary<string, BasisValue> Fields) Parse(string basis)
    {
        using var document = JsonDocument.Parse(basis);
        var root = document.RootElement;
        var fields = root.GetProperty("fields").EnumerateArray().Select(field => new BasisValue(
                field.GetProperty("Field").GetString()!, field.GetProperty("ValueJson").GetString()!, field.GetProperty("Conflicting").GetBoolean()))
            .ToDictionary(field => field.Field, StringComparer.Ordinal);
        return ((InventoryPresence)root.GetProperty("Presence").GetInt32(), fields);
    }
}

/// <summary>
/// Materialized re-review condition of one current scope decision or assessment: the inventory facts it was based on changed since it was
/// recorded. Refreshes only add, update or clear flags; they never alter the decision or its history.
/// </summary>
public sealed class ReviewFlag : WorkspaceEntity
{
    public Guid ProjectId { get; init; }
    public Guid EnvironmentId { get; init; }
    public Guid ObjectId { get; init; }
    public Guid? TargetEnvironmentId { get; init; }
    public DecisionKind Kind { get; init; }
    public long DecisionRevision { get; set; }
    public required string Fingerprint { get; set; }
    public string? ChangesJson { get; set; }
    public DateTimeOffset FlaggedAtUtc { get; set; }
}
