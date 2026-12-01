using System.Text.Json;
using Clarity.Contracts;
using Clarity.Core;
using Microsoft.EntityFrameworkCore;

namespace Clarity.Infrastructure;

public sealed record ApplicationPrioritizationRow(Guid Id, string? Name, string Type, InventoryPresence Presence,
    Guid? LinkedObjectId, ApplicationPriorityValue? Priority, string? Owner, ScopeValue? Scope, string? Wave,
    long? Users, long? SuccessfulEvents, long? FailedEvents, long? MixedEvents, DateTimeOffset? LastSeenUtc);

/// <summary>Application inventory and one declared usage snapshot; usage never changes consultant decisions.</summary>
public sealed class ApplicationPrioritization(IDbContextFactory<ClarityDbContext> factory, IProjectAccess access)
{
    public async Task<ApplicationUsageSnapshotView?> LatestSnapshotAsync(Guid projectId, Guid environmentId, CancellationToken token = default)
    {
        var project = await access.RequireAsync(projectId, WorkspaceOperation.Read, token);
        await using var db = await factory.CreateDbContextAsync(token);
        var environment = await ImportService.EnvironmentAsync(db, project, environmentId, token);
        if (environment.Kind != EnvironmentKind.M365Tenant || environment.Role != EnvironmentRole.Source)
        {
            throw new AccessDeniedException();
        }
        var snapshot = await db.ApplicationUsageSnapshots.AsNoTracking().Where(s => s.WorkspaceId == project.WorkspaceId
            && s.ProjectId == projectId && s.EnvironmentId == environmentId && s.ConfirmedAtUtc != null)
            .OrderByDescending(s => s.ConfirmedAtUtc).ThenByDescending(s => s.Id).FirstOrDefaultAsync(token);
        if (snapshot is null) { return null; }
        var context = JsonSerializer.Deserialize<ApplicationUsageContext>(snapshot.ContextJson, ContractJson.Options)?.Normalize()
            ?? throw new ConflictException();
        return new(snapshot.Id, snapshot.EnvironmentId, snapshot.CreatedAtUtc, snapshot.ConfirmedAtUtc, snapshot.PurgedAtUtc,
            snapshot.ContentHash, context);
    }

