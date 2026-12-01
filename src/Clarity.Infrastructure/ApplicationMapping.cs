using System.Security.Cryptography;
using System.Text.Json;
using Clarity.Core;
using Microsoft.EntityFrameworkCore;

namespace Clarity.Infrastructure;

public sealed record ApplicationMappingPreview(Guid SourceId, Guid TargetId, string SourceLabel, string TargetLabel, string EvidenceStamp);
public sealed record ApplicationMappingCandidate(Guid Id, string? DisplayName, string Environment, string TechnicalId);
public sealed record ApplicationMappingReview(Guid DecisionId, string SourceLabel, string TargetLabel, string EvidenceStamp,
    IReadOnlyList<BasisChange> SourceChanges, IReadOnlyList<BasisChange> TargetChanges);

/// <summary>Consultant-confirmed source-target application correspondence, independent of automatic matching rules.</summary>
public sealed class ApplicationMapping(IDbContextFactory<ClarityDbContext> factory, IProjectAccess access, IWorkspaceContext scope)
{
    public async Task<PageResult<ApplicationMappingCandidate>> CandidatesAsync(Guid projectId, Guid sourceId, PageRequest page,
        CancellationToken token = default)
    {
        page.Validate();
        var project = await access.RequireAsync(projectId, WorkspaceOperation.Qualify, token);
        if (project.Scenario == ProjectScenario.AuditOnly) { throw new ArgumentException("A migration target is required."); }
        await using var db = await factory.CreateDbContextAsync(token);
        var source = await (from item in db.InventoryObjects.AsNoTracking()
                            join environment in db.Environments.AsNoTracking()
                                on new { item.WorkspaceId, Id = item.EnvironmentId } equals new { environment.WorkspaceId, environment.Id }
                            where item.WorkspaceId == project.WorkspaceId && item.Id == sourceId && environment.ProjectId == project.Id
                                && environment.Kind == EnvironmentKind.M365Tenant && environment.Role == EnvironmentRole.Source
                                && environment.TargetState == TargetState.Existing && item.Presence == InventoryPresence.Observed
                                && (item.Type == "application" || item.Type == "servicePrincipal")
                                && db.ExternalKeys.Any(k => k.WorkspaceId == item.WorkspaceId && k.ObjectId == item.Id
                                    && k.IsPrimary && k.Namespace == "microsoft.graph")
                            select item).SingleOrDefaultAsync(token) ?? throw new AccessDeniedException();
        var candidates = from item in InventoryQueries.Filter(db, project,
                new(EnvironmentRole.Target, Type: source.Type, Status: "Observed"), page.Search)
                         join environment in db.Environments.AsNoTracking()
                             on new { item.WorkspaceId, Id = item.EnvironmentId } equals new { environment.WorkspaceId, environment.Id }
                         join key in db.ExternalKeys.AsNoTracking()
                             on new { item.WorkspaceId, ObjectId = item.Id } equals new { key.WorkspaceId, key.ObjectId }
                         where environment.Kind == EnvironmentKind.M365Tenant && environment.TargetState == TargetState.Existing
                             && key.IsPrimary && key.Namespace == "microsoft.graph"
                         select new { item.Id, item.DisplayName, Environment = environment.ExternalId, TechnicalId = key.ExternalId };
        var count = await candidates.CountAsync(token);
        var rows = await candidates.OrderBy(row => row.DisplayName).ThenBy(row => row.Id).Skip(page.Start).Take(page.Count)
            .Select(row => new ApplicationMappingCandidate(row.Id, row.DisplayName, row.Environment, row.TechnicalId)).ToListAsync(token);
        return new(rows, count);
    }

    public async Task<ApplicationMappingPreview> PreviewAsync(Guid projectId, Guid sourceId, Guid targetId, CancellationToken token = default)
    {
        var project = await access.RequireAsync(projectId, WorkspaceOperation.Qualify, token);
        await using var db = await factory.CreateDbContextAsync(token);
        return (await PrepareAsync(db, project, sourceId, targetId, token)).Preview;
    }

