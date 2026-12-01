using System.Text.Json;
using Clarity.Contracts;
using Clarity.Core;
using Microsoft.EntityFrameworkCore;

namespace Clarity.Infrastructure;

/// <summary>Current presence and critical values of one inventory object, from which each decision kind derives its basis.</summary>
internal sealed record DecisionFacts(InventoryPresence Presence, IReadOnlyList<BasisValue> Values, IReadOnlyList<BasisValue> SsoValues,
    IReadOnlyList<Guid> SsoObservations)
{
    public string Basis(DecisionKind kind) => kind == DecisionKind.SsoDependency
        ? SsoDecisionBasis.Serialize(Presence, SsoValues.Where(v => SsoDecisionBasis.Fields.Contains(v.Field, StringComparer.Ordinal)
            || v.Field.StartsWith("relationship:", StringComparison.Ordinal)))
        : DecisionBasis.Serialize(Presence, Values.Where(v => DecisionReview.Fields(kind, "").Contains(v.Field, StringComparer.Ordinal)));

    public string Basis(IReadOnlyList<string> fields) =>
        DecisionBasis.Serialize(Presence, Values.Where(v => fields.Contains(v.Field, StringComparer.Ordinal)));
}

/// <summary>
/// Maintains <see cref="ReviewFlag"/> rows for the scope decisions and assessments of a set of objects. Called after each projection of
/// current values, it flags only decisions whose recorded critical facts no longer match, keeps the decisions and their histories untouched,
/// and clears flags once the facts match again or a consultant records a new revision.
/// </summary>
internal static class DecisionReviewProjection
{
    private static readonly string[] Fields = [.. ScopeRules.CriticalFields.Union(SsoDecisionBasis.Fields).Union(DecisionReview.TeamsFields)];
    private static readonly DecisionKind[] Flagged = [DecisionKind.Scope, DecisionKind.SsoDependency, DecisionKind.TeamsChatScope,
        DecisionKind.TeamsTelephonyScope];

    private sealed record Recorded(DecisionKind Kind, Guid ObjectId, Guid EnvironmentId, long Revision, string Fingerprint, string? BasisJson);

    public static DecisionKind Kind(AssessmentKind kind) => kind switch
    {
        AssessmentKind.SsoDependency => DecisionKind.SsoDependency,
        AssessmentKind.TeamsChatScope => DecisionKind.TeamsChatScope,
        AssessmentKind.TeamsTelephonyScope => DecisionKind.TeamsTelephonyScope,
        AssessmentKind.ApplicationPriority => DecisionKind.ApplicationPriority,
        AssessmentKind.ApplicationPreparation => DecisionKind.ApplicationPreparation,
        AssessmentKind.ApplicationVerification => DecisionKind.ApplicationVerification,
        _ => throw new ArgumentOutOfRangeException(nameof(kind))
    };

    public static IReadOnlyList<string> CriticalFields(DecisionKind kind) =>
        kind == DecisionKind.SsoDependency ? [.. SsoDecisionBasis.Fields, .. SsoDecisionBasis.Relations.Select(x => "relationship:" + x)]
        : DecisionReview.Fields(kind, "");

