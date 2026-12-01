using System.Text.Json;
using Clarity.Core;
using Microsoft.EntityFrameworkCore;

namespace Clarity.Infrastructure;

public sealed record ApplicationDecisionInput(Guid OperationId, long ExpectedRevision, string Fingerprint,
    ApplicationPreparationAction? Action, ApplicationVerificationValue? Verification, string Reason,
    string EvidenceReference, Guid? EvidenceObservationId, string? ResponsibleOwner, string? Prerequisites);
public sealed record ApplicationDecisionState(Assessment? Current, string Fingerprint, bool NeedsReview, IReadOnlyList<BasisChange> Changes);

/// <summary>Separate, target-specific preparation and verification revisions in the existing decision register.</summary>
public sealed class ApplicationDecisionService(IDbContextFactory<ClarityDbContext> factory, IProjectAccess access, IWorkspaceContext workspace)
{
    public async Task<ApplicationDecisionState> ReadAsync(Guid projectId, Guid objectId, Guid targetId, AssessmentKind kind,
        CancellationToken token = default)
    {
        ValidateKind(kind);
        var project = await access.RequireAsync(projectId, WorkspaceOperation.Read, token);
        await using var db = await factory.CreateDbContextAsync(token);
        var basis = await BasisAsync(db, project, objectId, targetId, kind, token);
        var current = await Rows(db, project, objectId, targetId, kind).OrderByDescending(a => a.Revision).FirstOrDefaultAsync(token);
        var flag = await db.ReviewFlags.AsNoTracking().SingleOrDefaultAsync(f => f.WorkspaceId == project.WorkspaceId && f.ProjectId == project.Id
            && f.ObjectId == objectId && f.TargetEnvironmentId == targetId && f.Kind == DecisionKindFor(kind), token);
        var changes = current is null ? [] : ApplicationDecisionBasis.PendingChanges(current.BasisJson, basis, flag?.ChangesJson);
        return new(current, DecisionBasis.Fingerprint(basis), changes.Count > 0, changes);
    }

    public async Task<PageResult<Assessment>> HistoryAsync(Guid projectId, Guid objectId, Guid targetId, AssessmentKind kind,
        PageRequest page, CancellationToken token = default)
    {
        ValidateKind(kind);
        page.Validate();
        var project = await access.RequireAsync(projectId, WorkspaceOperation.Read, token);
        await using var db = await factory.CreateDbContextAsync(token);
        await BasisAsync(db, project, objectId, targetId, kind, token);
        var rows = Rows(db, project, objectId, targetId, kind);
        return new(await rows.OrderByDescending(a => a.Revision).Skip(page.Start).Take(page.Count).ToListAsync(token),
            await rows.CountAsync(token));
    }