    public async Task<PageResult<ApplicationPrioritizationRow>> PageAsync(Guid projectId, Guid environmentId, Guid? snapshotId,
        PageRequest page, CancellationToken token = default)
    {
        page.Validate();
        var project = await access.RequireAsync(projectId, WorkspaceOperation.Read, token);
        await using var db = await factory.CreateDbContextAsync(token);
        var environment = await ImportService.EnvironmentAsync(db, project, environmentId, token);
        if (environment.Kind != EnvironmentKind.M365Tenant || environment.Role != EnvironmentRole.Source)
        {
            throw new AccessDeniedException();
        }
        if (snapshotId is { } selected && !await db.ApplicationUsageSnapshots.AnyAsync(s => s.WorkspaceId == project.WorkspaceId
            && s.ProjectId == projectId && s.EnvironmentId == environmentId && s.Id == selected && s.ConfirmedAtUtc != null, token))
        {
            throw new AccessDeniedException();
        }

        var ws = project.WorkspaceId;
        var objects = db.InventoryObjects.AsNoTracking().Where(i => i.WorkspaceId == ws && i.EnvironmentId == environmentId
            && DecisionReview.SsoTypes.Contains(i.Type));
        if (!string.IsNullOrWhiteSpace(page.Search))
        {
            var search = page.Search.Trim().ToUpperInvariant();
            objects = objects.Where(i => i.SearchName != null && i.SearchName.StartsWith(search));
        }
        var keys = from k in db.AlternateKeyPeriods.AsNoTracking()
                   join i in db.InventoryObjects.AsNoTracking() on new { k.WorkspaceId, Id = k.ObjectId } equals new { i.WorkspaceId, i.Id }
                   where k.WorkspaceId == ws && k.EnvironmentId == environmentId && k.Namespace == "appId"
                       && k.ValidUntilUtc == null && i.Presence != InventoryPresence.Deleted
                       && (k.Type == "application" && i.Type == "application" || k.Type == "servicePrincipal" && i.Type == "servicePrincipal")
                   select k;
        var links = db.InventoryRelationships.AsNoTracking().Where(r => r.WorkspaceId == ws && r.EnvironmentId == environmentId
            && r.IsCurrent && r.RelationType == "servicePrincipalForApplication" && r.FromObjectId != null && r.ToObjectId != null);
        var usages = db.ApplicationUsageRows.AsNoTracking().Where(r => r.WorkspaceId == ws && r.SnapshotId == snapshotId);
        var rows = from i in objects
                   let appId = keys.Where(k => k.ObjectId == i.Id).Select(k => k.NormalizedValue).Distinct().Count() == 1
                       ? keys.Where(k => k.ObjectId == i.Id).Select(k => k.NormalizedValue).FirstOrDefault() : null
                   let registrationCount = keys.Where(k => k.NormalizedValue == appId && k.Type == "application")
                       .Select(k => k.ObjectId).Distinct().Count()
                   let principalCount = keys.Where(k => k.NormalizedValue == appId && k.Type == "servicePrincipal")
                       .Select(k => k.ObjectId).Distinct().Count()
                   let mayAttribute = appId != null && registrationCount <= 1 && principalCount <= 1
                       && (i.Type == "application" || registrationCount == 0)
                       && usages.Count(r => r.AppId == appId) == 1
                   let usage = usages.Where(r => mayAttribute && r.AppId == appId).FirstOrDefault()
                   let assessment = db.Assessments.Where(a => a.WorkspaceId == ws && a.ProjectId == projectId
                       && a.ObjectId == i.Id && a.Kind == AssessmentKind.ApplicationPriority).OrderByDescending(a => a.Revision).FirstOrDefault()
                   let scope = db.ScopeDecisions.Where(d => d.WorkspaceId == ws && d.ProjectId == projectId && d.ObjectId == i.Id).FirstOrDefault()
                   select new
                   {
                       i.Id,
                       Name = i.DisplayName,
                       i.Type,
                       i.Presence,
                       LinkedObjectId = i.Type == "application"
                           ? links.Where(r => r.ToObjectId == i.Id).Select(r => r.FromObjectId).Distinct().Count() == 1
                               ? links.Where(r => r.ToObjectId == i.Id).Select(r => r.FromObjectId).FirstOrDefault() : null
                           : links.Where(r => r.FromObjectId == i.Id).Select(r => r.ToObjectId).Distinct().Count() == 1
                               ? links.Where(r => r.FromObjectId == i.Id).Select(r => r.ToObjectId).FirstOrDefault() : null,
                       Priority = assessment == null ? null : assessment.Priority,
                       Owner = assessment == null ? null : assessment.ResponsibleOwner,
                       Scope = scope == null ? (ScopeValue?)null : scope.Value,
                       Wave = scope == null ? null : scope.Wave,
                       Users = usage == null ? null : usage.IdentifiableUsers,
                       SuccessfulEvents = usage == null ? null : usage.SuccessfulEvents,
                       FailedEvents = usage == null ? null : usage.FailedEvents,
                       MixedEvents = usage == null ? null : usage.MixedEvents,
                       LastSeenUtc = usage == null ? null : usage.LastSeenUtc
                   };

        var count = await objects.CountAsync(token);
        var ordered = (page.Sort, page.Descending) switch
        {
            (nameof(ApplicationPrioritizationRow.Users), true) => rows.OrderByDescending(r => r.Users),
            (nameof(ApplicationPrioritizationRow.Users), false) => rows.OrderBy(r => r.Users == null).ThenBy(r => r.Users),
            (nameof(ApplicationPrioritizationRow.SuccessfulEvents), true) => rows.OrderByDescending(r => r.SuccessfulEvents),
            (nameof(ApplicationPrioritizationRow.SuccessfulEvents), false) => rows.OrderBy(r => r.SuccessfulEvents == null).ThenBy(r => r.SuccessfulEvents),
            (nameof(ApplicationPrioritizationRow.LastSeenUtc), true) => rows.OrderByDescending(r => r.LastSeenUtc),
            (nameof(ApplicationPrioritizationRow.LastSeenUtc), false) => rows.OrderBy(r => r.LastSeenUtc == null).ThenBy(r => r.LastSeenUtc),
            (null or "" or nameof(ApplicationPrioritizationRow.Name), true) => rows.OrderByDescending(r => r.Name),
            (null or "" or nameof(ApplicationPrioritizationRow.Name), false) => rows.OrderBy(r => r.Name),
            _ => throw new ArgumentException("Unknown application sort column.")
        };
        var result = await ordered.ThenBy(r => r.Id).Skip(page.Start).Take(page.Count).ToListAsync(token);
        return new(result.Select(r => new ApplicationPrioritizationRow(r.Id, r.Name, r.Type, r.Presence, r.LinkedObjectId, r.Priority, r.Owner,
            r.Scope, r.Wave, r.Users, r.SuccessfulEvents, r.FailedEvents, r.MixedEvents, r.LastSeenUtc)).ToList(), count);
    }
}