    public async Task<Guid> ConfirmAsync(Guid projectId, Guid operationId, ApplicationMappingPreview preview, string reason,
        CancellationToken token = default)
    {
        var project = await access.RequireAsync(projectId, WorkspaceOperation.Qualify, token);
        InventoryMatching.ValidateReason(reason);
        if (operationId == Guid.Empty) { throw new ArgumentException("An operation identifier is required."); }
        await using var db = await factory.CreateDbContextAsync(token);
        await using var transaction = await db.Database.BeginTransactionAsync(token);
        await InventoryMatching.LockProjectAsync(db, project, token);
        var replay = await db.MappingDecisions.SingleOrDefaultAsync(d => d.WorkspaceId == project.WorkspaceId && d.Id == operationId, token);
        if (replay is not null)
        {
            var first = await db.MappingRevisions.AsNoTracking().SingleAsync(r => r.WorkspaceId == project.WorkspaceId
                && r.DecisionId == replay.Id && r.Number == 1, token);
            if (replay.ProjectId != project.Id || !IsManualApplication(replay) || replay.AdObjectId != preview.SourceId
                || replay.EntraObjectId != preview.TargetId || first.Reason != reason.Trim()
                || first.ActorTenantId != scope.Identity.TenantId || first.ActorObjectId != scope.Identity.ObjectId
                || Stamp(first.EvidenceJson) != preview.EvidenceStamp) { throw new ConflictException(); }
            return replay.Id;
        }
        var (current, source, target, evidence) = await PrepareAsync(db, project, preview.SourceId, preview.TargetId, token);
        if (current != preview) { throw new ConflictException(); }
        var existing = await db.MappingDecisions.AnyAsync(d => d.WorkspaceId == project.WorkspaceId && d.ProjectId == project.Id
            && d.Kind == MappingKind.SourceTarget
            && (d.AdObjectId == source.Id && d.EntraObjectId == target.Id
                || d.State == MappingState.Validated
                    && (d.AdObjectId == source.Id && d.EntraEnvironmentId == target.EnvironmentId || d.EntraObjectId == target.Id)), token);
        if (existing) { throw new ConflictException(); }
        var decision = new MappingDecision
        {
            Id = operationId,
            WorkspaceId = project.WorkspaceId,
            ProjectId = project.Id,
            Kind = MappingKind.SourceTarget,
            AdEnvironmentId = source.EnvironmentId,
            EntraEnvironmentId = target.EnvironmentId,
            AdObjectId = source.Id,
            EntraObjectId = target.Id,
            Fingerprint = preview.EvidenceStamp,
            EvidenceJson = evidence,
            Rule = AssociationRule.ConsultantQualified,
            ConsultantQualified = true
        };
        db.MappingDecisions.Add(decision);
        InventoryMatching.Record(db, decision, MappingState.Validated, reason.Trim(), scope.Identity);
        db.AuditEvents.Add(new AuditEvent
        {
            WorkspaceId = project.WorkspaceId,
            ActorTenantId = scope.Identity.TenantId,
            ActorObjectId = scope.Identity.ObjectId,
            Action = "ApplicationMapping.Confirmed",
            ResourceId = operationId,
            CorrelationId = System.Diagnostics.Activity.Current?.TraceId.ToString() ?? Guid.NewGuid().ToString("N")
        });
        await db.SaveChangesAsync(token);
        await ApplicationDecisionService.RefreshAsync(db, project, token, [source.Id]);
        await db.SaveChangesAsync(token);
        await transaction.CommitAsync(token);
        return decision.Id;
    }

    internal static bool IsManualApplication(MappingDecision decision) =>
        decision.Kind == MappingKind.SourceTarget && decision.ConsultantQualified
            && decision.Rule == AssociationRule.ConsultantQualified;

    internal static async Task<ApplicationMappingReview> ReviewAsync(ClarityDbContext db, Project project, MappingDecision decision,
        CancellationToken token)
    {
        var (preview, _, _, evidence) = await PrepareAsync(db, project, decision.AdObjectId, decision.EntraObjectId, token);
        using var recorded = JsonDocument.Parse(decision.EvidenceJson);
        using var current = JsonDocument.Parse(evidence);
        return new(decision.Id, preview.SourceLabel, preview.TargetLabel, preview.EvidenceStamp,
            SsoDecisionBasis.Changes(recorded.RootElement.GetProperty("sourceBasis").GetString(),
                current.RootElement.GetProperty("sourceBasis").GetString()!),
            SsoDecisionBasis.Changes(recorded.RootElement.GetProperty("targetBasis").GetString(),
                current.RootElement.GetProperty("targetBasis").GetString()!));
    }