    public async Task RecordAsync(Guid projectId, Guid objectId, Guid targetId, AssessmentKind kind, ApplicationDecisionInput input,
        CancellationToken token = default)
    {
        ValidateKind(kind);
        var project = await access.RequireAsync(projectId, WorkspaceOperation.Qualify, token);
        InventoryMatching.ValidateReason(input.Reason);
        if (input.OperationId == Guid.Empty || input.ExpectedRevision < 0 || input.Fingerprint is not { Length: 64 }
            || input.EvidenceReference is null || input.EvidenceReference.Length > 1000
            || input.ResponsibleOwner is { Length: > 200 } || input.Prerequisites is { Length: > 1000 }
            || kind == AssessmentKind.ApplicationPreparation && (!input.Action.HasValue || !Enum.IsDefined(input.Action.Value)
                || input.Action == ApplicationPreparationAction.Unselected || input.Verification.HasValue)
            || kind == AssessmentKind.ApplicationVerification && (!input.Verification.HasValue || !Enum.IsDefined(input.Verification.Value) || input.Action.HasValue))
        {
            throw new ArgumentException("Invalid application decision.");
        }
        await using var db = await factory.CreateDbContextAsync(token);
        await using var transaction = await db.Database.BeginTransactionAsync(token);
        await InventoryMatching.LockProjectAsync(db, project, token);
        var replay = await db.Assessments.SingleOrDefaultAsync(a => a.WorkspaceId == project.WorkspaceId && a.Id == input.OperationId, token);
        if (replay is not null)
        {
            if (replay.ProjectId != projectId || replay.ObjectId != objectId || replay.TargetEnvironmentId != targetId || replay.Kind != kind
                || replay.Revision != input.ExpectedRevision + 1 || replay.MetadataFingerprint != input.Fingerprint
                || replay.PreparationAction != input.Action || replay.VerificationValue != input.Verification
                || replay.Reason != input.Reason.Trim() || replay.EvidenceReference != input.EvidenceReference.Trim()
                || replay.EvidenceObservationId != input.EvidenceObservationId || replay.ResponsibleOwner != input.ResponsibleOwner?.Trim()
                || replay.Prerequisites != input.Prerequisites?.Trim() || replay.AuthorTenantId != workspace.Identity.TenantId
                || replay.AuthorObjectId != workspace.Identity.ObjectId)
            { throw new ConflictException(); }
            return;
        }
        var basis = await BasisAsync(db, project, objectId, targetId, kind, token);
        var revision = await Rows(db, project, objectId, targetId, kind).Select(a => (long?)a.Revision).MaxAsync(token) ?? 0;
        if (revision != input.ExpectedRevision || DecisionBasis.Fingerprint(basis) != input.Fingerprint) { throw new ConflictException(); }
        var source = await db.InventoryObjects.AsNoTracking().SingleAsync(i => i.WorkspaceId == project.WorkspaceId && i.Id == objectId, token);
        if (source.Presence != InventoryPresence.Observed) { throw new ArgumentException("The source application is not currently observed."); }
        if (input.Action == ApplicationPreparationAction.RecreateRegistration && source.Type != "application"
            || input.Action == ApplicationPreparationAction.InstantiateEnterpriseApplication && source.Type != "servicePrincipal")
        { throw new ArgumentException("The selected action does not match the application type."); }
        if (input.Action == ApplicationPreparationAction.InstantiateEnterpriseApplication)
        {
            var sourceTenant = await db.Environments.AsNoTracking().Where(e => e.WorkspaceId == project.WorkspaceId && e.Id == source.EnvironmentId)
                .Select(e => e.ExternalId).SingleAsync(token);
            var targetTenant = await db.Environments.AsNoTracking().Where(e => e.WorkspaceId == project.WorkspaceId && e.Id == targetId)
                .Select(e => e.ExternalId).SingleAsync(token);
            var sourceFacts = await DecisionReviewProjection.FactsAsync(db, project.WorkspaceId, [objectId], token);
            var values = sourceFacts[objectId].SsoValues.Where(v => v.Field is "servicePrincipalType" or "appOwnerOrganizationId").ToList();
            if (values.Count != 2 || values.Any(v => v.Conflicting)
                || StringValue(values.Single(v => v.Field == "servicePrincipalType").ValueJson) != "Application"
                || !Guid.TryParse(StringValue(values.Single(v => v.Field == "appOwnerOrganizationId").ValueJson), out var publisher)
                || !Guid.TryParse(sourceTenant, out var tenant) || publisher == Guid.Empty || publisher == tenant
                || Guid.TryParse(targetTenant, out var destination) && publisher == destination)
            { throw new ArgumentException("The third-party publisher and application type must be established first."); }
        }
        if (kind == AssessmentKind.ApplicationVerification)
        {
            var snapshot = JsonSerializer.Deserialize<ApplicationDecisionSnapshot>(basis)
                ?? throw new InvalidOperationException("The application decision basis is invalid.");
            if (snapshot.Preparation is null) { throw new ArgumentException("Preparation must be recorded first."); }
            if (input.Verification is ApplicationVerificationValue.ConfigurationVerified or ApplicationVerificationValue.FunctionVerified)
            {
                var existing = await db.Environments.AsNoTracking().AnyAsync(e => e.WorkspaceId == project.WorkspaceId && e.Id == targetId
                    && e.TargetState == TargetState.Existing, token);
                var preparation = await Rows(db, project, objectId, targetId, AssessmentKind.ApplicationPreparation)
                    .OrderByDescending(a => a.Revision).FirstAsync(token);
                var preparationBasis = await BasisAsync(db, project, objectId, targetId, AssessmentKind.ApplicationPreparation, token);
                var preparationFlag = await db.ReviewFlags.AsNoTracking().SingleOrDefaultAsync(f => f.WorkspaceId == project.WorkspaceId && f.ProjectId == projectId
                    && f.ObjectId == objectId && f.TargetEnvironmentId == targetId && f.Kind == DecisionKind.ApplicationPreparation, token);
                if (!existing || snapshot.Mappings.Count != 1 || snapshot.Mappings[0].State != MappingState.Validated
                    || snapshot.Preparation.Action == ApplicationPreparationAction.NotApplicable
                    || ApplicationDecisionBasis.PendingChanges(preparation.BasisJson, preparationBasis, preparationFlag?.ChangesJson).Count > 0
                    || string.IsNullOrWhiteSpace(input.EvidenceReference))
                { throw new ArgumentException("Verification requires an existing target, a current correspondence and reviewed evidence."); }
            }
        }
        if (input.EvidenceObservationId.HasValue && !await (from o in db.ObjectObservations
                                                            join s in db.SectionRuns on new { o.WorkspaceId, Id = o.SectionRunId } equals new { s.WorkspaceId, s.Id }
                                                            join r in db.CollectionRuns on new { s.WorkspaceId, Id = s.RunId } equals new { r.WorkspaceId, r.Id }
                                                            where o.WorkspaceId == project.WorkspaceId && o.ObjectId == objectId && o.Id == input.EvidenceObservationId
                                                                && r.ProjectId == projectId && r.EnvironmentId == source.EnvironmentId && s.PublishedAtUtc != null
                                                            select o.Id).AnyAsync(token))
        { throw new AccessDeniedException(); }
        db.Assessments.Add(new Assessment
        {
            Id = input.OperationId,
            WorkspaceId = project.WorkspaceId,
            ProjectId = projectId,
            EnvironmentId = source.EnvironmentId,
            ObjectId = objectId,
            TargetEnvironmentId = targetId,
            Kind = kind,
            Revision = revision + 1,
            PreparationAction = input.Action,
            VerificationValue = input.Verification,
            Reason = input.Reason.Trim(),
            EvidenceReference = input.EvidenceReference.Trim(),
            EvidenceObservationId = input.EvidenceObservationId,
            ResponsibleOwner = input.ResponsibleOwner?.Trim(),
            Prerequisites = input.Prerequisites?.Trim(),
            MetadataFingerprint = input.Fingerprint,
            BasisJson = basis,
            AuthorTenantId = workspace.Identity.TenantId,
            AuthorObjectId = workspace.Identity.ObjectId
        });
        db.AuditEvents.Add(new AuditEvent
        {
            WorkspaceId = project.WorkspaceId,
            ActorTenantId = workspace.Identity.TenantId,
            ActorObjectId = workspace.Identity.ObjectId,
            Action = kind == AssessmentKind.ApplicationPreparation ? "ApplicationPreparation.Recorded" : "ApplicationVerification.Recorded",
            ResourceId = input.OperationId,
            CorrelationId = System.Diagnostics.Activity.Current?.TraceId.ToString() ?? Guid.NewGuid().ToString("N")
        });
        await db.SaveChangesAsync(token);
        var ownFlag = await db.ReviewFlags.SingleOrDefaultAsync(f => f.WorkspaceId == project.WorkspaceId && f.ProjectId == projectId
            && f.ObjectId == objectId && f.TargetEnvironmentId == targetId && f.Kind == DecisionKindFor(kind), token);
        if (ownFlag is not null) { db.ReviewFlags.Remove(ownFlag); }
        await db.SaveChangesAsync(token);
        await RefreshAsync(db, project, token, [objectId]);
        await db.SaveChangesAsync(token);
        await transaction.CommitAsync(token);
    }

