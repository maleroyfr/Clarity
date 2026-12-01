using Clarity.Core;
using Microsoft.EntityFrameworkCore;

namespace Clarity.Infrastructure;

internal sealed record AssessmentInput(Guid OperationId, long ExpectedRevision, string MetadataFingerprint, SsoDependencyValue Value,
    SsoProtocol Protocol, string Reason, string EvidenceReference, Guid? EvidenceObservationId, QualificationScopeValue? ScopeValue = null,
    ApplicationPriorityValue? Priority = null, string? ResponsibleOwner = null);
public sealed record QualificationState(Assessment? Current, string MetadataFingerprint, bool NeedsReview);
internal sealed record AssessmentDefinition(AssessmentKind Kind, string[] ObjectTypes, string[] CriticalFields, string AuditAction);

internal sealed class AssessmentService(IDbContextFactory<ClarityDbContext> factory, IProjectAccess access, IWorkspaceContext scope,
    AssessmentDefinition definition)
{
    public async Task<QualificationState> ReadAsync(Guid projectId, Guid objectId, CancellationToken token = default)
    {
        var project = await access.RequireAsync(projectId, WorkspaceOperation.Read, token);
        await using var db = await factory.CreateDbContextAsync(token);
        var item = await SubjectAsync(db, project, objectId, token);
        var current = await Rows(db, project, objectId).OrderByDescending(x => x.Revision).FirstOrDefaultAsync(token);
        var basis = await BasisAsync(db, item, token);
        var fingerprint = DecisionBasis.Fingerprint(basis);
        var needsReview = false;
        if (current is not null)
        {
            if (definition.Kind == AssessmentKind.SsoDependency)
            {
                var changes = SsoDecisionBasis.Changes(current.BasisJson, basis);
                var flag = await db.ReviewFlags.AsNoTracking().SingleOrDefaultAsync(x => x.WorkspaceId == project.WorkspaceId
                    && x.ProjectId == project.Id && x.ObjectId == objectId && x.Kind == DecisionKind.SsoDependency, token);
                needsReview = changes.Count > 0 || flag is not null
                    && !SsoDecisionBasis.CanClearReview(flag.ChangesJson, current.BasisJson, basis);
            }
            else if (definition.Kind != AssessmentKind.ApplicationPriority) { needsReview = current.MetadataFingerprint != fingerprint; }
        }
        return new(current, fingerprint, needsReview);
    }

    public async Task<PageResult<Assessment>> HistoryAsync(Guid projectId, Guid objectId, PageRequest page, CancellationToken token = default)
    {
        page.Validate();
        var project = await access.RequireAsync(projectId, WorkspaceOperation.Read, token);
        await using var db = await factory.CreateDbContextAsync(token);
        await SubjectAsync(db, project, objectId, token);
        var rows = Rows(db, project, objectId);
        return new(await rows.OrderByDescending(x => x.Revision).Skip(page.Start).Take(page.Count).ToListAsync(token), await rows.CountAsync(token));
    }

    public async Task RecordAsync(Guid projectId, Guid objectId, AssessmentInput input, CancellationToken token = default)
    {
        var project = await access.RequireAsync(projectId, WorkspaceOperation.Qualify, token);
        InventoryMatching.ValidateReason(input.Reason);
        if (input.OperationId == Guid.Empty || input.ExpectedRevision < 0 || !Enum.IsDefined(input.Value) || !Enum.IsDefined(input.Protocol)
            || input.ScopeValue.HasValue && !Enum.IsDefined(input.ScopeValue.Value)
            || input.Priority.HasValue && !Enum.IsDefined(input.Priority.Value)
            || input.ResponsibleOwner is { Length: > 200 }
            || definition.Kind == AssessmentKind.ApplicationPriority && !input.Priority.HasValue
            || input.EvidenceReference is null || input.EvidenceReference.Length > 1000 || input.MetadataFingerprint is not { Length: 64 })
        { throw new ArgumentException("Invalid qualification."); }
        await using var db = await factory.CreateDbContextAsync(token);
        await using var transaction = await db.Database.BeginTransactionAsync(token);
        await InventoryMatching.LockProjectAsync(db, project, token);
        var item = await SubjectAsync(db, project, objectId, token);
        var replay = await db.Assessments.SingleOrDefaultAsync(x => x.WorkspaceId == project.WorkspaceId && x.Id == input.OperationId, token);
        if (replay != null)
        {
            if (replay.ProjectId != projectId || replay.ObjectId != objectId || replay.Kind != definition.Kind || replay.Revision != input.ExpectedRevision + 1
                || replay.Value != input.Value || replay.Protocol != input.Protocol || replay.ScopeValue != input.ScopeValue || replay.Reason != input.Reason.Trim()
                || replay.Priority != input.Priority || replay.ResponsibleOwner != input.ResponsibleOwner?.Trim()
                || replay.EvidenceReference != input.EvidenceReference.Trim() || replay.EvidenceObservationId != input.EvidenceObservationId
                || replay.MetadataFingerprint != input.MetadataFingerprint || replay.AuthorTenantId != scope.Identity.TenantId
                || replay.AuthorObjectId != scope.Identity.ObjectId)
            { throw new ConflictException(); }
            return;
        }
        var revision = await Rows(db, project, objectId).Select(x => (long?)x.Revision).MaxAsync(token) ?? 0;
        var basis = await BasisAsync(db, item, token);
        if (revision != input.ExpectedRevision || input.MetadataFingerprint != DecisionBasis.Fingerprint(basis))
        { throw new ConflictException(); }
        if (input.EvidenceObservationId.HasValue && !await (from o in db.ObjectObservations
                                                            join s in db.SectionRuns on new { o.WorkspaceId, Id = o.SectionRunId } equals new { s.WorkspaceId, s.Id }
                                                            join r in db.CollectionRuns on new { s.WorkspaceId, Id = s.RunId } equals new { r.WorkspaceId, r.Id }
                                                            where o.WorkspaceId == project.WorkspaceId && o.ObjectId == objectId && o.Id == input.EvidenceObservationId
                                                                && r.ProjectId == projectId && r.EnvironmentId == item.EnvironmentId && s.PublishedAtUtc != null
                                                            select o.Id).AnyAsync(token))
        { throw new AccessDeniedException(); }
        db.Assessments.Add(new Assessment
        {
            Id = input.OperationId,
            WorkspaceId = project.WorkspaceId,
            ProjectId = projectId,
            EnvironmentId = item.EnvironmentId,
            ObjectId = objectId,
            Kind = definition.Kind,
            Revision = revision + 1,
            Value = input.Value,
            Protocol = input.Protocol,
            ScopeValue = input.ScopeValue,
            Priority = input.Priority,
            ResponsibleOwner = input.ResponsibleOwner?.Trim(),
            Reason = input.Reason.Trim(),
            EvidenceReference = input.EvidenceReference.Trim(),
            EvidenceObservationId = input.EvidenceObservationId,
            MetadataFingerprint = input.MetadataFingerprint,
            BasisJson = basis,
            AuthorTenantId = scope.Identity.TenantId,
            AuthorObjectId = scope.Identity.ObjectId
        });
        db.AuditEvents.Add(new AuditEvent
        {
            WorkspaceId = project.WorkspaceId,
            ActorTenantId = scope.Identity.TenantId,
            ActorObjectId = scope.Identity.ObjectId,
            Action = definition.AuditAction,
            ResourceId = input.OperationId,
            CorrelationId = System.Diagnostics.Activity.Current?.TraceId.ToString() ?? Guid.NewGuid().ToString("N")
        });
        await db.SaveChangesAsync(token);
        await DecisionReviewProjection.RefreshAsync(db, project.WorkspaceId, projectId, [objectId], token);
        if (definition.Kind == AssessmentKind.SsoDependency)
        { await ApplicationDecisionService.RefreshAsync(db, project, token, [objectId]); }
        await db.SaveChangesAsync(token);
        await transaction.CommitAsync(token);
    }

    private IQueryable<Assessment> Rows(ClarityDbContext db, Project project, Guid objectId) =>
        db.Assessments.AsNoTracking().Where(x => x.WorkspaceId == project.WorkspaceId && x.ProjectId == project.Id
            && x.ObjectId == objectId && x.Kind == definition.Kind);

    private async Task<InventoryObject> SubjectAsync(ClarityDbContext db, Project project, Guid objectId, CancellationToken token) =>
        await (from i in db.InventoryObjects.AsNoTracking()
               join e in db.Environments on new { i.WorkspaceId, Id = i.EnvironmentId } equals new { e.WorkspaceId, e.Id }
               where i.WorkspaceId == project.WorkspaceId && e.ProjectId == project.Id && i.Id == objectId
                   && e.Kind == EnvironmentKind.M365Tenant && definition.ObjectTypes.Contains(i.Type)
                   && (definition.Kind != AssessmentKind.ApplicationPriority || e.Role == EnvironmentRole.Source)
                   && db.ExternalKeys.Any(k => k.WorkspaceId == i.WorkspaceId && k.ObjectId == i.Id && k.IsPrimary && k.Namespace == "microsoft.graph")
               select i).SingleOrDefaultAsync(token) ?? throw new AccessDeniedException();

    private async Task<string> BasisAsync(ClarityDbContext db, InventoryObject item, CancellationToken token)
    {
        if (definition.Kind == AssessmentKind.ApplicationPriority)
        {
            return DecisionBasis.Serialize(InventoryPresence.Observed, []);
        }
        if (definition.Kind == AssessmentKind.SsoDependency)
        {
            var facts = await DecisionReviewProjection.FactsAsync(db, item.WorkspaceId, [item.Id], token);
            return facts[item.Id].Basis(DecisionKind.SsoDependency);
        }
        var values = await db.CurrentValues.AsNoTracking()
            .Where(x => x.WorkspaceId == item.WorkspaceId && x.ObjectId == item.Id && definition.CriticalFields.Contains(x.Field))
            .Select(x => new { x.Field, x.ValueJson, x.Conflicting }).ToListAsync(token);
        return DecisionBasis.Serialize(item.Presence, values.Select(x => new BasisValue(x.Field, x.ValueJson, x.Conflicting)));
    }

}