    internal static async Task RebaseAsync(ClarityDbContext db, Project project, MappingDecision decision, string? expectedStamp,
        CancellationToken token)
    {
        var (preview, _, _, evidence) = await PrepareAsync(db, project, decision.AdObjectId, decision.EntraObjectId, token);
        if (expectedStamp is null || expectedStamp != preview.EvidenceStamp) { throw new ConflictException(); }
        decision.EvidenceJson = evidence;
        decision.Fingerprint = Stamp(evidence);
    }

    internal static async Task RefreshAsync(ClarityDbContext db, Project project, Guid environmentId, CancellationToken token)
    {
        var decisions = await db.MappingDecisions.Where(d => d.WorkspaceId == project.WorkspaceId && d.ProjectId == project.Id
            && d.Kind == MappingKind.SourceTarget && d.ConsultantQualified && d.Rule == AssociationRule.ConsultantQualified
            && d.State == MappingState.Validated && (d.AdEnvironmentId == environmentId || d.EntraEnvironmentId == environmentId))
            .ToListAsync(token);
        foreach (var group in decisions.Chunk(250))
        {
            var facts = await DecisionReviewProjection.FactsAsync(db, project.WorkspaceId,
                group.SelectMany(d => new[] { d.AdObjectId, d.EntraObjectId }), token);
            foreach (var decision in group)
            {
                using var evidence = JsonDocument.Parse(decision.EvidenceJson);
                var root = evidence.RootElement;
                var source = root.GetProperty("sourceBasis").GetString();
                var target = root.GetProperty("targetBasis").GetString();
                if (SsoDecisionBasis.RequiresReview(source, facts[decision.AdObjectId].Basis(DecisionKind.SsoDependency))
                    || SsoDecisionBasis.RequiresReview(target, facts[decision.EntraObjectId].Basis(DecisionKind.SsoDependency)))
                {
                    InventoryMatching.Record(db, decision, MappingState.ToReview, "AssociationEvidenceChanged", null);
                }
            }
        }
    }

    private static async Task<(ApplicationMappingPreview Preview, InventoryObject Source, InventoryObject Target, string Evidence)> PrepareAsync(
        ClarityDbContext db, Project project, Guid sourceId, Guid targetId, CancellationToken token)
    {
        if (project.Scenario == ProjectScenario.AuditOnly || sourceId == targetId) { throw new ArgumentException("A migration target is required."); }
        var objects = await (from item in db.InventoryObjects.AsNoTracking()
                             join environment in db.Environments.AsNoTracking()
                                 on new { item.WorkspaceId, Id = item.EnvironmentId } equals new { environment.WorkspaceId, environment.Id }
                             where item.WorkspaceId == project.WorkspaceId && environment.ProjectId == project.Id
                                 && environment.Kind == EnvironmentKind.M365Tenant && environment.TargetState == TargetState.Existing
                                 && (item.Id == sourceId || item.Id == targetId)
                                 && db.ExternalKeys.Any(k => k.WorkspaceId == item.WorkspaceId && k.ObjectId == item.Id
                                     && k.IsPrimary && k.Namespace == "microsoft.graph")
                             select new { Item = item, environment.Role }).ToListAsync(token);
        var source = objects.SingleOrDefault(x => x.Item.Id == sourceId && x.Role == EnvironmentRole.Source)?.Item;
        var target = objects.SingleOrDefault(x => x.Item.Id == targetId && x.Role == EnvironmentRole.Target)?.Item;
        if (source is null || target is null) { throw new AccessDeniedException(); }
        if (source.Presence != InventoryPresence.Observed || target.Presence != InventoryPresence.Observed
            || source.Type != target.Type || source.Type is not ("application" or "servicePrincipal"))
        { throw new ArgumentException("Select observed application objects of the same type."); }
        var facts = await DecisionReviewProjection.FactsAsync(db, project.WorkspaceId, [sourceId, targetId], token);
        var evidence = Evidence(facts[sourceId].Basis(DecisionKind.SsoDependency), facts[targetId].Basis(DecisionKind.SsoDependency),
            facts[sourceId].SsoObservations.Concat(facts[targetId].SsoObservations).Distinct().Order().ToArray());
        return (new(sourceId, targetId, source.DisplayName ?? sourceId.ToString(), target.DisplayName ?? targetId.ToString(), Stamp(evidence)),
            source, target, evidence);
    }

    private static string Evidence(string sourceBasis, string targetBasis, IReadOnlyList<Guid> observations) =>
        JsonSerializer.Serialize(new { sourceBasis, targetBasis, observations });

    private static string Stamp(string evidence) =>
        Convert.ToHexString(SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(evidence)));
}