    private static IQueryable<Assessment> Rows(ClarityDbContext db, Project project, Guid objectId, Guid targetId, AssessmentKind kind) =>
        db.Assessments.AsNoTracking().Where(a => a.WorkspaceId == project.WorkspaceId && a.ProjectId == project.Id
            && a.ObjectId == objectId && a.TargetEnvironmentId == targetId && a.Kind == kind);

    private static void ValidateKind(AssessmentKind kind)
    {
        if (kind is not (AssessmentKind.ApplicationPreparation or AssessmentKind.ApplicationVerification))
        { throw new ArgumentException("Invalid application decision kind.", nameof(kind)); }
    }

    private static DecisionKind DecisionKindFor(AssessmentKind kind) =>
        kind == AssessmentKind.ApplicationPreparation ? DecisionKind.ApplicationPreparation : DecisionKind.ApplicationVerification;

    internal static async Task<int> RefreshAsync(ClarityDbContext db, Project project, CancellationToken token,
        IReadOnlyCollection<Guid>? affectedObjects = null)
    {
        HashSet<Guid>? affected = null;
        if (affectedObjects is not null)
        {
            if (affectedObjects.Count == 0) { return 0; }
            affected = [.. affectedObjects];
            var assignmentIds = await db.InventoryRelationships.AsNoTracking()
                .Where(r => r.WorkspaceId == project.WorkspaceId && r.IsCurrent && r.RelationType == "appRoleAssignmentPrincipal"
                    && r.ToObjectId != null && affectedObjects.Contains(r.ToObjectId.Value) && r.FromObjectId != null)
                .Select(r => r.FromObjectId!.Value).Distinct().ToListAsync(token);
            var resources = await db.InventoryRelationships.AsNoTracking()
                .Where(r => r.WorkspaceId == project.WorkspaceId && r.IsCurrent && r.RelationType == "appRoleAssignmentResource"
                    && r.FromObjectId != null && assignmentIds.Contains(r.FromObjectId.Value) && r.ToObjectId != null)
                .Select(r => r.ToObjectId!.Value).Distinct().ToListAsync(token);
            affected.UnionWith(resources);
            var linked = await db.InventoryRelationships.AsNoTracking()
                .Where(r => r.WorkspaceId == project.WorkspaceId && r.IsCurrent && r.RelationType == "servicePrincipalForApplication"
                    && r.FromObjectId != null && r.ToObjectId != null
                    && (affected.Contains(r.FromObjectId.Value) || affected.Contains(r.ToObjectId.Value)))
                .Select(r => new { r.FromObjectId, r.ToObjectId }).ToListAsync(token);
            affected.UnionWith(linked.SelectMany(r => new[] { r.FromObjectId!.Value, r.ToObjectId!.Value }));
            var mappingSources = await db.MappingDecisions.AsNoTracking()
                .Where(m => m.WorkspaceId == project.WorkspaceId && m.ProjectId == project.Id && m.Kind == MappingKind.SourceTarget
                    && affected.Contains(m.EntraObjectId))
                .Select(m => m.AdObjectId).Distinct().ToListAsync(token);
            affected.UnionWith(mappingSources);
        }
        var currentQuery = db.Assessments.AsNoTracking().Where(a => a.WorkspaceId == project.WorkspaceId && a.ProjectId == project.Id
            && (a.Kind == AssessmentKind.ApplicationPreparation || a.Kind == AssessmentKind.ApplicationVerification)
            && a.TargetEnvironmentId != null
            && !db.Assessments.Any(b => b.WorkspaceId == a.WorkspaceId && b.ProjectId == a.ProjectId && b.ObjectId == a.ObjectId
                && b.Kind == a.Kind && b.TargetEnvironmentId == a.TargetEnvironmentId && b.Revision > a.Revision));
        var flagQuery = db.ReviewFlags.Where(f => f.WorkspaceId == project.WorkspaceId && f.ProjectId == project.Id
            && (f.Kind == DecisionKind.ApplicationPreparation || f.Kind == DecisionKind.ApplicationVerification));
        if (affected is not null)
        {
            currentQuery = currentQuery.Where(a => affected.Contains(a.ObjectId));
            flagQuery = flagQuery.Where(f => affected.Contains(f.ObjectId));
        }
        var current = await currentQuery.ToListAsync(token);
        var flags = await flagQuery.ToListAsync(token);
        var existing = flags.ToDictionary(f => (f.ObjectId, f.TargetEnvironmentId, f.Kind));
        var kept = new HashSet<(Guid, Guid?, DecisionKind)>();
        foreach (var decision in current)
        {
            var target = decision.TargetEnvironmentId!.Value;
            var kind = DecisionKindFor(decision.Kind);
            var key = (decision.ObjectId, decision.TargetEnvironmentId, kind);
            var basis = await BasisAsync(db, project, decision.ObjectId, target, decision.Kind, token);
            existing.TryGetValue(key, out var flag);
            var changes = ApplicationDecisionBasis.PendingChanges(decision.BasisJson, basis, flag?.ChangesJson);
            if (changes.Count == 0)
            { continue; }
            kept.Add(key);
            var json = JsonSerializer.Serialize(changes);
            if (flag is null)
            {
                db.ReviewFlags.Add(new ReviewFlag
                {
                    WorkspaceId = project.WorkspaceId,
                    ProjectId = project.Id,
                    EnvironmentId = decision.EnvironmentId,
                    ObjectId = decision.ObjectId,
                    TargetEnvironmentId = target,
                    Kind = kind,
                    DecisionRevision = decision.Revision,
                    Fingerprint = DecisionBasis.Fingerprint(basis),
                    ChangesJson = json,
                    FlaggedAtUtc = DateTimeOffset.UtcNow
                });
            }
            else
            {
                if (flag.DecisionRevision != decision.Revision) { flag.FlaggedAtUtc = DateTimeOffset.UtcNow; }
                flag.DecisionRevision = decision.Revision;
                flag.Fingerprint = DecisionBasis.Fingerprint(basis);
                flag.ChangesJson = json;
            }
        }
        db.ReviewFlags.RemoveRange(flags.Where(f => !kept.Contains((f.ObjectId, f.TargetEnvironmentId, f.Kind))));
        return kept.Count;
    }

