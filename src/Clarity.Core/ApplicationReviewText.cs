using System.Text.Json;

namespace Clarity.Core;

/// <summary>Human-readable explanations of application decision review changes.</summary>
public static class ApplicationReviewText
{
    public static string Field(BasisChange change, IExportText text)
    {
        if (change.Field == ApplicationDecisionBasis.BasisToComplete) { return text["SsoBasisToComplete"]; }
        if (change.Field.StartsWith("assignedScope:", StringComparison.Ordinal))
        { return $"{text["ApplicationReview_AssignedScope"]} ({change.Field["assignedScope:".Length..]})"; }
        if (change.Field is "scope" or "mapping" or "preparation" or "dependency")
        { return text["ApplicationReview_" + change.Field]; }
        var index = change.Field.LastIndexOf(':');
        var name = index >= 0 ? change.Field[(index + 1)..] : change.Field;
        var field = text["Field_" + name];
        if (field == "Field_" + name) { field = name; }
        var source = change.Field.StartsWith("target:", StringComparison.Ordinal) ? text["ApplicationReview_Target"]
            : change.Field.StartsWith("linked:", StringComparison.Ordinal) ? text["ApplicationReview_Linked"]
            : text["ApplicationReview_Source"];
        return $"{source} · {field}";
    }

    public static string Value(BasisChange change, string? value, IExportText text)
    {
        if (value is null || value == "null")
        {
            return change.Field is "scope" or "dependency" or "preparation" || change.Field.StartsWith("assignedScope:", StringComparison.Ordinal)
                ? text["Export_Undecided"] : text["NotCollected"];
        }
        if (change.Field is "scope" || change.Field.StartsWith("assignedScope:", StringComparison.Ordinal))
        {
            var scope = JsonSerializer.Deserialize<ApplicationScopeBasis>(value);
            return scope is null ? text["Export_Undecided"] : string.Join(" · ",
                new[] { text["ScopeDecision_" + scope.Value], scope.Wave ?? text["NoWave"], scope.PopulationId?.ToString() }
                    .Where(x => !string.IsNullOrEmpty(x)));
        }
        if (change.Field == "dependency")
        {
            var dependency = JsonSerializer.Deserialize<ApplicationDependencyBasis>(value);
            return dependency is null ? text["Export_Undecided"]
                : $"{text["SsoDependency_" + dependency.Value]} · {text["SsoProtocol_" + dependency.Protocol]}";
        }
        if (change.Field == "preparation")
        {
            var preparation = JsonSerializer.Deserialize<ApplicationPreparationBasis>(value);
            return preparation is null ? text["Export_Undecided"]
                : $"{text["ApplicationPreparation_" + preparation.Action]} · {preparation.Prerequisites ?? text["Unknown"]}";
        }
        if (change.Field == "mapping")
        {
            var mappings = JsonSerializer.Deserialize<List<ApplicationMappingBasis>>(value) ?? [];
            return mappings.Count == 0 ? text["Dossier_NoMapping"]
                : string.Join("; ", mappings.Select(m => $"{m.TargetObjectId} · {text[m.State.ToString()]}"));
        }
        if (change.Field == ApplicationDecisionBasis.BasisToComplete) { return text["ApplicationReview_EvidenceAdded"]; }
        if (change.Field.EndsWith(":presence", StringComparison.Ordinal)) { return text[value]; }
        using var document = JsonDocument.Parse(value);
        return document.RootElement.ValueKind switch
        {
            JsonValueKind.String => document.RootElement.GetString() ?? text["Unknown"],
            JsonValueKind.True => text["ApplicationReview_Yes"],
            JsonValueKind.False => text["ApplicationReview_No"],
            JsonValueKind.Array => string.Join(", ", document.RootElement.EnumerateArray().Select(v =>
                v.ValueKind == JsonValueKind.String ? v.GetString() : v.ToString())),
            _ => document.RootElement.ToString()
        };
    }
}
