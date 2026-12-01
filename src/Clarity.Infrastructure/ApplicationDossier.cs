using System.Text;
using Clarity.Core;
using Microsoft.EntityFrameworkCore;

namespace Clarity.Infrastructure;

/// <summary>Produces a read-only evidence and manual preparation checklist for one application.</summary>
public sealed class ApplicationDossier(IDbContextFactory<ClarityDbContext> factory, IProjectAccess access,
    IWorkspaceContext workspace, IExportText text)
{
    public async Task<byte[]> DownloadAsync(Guid projectId, Guid objectId, Guid targetEnvironmentId, CancellationToken token = default)
    {
        var project = await access.RequireAsync(projectId, WorkspaceOperation.Export, token);
        if (project.Scenario == ProjectScenario.AuditOnly) { throw new ArgumentException("A migration target is required."); }
        await using var db = await factory.CreateDbContextAsync(token);
        var source = await (from item in db.InventoryObjects.AsNoTracking()
                            join environment in db.Environments.AsNoTracking()
                                on new { item.WorkspaceId, Id = item.EnvironmentId } equals new { environment.WorkspaceId, environment.Id }
                            join key in db.ExternalKeys.AsNoTracking()
                                on new { item.WorkspaceId, ObjectId = item.Id } equals new { key.WorkspaceId, key.ObjectId }
                            where item.WorkspaceId == project.WorkspaceId && item.Id == objectId && environment.ProjectId == projectId
                                && environment.Kind == EnvironmentKind.M365Tenant && environment.Role == EnvironmentRole.Source
                                && (item.Type == "application" || item.Type == "servicePrincipal")
                                && key.IsPrimary && key.Namespace == "microsoft.graph"
                            select new { Item = item, Environment = environment.ExternalId, key.ExternalId }).SingleOrDefaultAsync(token)
            ?? throw new AccessDeniedException();
        var target = await db.Environments.AsNoTracking().SingleOrDefaultAsync(e => e.WorkspaceId == project.WorkspaceId && e.ProjectId == projectId
            && e.Id == targetEnvironmentId && e.Role == EnvironmentRole.Target && e.Kind == EnvironmentKind.M365Tenant, token)
            ?? throw new AccessDeniedException();
        var values = await db.CurrentValues.AsNoTracking().Where(v => v.WorkspaceId == project.WorkspaceId && v.ObjectId == objectId
            && SsoDecisionBasis.Fields.Contains(v.Field)).OrderBy(v => v.Field)
            .Select(v => new { v.Field, v.ValueJson, v.Conflicting }).ToListAsync(token);
        var dependency = await db.Assessments.AsNoTracking().Where(a => a.WorkspaceId == project.WorkspaceId && a.ProjectId == projectId
            && a.ObjectId == objectId && a.Kind == AssessmentKind.SsoDependency).OrderByDescending(a => a.Revision).FirstOrDefaultAsync(token);
        var priority = await db.Assessments.AsNoTracking().Where(a => a.WorkspaceId == project.WorkspaceId && a.ProjectId == projectId
            && a.ObjectId == objectId && a.Kind == AssessmentKind.ApplicationPriority).OrderByDescending(a => a.Revision).FirstOrDefaultAsync(token);
        var scope = await db.ScopeDecisions.AsNoTracking().SingleOrDefaultAsync(d => d.WorkspaceId == project.WorkspaceId
            && d.ProjectId == projectId && d.ObjectId == objectId, token);
        var reviewFlag = await db.ReviewFlags.AsNoTracking().SingleOrDefaultAsync(f => f.WorkspaceId == project.WorkspaceId && f.ProjectId == projectId
            && f.ObjectId == objectId && f.Kind == DecisionKind.SsoDependency, token);
        var applicationDecisions = await db.Assessments.AsNoTracking()
            .Where(a => a.WorkspaceId == project.WorkspaceId && a.ProjectId == projectId && a.ObjectId == objectId
                && a.TargetEnvironmentId == targetEnvironmentId
                && (a.Kind == AssessmentKind.ApplicationPreparation || a.Kind == AssessmentKind.ApplicationVerification)
                && !db.Assessments.Any(b => b.WorkspaceId == a.WorkspaceId && b.ProjectId == a.ProjectId && b.ObjectId == a.ObjectId
                    && b.Kind == a.Kind && b.TargetEnvironmentId == a.TargetEnvironmentId && b.Revision > a.Revision))
            .OrderBy(a => a.Kind).ToListAsync(token);
        var applicationFlags = await db.ReviewFlags.AsNoTracking().Where(f => f.WorkspaceId == project.WorkspaceId && f.ProjectId == projectId
            && f.ObjectId == objectId && f.TargetEnvironmentId == targetEnvironmentId
            && (f.Kind == DecisionKind.ApplicationPreparation || f.Kind == DecisionKind.ApplicationVerification)).ToListAsync(token);
        var needsReview = false;
        if (dependency is not null)
        {
            var facts = await DecisionReviewProjection.FactsAsync(db, project.WorkspaceId, [objectId], token);
            var basis = facts[objectId].Basis(DecisionKind.SsoDependency);
            needsReview = SsoDecisionBasis.Changes(dependency.BasisJson, basis).Count > 0
                || reviewFlag is not null && !SsoDecisionBasis.CanClearReview(reviewFlag.ChangesJson, dependency.BasisJson, basis);
        }
        var mappings = await (from m in db.MappingDecisions.AsNoTracking()
                              join item in db.InventoryObjects.AsNoTracking()
                                  on new { m.WorkspaceId, Id = m.EntraObjectId } equals new { item.WorkspaceId, item.Id }
                              where m.WorkspaceId == project.WorkspaceId && m.ProjectId == projectId && m.Kind == MappingKind.SourceTarget
                                  && m.AdObjectId == objectId && m.EntraEnvironmentId == targetEnvironmentId && m.State != MappingState.Rejected
                              orderby m.Id
                              select new { item.Id, item.DisplayName, m.State }).ToListAsync(token);

        var output = new StringBuilder();
        output.AppendLine(text["Dossier_Title"]).AppendLine($"{text["Date"]}: {DateTimeOffset.UtcNow:u}")
            .AppendLine(text["Dossier_Limit"]).AppendLine();
        Line("Export_Project", project.Name);
        Line("CollectionEnvironment", source.Environment);
        Line("TechnicalId", source.ExternalId);
        Line("Name", source.Item.DisplayName ?? objectId.ToString());
        Line("ObjectType", text["ObjectType_" + source.Item.Type]);
        Line("Status", text[source.Item.Presence.ToString()]);
        Line("Dossier_Target", string.IsNullOrWhiteSpace(target.ExternalId) ? $"{text[target.TargetState.ToString()]} · {target.Id}" : target.ExternalId);
        output.AppendLine().AppendLine(text["Dossier_Decisions"]);
        Line("ScopeDecisionValue", scope is null ? text["Export_Undecided"] : text["ScopeDecision_" + scope.Value]);
        Line("MigrationWave", scope?.Wave ?? text["NoWave"]);
        Line("ApplicationPriority", text["ApplicationPriority_" + (priority?.Priority ?? ApplicationPriorityValue.ToQualify)]);
        Line("ApplicationResponsibleOwner", string.IsNullOrWhiteSpace(priority?.ResponsibleOwner) ? text["ApplicationOwnerMissing"] : priority.ResponsibleOwner);
        if (priority is not null)
        {
            Line("SsoAuthor", $"{priority.AuthorTenantId}/{priority.AuthorObjectId} · {priority.RecordedAtUtc:u}");
            Line("Justification", priority.Reason);
        }
        Line("SsoQualification", dependency is null ? text["ApplicationPriority_ToQualify"]
            : $"{text["SsoDependency_" + dependency.Value]} · {text["SsoProtocol_" + dependency.Protocol]} · {dependency.RecordedAtUtc:u}");
        if (dependency is not null)
        {
            Line("SsoAuthor", $"{dependency.AuthorTenantId}/{dependency.AuthorObjectId}");
            Line("Justification", dependency.Reason);
            Line("SsoEvidenceReference", string.IsNullOrWhiteSpace(dependency.EvidenceReference) ? text["Unknown"] : dependency.EvidenceReference);
            if (dependency.EvidenceObservationId is { } observation) { Line("Dossier_Observation", observation.ToString()); }
            Line("Status", text[needsReview ? "ToReview" : "Dossier_NoReview"]);
        }
        foreach (var decision in applicationDecisions)
        {
            var decisionKind = DecisionReviewProjection.Kind(decision.Kind);
            var basis = await ApplicationDecisionService.BasisAsync(db, project, objectId, targetEnvironmentId, decision.Kind, token);
            var flag = applicationFlags.SingleOrDefault(f => f.Kind == decisionKind);
            var changes = ApplicationDecisionBasis.PendingChanges(decision.BasisJson, basis, flag?.ChangesJson);
            var review = changes.Count > 0;
            var value = decision.Kind == AssessmentKind.ApplicationPreparation
                ? text["ApplicationPreparation_" + decision.PreparationAction]
                : text["ApplicationVerification_" + decision.VerificationValue];
            Line("DecisionKind_" + decisionKind, value);
            Line("SsoAuthor", $"{decision.AuthorTenantId}/{decision.AuthorObjectId} · {decision.RecordedAtUtc:u}");
            Line("Justification", decision.Reason);
            Line("SsoEvidenceReference", string.IsNullOrWhiteSpace(decision.EvidenceReference) ? text["Unknown"] : decision.EvidenceReference);
            if (decision.Kind == AssessmentKind.ApplicationPreparation)
            {
                Line("ApplicationResponsibleOwner", string.IsNullOrWhiteSpace(decision.ResponsibleOwner) ? text["ApplicationOwnerMissing"] : decision.ResponsibleOwner);
                Line("ApplicationPrerequisites", string.IsNullOrWhiteSpace(decision.Prerequisites) ? text["Unknown"] : decision.Prerequisites);
            }
            Line("Status", text[review ? "ToReview" : "Dossier_NoReview"]);
            foreach (var change in changes)
            {
                output.AppendLine($"{Safe(ApplicationReviewText.Field(change, text))}: {Safe(ApplicationReviewText.Value(change, change.Before, text))} -> {Safe(ApplicationReviewText.Value(change, change.After, text))}");
            }
        }
        output.AppendLine().AppendLine(text["Dossier_Mapping"]);
        if (mappings.Count == 0) { output.AppendLine(text["Dossier_NoMapping"]); }
        foreach (var mapping in mappings)
        {
            output.AppendLine($"{Safe(mapping.DisplayName ?? mapping.Id.ToString())} · {mapping.Id} · {text[mapping.State.ToString()]}");
        }
        output.AppendLine().AppendLine(text["Dossier_Configuration"]);
        if (values.Count == 0) { output.AppendLine(text["Dossier_NoConfiguration"]); }
        foreach (var value in values)
        {
            var key = "Field_" + value.Field;
            var label = text[key];
            output.AppendLine($"{Safe(label == key ? value.Field : label)}: {Safe(value.ValueJson)}{(value.Conflicting ? " · " + text["Dossier_Conflict"] : "")}");
        }
        output.AppendLine().AppendLine(text["Dossier_Checklist"]);
        foreach (var key in new[] { "Dossier_CheckOwnership", "Dossier_CheckIdentity", "Dossier_CheckAccess", "Dossier_CheckConfiguration",
            "Dossier_CheckSecrets", "Dossier_CheckTesting" })
        { output.AppendLine($"[ ] {text[key]}"); }

        db.AuditEvents.Add(new AuditEvent
        {
            WorkspaceId = project.WorkspaceId,
            ActorTenantId = workspace.Identity.TenantId,
            ActorObjectId = workspace.Identity.ObjectId,
            Action = "ApplicationDossier.Downloaded",
            ResourceId = objectId,
            CorrelationId = System.Diagnostics.Activity.Current?.TraceId.ToString() ?? Guid.NewGuid().ToString("N")
        });
        await db.SaveChangesAsync(token);
        return Encoding.UTF8.GetBytes(output.ToString());

        void Line(string key, string? value) => output.AppendLine($"{text[key]}: {Safe(value ?? text["Unknown"])}");
    }

    private static string Safe(string value) => string.Concat(value.Select(c => char.IsControl(c) ? ' ' : c));
}