    public static async Task<Dictionary<Guid, DecisionFacts>> FactsAsync(ClarityDbContext db, Guid workspace, IEnumerable<Guid> ids,
        CancellationToken token)
    {
        var objectIds = ids.Distinct().ToArray();
        var result = new Dictionary<Guid, DecisionFacts>();
        foreach (var chunk in objectIds.Chunk(500))
        {
            var items = await db.InventoryObjects.AsNoTracking().Where(i => i.WorkspaceId == workspace && chunk.Contains(i.Id))
                .Select(i => new { i.Id, i.Presence, i.EnvironmentId, i.Type }).ToListAsync(token);
            var values = await db.CurrentValues.AsNoTracking().Where(v => v.WorkspaceId == workspace && chunk.Contains(v.ObjectId) && Fields.Contains(v.Field))
                .Select(v => new
                {
                    v.ObjectId,
                    v.Field,
                    v.ValueJson,
                    v.Conflicting,
                    v.ObservationId,
                    Source = db.ObjectObservations.Where(o => o.WorkspaceId == v.WorkspaceId && o.Id == v.ObservationId)
                        .Select(o => db.SectionRuns.Where(s => s.WorkspaceId == o.WorkspaceId && s.Id == o.SectionRunId)
                            .Select(s => new { s.Coverage, s.ResultJson }).FirstOrDefault()).FirstOrDefault()
                }).ToListAsync(token);
            var allValues = values.ToLookup(v => v.ObjectId, v => new BasisValue(v.Field, v.ValueJson, v.Conflicting));
            var comparableValues = values.Where(v => SsoDecisionBasis.Fields.Contains(v.Field, StringComparer.Ordinal)
                && v.Source is not null && Comparable(v.Source.Coverage, v.Source.ResultJson, v.Field)).ToList();
            var ssoValues = comparableValues.ToLookup(v => v.ObjectId, v => new BasisValue(v.Field, v.ValueJson, v.Conflicting));
            var ssoObservations = comparableValues.ToLookup(v => v.ObjectId, v => v.ObservationId);
            foreach (var item in items)
            {
                result[item.Id] = new(item.Presence, allValues[item.Id].ToList(), ssoValues[item.Id].ToList(),
                    ssoObservations[item.Id].Distinct().Order().ToList());
            }
            var links = await (from edge in db.InventoryRelationships.AsNoTracking()
                               join support in db.RelationshipSupports.AsNoTracking()
                                   on new { edge.WorkspaceId, RelationshipId = edge.Id } equals new { support.WorkspaceId, support.RelationshipId }
                               join observation in db.RelationshipObservations.AsNoTracking()
                                   on new { support.WorkspaceId, Id = support.ObservationId } equals new { observation.WorkspaceId, observation.Id }
                               join section in db.SectionRuns.AsNoTracking()
                                   on new { observation.WorkspaceId, Id = observation.SectionRunId } equals new { section.WorkspaceId, section.Id }
                               where edge.WorkspaceId == workspace && edge.IsCurrent && SsoDecisionBasis.Relations.Contains(edge.RelationType)
                                   && (chunk.Contains(edge.FromObjectId ?? Guid.Empty) || chunk.Contains(edge.ToObjectId ?? Guid.Empty))
                               select new
                               {
                                   edge.FromObjectId,
                                   edge.ToObjectId,
                                   edge.RelationType,
                                   edge.FromJson,
                                   edge.ToJson,
                                   section.Coverage,
                                   section.ResultJson
                               }).ToListAsync(token);
            var linked = links.Where(link => ComparableRelation(link.Coverage, link.ResultJson, link.RelationType))
                .SelectMany(link => new[] { (Id: link.FromObjectId, Link: link), (Id: link.ToObjectId, Link: link) })
                .Where(item => item.Id.HasValue && chunk.Contains(item.Id.Value))
                .GroupBy(item => (Id: item.Id!.Value, item.Link.RelationType))
                .ToDictionary(group => group.Key, group => group.Select(item =>
                    JsonSerializer.Serialize(new[] { item.Link.RelationType, item.Link.FromJson, item.Link.ToJson }))
                    .Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray());
            var environments = items.Select(item => item.EnvironmentId).Distinct().ToArray();
            var sections = await (from section in db.SectionRuns.AsNoTracking()
                                  join run in db.CollectionRuns.AsNoTracking()
                                      on new { section.WorkspaceId, Id = section.RunId } equals new { run.WorkspaceId, run.Id }
                                  where section.WorkspaceId == workspace && environments.Contains(run.EnvironmentId)
                                      && section.PublishedAtUtc != null && section.Coverage == CoverageStatus.Complete
                                      && run.Channel == CollectionChannel.Graph && run.ProducerId == ApplicationsSsoCollector.ProducerId
                                  select new
                                  {
                                      run.EnvironmentId,
                                      run.ProducerVersion,
                                      run.ConnectionId,
                                      run.StartedAtUtc,
                                      run.CompletedAtUtc,
                                      run.ExternalRunId,
                                      section.CapabilityId,
                                      section.ScopeHash,
                                      section.ResultJson
                                  }).ToListAsync(token);
            var comparableRelations = sections.GroupBy(section => (section.EnvironmentId, section.ProducerVersion,
                    section.ConnectionId, section.CapabilityId, section.ScopeHash))
                .Select(group => group.OrderByDescending(section => section.StartedAtUtc)
                    .ThenByDescending(section => section.CompletedAtUtc).ThenByDescending(section => section.ExternalRunId).First())
                .SelectMany(section => CoveredSsoRelations(section.ResultJson).Select(relation => (section.EnvironmentId, relation)))
                .ToHashSet();
            foreach (var item in items)
            {
                if (!result.TryGetValue(item.Id, out var fact)) { continue; }
                var additions = new List<BasisValue>();
                foreach (var relation in SsoApplicableRelations(item.Type))
                {
                    if (!comparableRelations.Contains((item.EnvironmentId, relation))) { continue; }
                    var canonical = linked.GetValueOrDefault((item.Id, relation)) ?? [];
                    additions.Add(new("relationship:" + relation, JsonSerializer.Serialize(canonical), false));
                }
                if (additions.Count != 0) { result[item.Id] = fact with { SsoValues = [.. fact.SsoValues, .. additions] }; }
            }
        }
        return result;

        static bool Comparable(CoverageStatus coverage, string resultJson, string field)
        {
            if (coverage != CoverageStatus.Complete) { return false; }
            var proof = JsonSerializer.Deserialize<SectionResult>(resultJson, ContractJson.Options);
            return HasComparableSsoCaution(proof) && proof!.Scope.Kind == "tenant" && proof.CoveredFields.Contains(field, StringComparer.Ordinal);
        }

        static bool ComparableRelation(CoverageStatus coverage, string resultJson, string relation)
        {
            if (coverage != CoverageStatus.Complete) { return false; }
            var proof = JsonSerializer.Deserialize<SectionResult>(resultJson, ContractJson.Options);
            return HasComparableSsoCaution(proof) && proof!.Scope.Kind == "tenant" && proof.CoveredRelations.Contains(relation, StringComparer.Ordinal);
        }

        static IEnumerable<string> CoveredSsoRelations(string resultJson)
        {
            var proof = JsonSerializer.Deserialize<SectionResult>(resultJson, ContractJson.Options);
            if (!HasComparableSsoCaution(proof) || proof!.Scope.Kind != "tenant") { yield break; }
            foreach (var relation in proof.CoveredRelations)
            {
                if (SsoDecisionBasis.Relations.Contains(relation, StringComparer.Ordinal)) { yield return relation; }
            }
        }

        static bool HasComparableSsoCaution(SectionResult? proof) => proof is { Errors.Count: 0 }
            && proof.Warnings.All(warning => warning.Code == "SsoMetadataOnly");

        static IReadOnlyList<string> SsoApplicableRelations(string type) => type switch
        {
            "application" => ["servicePrincipalForApplication", "applicationOwner"],
            "servicePrincipal" =>
            [
                "servicePrincipalForApplication", "appRoleAssignmentPrincipal", "appRoleAssignmentResource",
                "servicePrincipalOwner", "delegatedGrantClient", "delegatedGrantResource"
            ],
            _ => []
        };
    }