    private static string? StringValue(string json)
    {
        try { return JsonSerializer.Deserialize<string>(json); }
        catch (JsonException) { return null; }
    }

    internal static async Task<string> BasisAsync(ClarityDbContext db, Project project, Guid objectId, Guid targetId, AssessmentKind kind,
        CancellationToken token)
    {
        if (project.Scenario == ProjectScenario.AuditOnly) { throw new ArgumentException("A migration target is required."); }
        var source = await (from item in db.InventoryObjects.AsNoTracking()
                            join env in db.Environments.AsNoTracking() on new { item.WorkspaceId, Id = item.EnvironmentId }
                                equals new { env.WorkspaceId, env.Id }
                            where item.WorkspaceId == project.WorkspaceId && item.Id == objectId && env.ProjectId == project.Id
                                && env.Kind == EnvironmentKind.M365Tenant && env.Role == EnvironmentRole.Source
                                && (item.Type == "application" || item.Type == "servicePrincipal")
                                && db.ExternalKeys.Any(k => k.WorkspaceId == item.WorkspaceId && k.ObjectId == item.Id
                                    && k.IsPrimary && k.Namespace == "microsoft.graph")
                            select item).SingleOrDefaultAsync(token) ?? throw new AccessDeniedException();
        if (!await db.Environments.AnyAsync(e => e.WorkspaceId == project.WorkspaceId && e.ProjectId == project.Id && e.Id == targetId
            && e.Kind == EnvironmentKind.M365Tenant && e.Role == EnvironmentRole.Target, token)) { throw new AccessDeniedException(); }
        var linked = await db.InventoryRelationships.AsNoTracking().Where(r => r.WorkspaceId == project.WorkspaceId
            && r.EnvironmentId == source.EnvironmentId && r.IsCurrent && r.RelationType == "servicePrincipalForApplication"
            && (r.FromObjectId == objectId || r.ToObjectId == objectId))
            .Select(r => r.FromObjectId == objectId ? r.ToObjectId : r.FromObjectId).Where(id => id.HasValue)
            .Select(id => id!.Value).Distinct().ToListAsync(token);
        var mappings = await db.MappingDecisions.AsNoTracking().Where(m => m.WorkspaceId == project.WorkspaceId && m.ProjectId == project.Id
            && m.Kind == MappingKind.SourceTarget && m.ConsultantQualified && m.AdObjectId == objectId && m.EntraEnvironmentId == targetId
            && m.State != MappingState.Rejected)
            .OrderBy(m => m.Id).Select(m => new ApplicationMappingBasis(m.Id, m.EntraObjectId, m.State)).ToListAsync(token);
        var ids = linked.Concat(mappings.Select(m => m.TargetObjectId)).Append(objectId).Distinct().ToArray();
        var facts = await DecisionReviewProjection.FactsAsync(db, project.WorkspaceId, ids, token);
        var scope = await db.ScopeDecisions.AsNoTracking().Where(d => d.WorkspaceId == project.WorkspaceId && d.ProjectId == project.Id
            && d.ObjectId == objectId).Select(d => new ApplicationScopeBasis(d.Value, d.Wave, d.PopulationId)).SingleOrDefaultAsync(token);
        var prep = kind == AssessmentKind.ApplicationVerification
            ? await Rows(db, project, objectId, targetId, AssessmentKind.ApplicationPreparation).OrderByDescending(a => a.Revision)
                .Select(a => a.PreparationAction == null ? null : new ApplicationPreparationBasis(a.PreparationAction.Value, a.Prerequisites))
                .FirstOrDefaultAsync(token)
            : null;
        var dependency = await db.Assessments.AsNoTracking().Where(a => a.WorkspaceId == project.WorkspaceId && a.ProjectId == project.Id
            && a.ObjectId == objectId && a.Kind == AssessmentKind.SsoDependency).OrderByDescending(a => a.Revision)
            .Select(a => new ApplicationDependencyBasis(a.Value, a.Protocol)).FirstOrDefaultAsync(token);
        var principals = linked.Append(objectId).ToArray();
        var assigned = await (from resource in db.InventoryRelationships.AsNoTracking()
                              join assignment in db.InventoryRelationships.AsNoTracking()
                                  on new { resource.WorkspaceId, resource.EnvironmentId, Id = resource.FromObjectId }
                                  equals new { assignment.WorkspaceId, assignment.EnvironmentId, Id = assignment.FromObjectId }
                              join person in db.InventoryObjects.AsNoTracking()
                                  on new { assignment.WorkspaceId, Id = assignment.ToObjectId }
                                  equals new { person.WorkspaceId, Id = (Guid?)person.Id }
                              where resource.WorkspaceId == project.WorkspaceId && resource.EnvironmentId == source.EnvironmentId
                                  && resource.IsCurrent && resource.RelationType == "appRoleAssignmentResource"
                                  && resource.FromObjectId != null && resource.ToObjectId != null && principals.Contains(resource.ToObjectId.Value)
                                  && assignment.IsCurrent && assignment.RelationType == "appRoleAssignmentPrincipal"
                                  && person.EnvironmentId == source.EnvironmentId && (person.Type == "user" || person.Type == "group")
                              select person.Id).Distinct().ToListAsync(token);
        var assignedDecisions = await db.ScopeDecisions.AsNoTracking()
            .Where(d => d.WorkspaceId == project.WorkspaceId && d.ProjectId == project.Id && assigned.Contains(d.ObjectId))
            .Select(d => new { d.ObjectId, d.Value, d.Wave, d.PopulationId })
            .ToDictionaryAsync(d => d.ObjectId, d => new ApplicationScopeBasis(d.Value, d.Wave, d.PopulationId), token);
        var assignedScope = assigned.ToDictionary(id => id, assignedDecisions.GetValueOrDefault);
        return ApplicationDecisionBasis.Serialize(new(facts[objectId].Basis(DecisionKind.SsoDependency),
            linked.Where(facts.ContainsKey).ToDictionary(id => id, id => facts[id].Basis(DecisionKind.SsoDependency)), scope, mappings,
            mappings.Select(m => m.TargetObjectId).Distinct().Where(facts.ContainsKey)
                .ToDictionary(id => id, id => facts[id].Basis(DecisionKind.SsoDependency)), prep, dependency, assignedScope));
    }
}