    /// <summary>Recomputes review flags of every recorded scope decision and latest assessment on these objects; returns the flagged count.</summary>
    public static async Task<int> RefreshAsync(ClarityDbContext db, Guid workspace, Guid projectId, IEnumerable<Guid> objectIds, CancellationToken token)
    {
        var now = DateTimeOffset.UtcNow;
        var flagged = 0;
        var ids = objectIds.Distinct().ToArray();
        var related = new HashSet<Guid>();
        foreach (var chunk in ids.Chunk(500))
        {
            var linked = await db.InventoryRelationships.AsNoTracking().Where(edge => edge.WorkspaceId == workspace && edge.IsCurrent
                && (chunk.Contains(edge.FromObjectId ?? Guid.Empty) || chunk.Contains(edge.ToObjectId ?? Guid.Empty)))
                .Select(edge => new { edge.FromObjectId, edge.ToObjectId }).ToListAsync(token);
            foreach (var edge in linked)
            {
                if (edge.FromObjectId.HasValue) { related.Add(edge.FromObjectId.Value); }
                if (edge.ToObjectId.HasValue) { related.Add(edge.ToObjectId.Value); }
            }
        }
        ids = ids.Concat(related).Distinct().ToArray();
        foreach (var chunk in ids.Chunk(500))
        {
            var recorded = await db.ScopeDecisions.AsNoTracking()
                .Where(d => d.WorkspaceId == workspace && d.ProjectId == projectId && chunk.Contains(d.ObjectId))
                .Select(d => new Recorded(DecisionKind.Scope, d.ObjectId, d.EnvironmentId, d.Revision, d.Fingerprint, d.BasisJson)).ToListAsync(token);
            var assessments = await db.Assessments.AsNoTracking()
                .Where(a => a.WorkspaceId == workspace && a.ProjectId == projectId
                    && (a.Kind == AssessmentKind.SsoDependency || a.Kind == AssessmentKind.TeamsChatScope || a.Kind == AssessmentKind.TeamsTelephonyScope)
                    && chunk.Contains(a.ObjectId)
                    && !db.Assessments.Any(b => b.WorkspaceId == a.WorkspaceId && b.ProjectId == a.ProjectId && b.ObjectId == a.ObjectId
                        && b.Kind == a.Kind && b.Revision > a.Revision))
                .Select(a => new { a.Kind, a.ObjectId, a.EnvironmentId, a.Revision, a.MetadataFingerprint, a.BasisJson }).ToListAsync(token);
            recorded.AddRange(assessments.Select(a => new Recorded(Kind(a.Kind), a.ObjectId, a.EnvironmentId, a.Revision, a.MetadataFingerprint, a.BasisJson)));
            var flags = await db.ReviewFlags.Where(f => f.WorkspaceId == workspace && f.ProjectId == projectId && chunk.Contains(f.ObjectId)
                && Flagged.Contains(f.Kind)).ToListAsync(token);
            if (recorded.Count == 0 && flags.Count == 0) { continue; }
            var facts = await FactsAsync(db, workspace, recorded.Select(r => r.ObjectId), token);
            var existing = flags.ToDictionary(f => (f.Kind, f.ObjectId));
            var kept = new HashSet<(DecisionKind, Guid)>();
            foreach (var decision in recorded)
            {
                if (!facts.TryGetValue(decision.ObjectId, out var fact)) { continue; }
                var basis = fact.Basis(decision.Kind);
                var fingerprint = DecisionBasis.Fingerprint(basis);
                var changes = decision.Kind == DecisionKind.SsoDependency
                    ? SsoDecisionBasis.Changes(decision.BasisJson, basis)
                    : DecisionBasis.Changes(decision.BasisJson, basis);
                if (decision.Kind == DecisionKind.SsoDependency)
                {
                    if (changes is not { Count: > 0 })
                    {
                        if (existing.TryGetValue((decision.Kind, decision.ObjectId), out var prior)
                            && !SsoDecisionBasis.CanClearReview(prior.ChangesJson, decision.BasisJson, basis))
                        {
                            kept.Add((decision.Kind, decision.ObjectId));
                            flagged++;
                        }
                        continue;
                    }
                }
                else if (fingerprint == decision.Fingerprint) { continue; }
                kept.Add((decision.Kind, decision.ObjectId));
                flagged++;
                var json = changes is null ? null : JsonSerializer.Serialize(changes);
                if (!existing.TryGetValue((decision.Kind, decision.ObjectId), out var flag))
                {
                    db.ReviewFlags.Add(new ReviewFlag
                    {
                        WorkspaceId = workspace,
                        ProjectId = projectId,
                        EnvironmentId = decision.EnvironmentId,
                        ObjectId = decision.ObjectId,
                        Kind = decision.Kind,
                        DecisionRevision = decision.Revision,
                        Fingerprint = fingerprint,
                        ChangesJson = json,
                        FlaggedAtUtc = now
                    });
                    continue;
                }
                if (flag.DecisionRevision != decision.Revision) { flag.FlaggedAtUtc = now; }
                flag.DecisionRevision = decision.Revision;
                flag.Fingerprint = fingerprint;
                flag.ChangesJson = json;
            }
            db.ReviewFlags.RemoveRange(flags.Where(f => !kept.Contains((f.Kind, f.ObjectId))));
        }
        return flagged;
    }

    public static IReadOnlyList<BasisChange>? ReadChanges(string? json) =>
        json is null ? null : JsonSerializer.Deserialize<List<BasisChange>>(json);
}
