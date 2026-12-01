using System.Text.Json;
using Clarity.Core;
using Microsoft.EntityFrameworkCore;

namespace Clarity.Infrastructure;

public sealed record ApplicationRecreationScriptInfo(Guid ApplicationId, Guid PublisherTenantId, Guid TargetTenantId)
{
    public string PreviewCommand => $".\\New-ClarityEnterprisePrincipal.1.0.0.ps1 -TargetTenantId {TargetTenantId} -ApplicationId {ApplicationId} -WhatIf";
}

/// <summary>Offers one external, explicitly reviewed operation for an observed third-party enterprise application.</summary>
public sealed class ApplicationRecreationScript(IDbContextFactory<ClarityDbContext> factory, IProjectAccess access, IWorkspaceContext workspace)
{
    private const string Resource = "Scripts/apprecreation/New-ClarityEnterprisePrincipal.ps1";

    public async Task<ApplicationRecreationScriptInfo?> InfoAsync(Guid projectId, Guid objectId, Guid targetEnvironmentId,
        CancellationToken token = default)
    {
        var project = await access.RequireAsync(projectId, WorkspaceOperation.Export, token);
        await using var db = await factory.CreateDbContextAsync(token);
        return await PrepareAsync(db, project, objectId, targetEnvironmentId, token);
    }

    public async Task<byte[]> DownloadAsync(Guid projectId, Guid objectId, Guid targetEnvironmentId, CancellationToken token = default)
    {
        var project = await access.RequireAsync(projectId, WorkspaceOperation.Export, token);
        await using var db = await factory.CreateDbContextAsync(token);
        if (await PrepareAsync(db, project, objectId, targetEnvironmentId, token) is null)
        {
            throw new ArgumentException("Script generation is not supported for this application and target.");
        }
        await using var source = typeof(ApplicationRecreationScript).Assembly.GetManifestResourceStream(Resource)
            ?? throw new InvalidOperationException("The recreation script is missing.");
        using var buffer = new MemoryStream();
        await source.CopyToAsync(buffer, token);
        db.AuditEvents.Add(new AuditEvent
        {
            WorkspaceId = project.WorkspaceId,
            ActorTenantId = workspace.Identity.TenantId,
            ActorObjectId = workspace.Identity.ObjectId,
            Action = "ApplicationRecreationScript.Downloaded",
            ResourceId = objectId,
            CorrelationId = System.Diagnostics.Activity.Current?.TraceId.ToString() ?? Guid.NewGuid().ToString("N")
        });
        await db.SaveChangesAsync(token);
        return buffer.ToArray();
    }

    private static async Task<ApplicationRecreationScriptInfo?> PrepareAsync(ClarityDbContext db, Project project, Guid objectId,
        Guid targetEnvironmentId, CancellationToken token)
    {
        if (project.Scenario == ProjectScenario.AuditOnly) { throw new ArgumentException("A migration target is required."); }
        var source = await (from item in db.InventoryObjects.AsNoTracking()
                            join environment in db.Environments.AsNoTracking()
                                on new { item.WorkspaceId, Id = item.EnvironmentId } equals new { environment.WorkspaceId, environment.Id }
                            where item.WorkspaceId == project.WorkspaceId && item.Id == objectId && environment.ProjectId == project.Id
                                && environment.Kind == EnvironmentKind.M365Tenant && environment.Role == EnvironmentRole.Source
                                && (item.Type == "application" || item.Type == "servicePrincipal")
                                && db.ExternalKeys.Any(k => k.WorkspaceId == item.WorkspaceId && k.ObjectId == item.Id
                                    && k.IsPrimary && k.Namespace == "microsoft.graph")
                            select new { item.Type, item.Presence, environment.ExternalId }).SingleOrDefaultAsync(token)
            ?? throw new AccessDeniedException();
        var target = await db.Environments.AsNoTracking().SingleOrDefaultAsync(e => e.WorkspaceId == project.WorkspaceId
            && e.ProjectId == project.Id && e.Id == targetEnvironmentId && e.Role == EnvironmentRole.Target
            && e.Kind == EnvironmentKind.M365Tenant, token) ?? throw new AccessDeniedException();
        if (source.Type != "servicePrincipal" || source.Presence != InventoryPresence.Observed || target.TargetState != TargetState.Existing
            || !Guid.TryParse(source.ExternalId, out var sourceTenant) || sourceTenant == Guid.Empty
            || !Guid.TryParse(target.ExternalId, out var targetTenant) || targetTenant == Guid.Empty || sourceTenant == targetTenant)
        {
            return null;
        }
        var fields = await db.CurrentValues.AsNoTracking().Where(v => v.WorkspaceId == project.WorkspaceId && v.ObjectId == objectId
            && (v.Field == "appId" || v.Field == "servicePrincipalType" || v.Field == "appOwnerOrganizationId"))
            .Select(v => new { v.Field, v.ValueJson, v.Conflicting }).ToListAsync(token);
        if (fields.Count != 3 || fields.Any(v => v.Conflicting)) { return null; }
        var values = fields.ToDictionary(v => v.Field, v => StringValue(v.ValueJson));
        if (!values.TryGetValue("servicePrincipalType", out var type) || type != "Application"
            || !values.TryGetValue("appId", out var appId) || !Guid.TryParse(appId, out var application) || application == Guid.Empty
            || !values.TryGetValue("appOwnerOrganizationId", out var ownerId) || !Guid.TryParse(ownerId, out var owner)
            || owner == Guid.Empty || owner == sourceTenant || owner == targetTenant)
        {
            return null;
        }
        return new(application, owner, targetTenant);
    }

    private static string? StringValue(string json)
    {
        try { return JsonSerializer.Deserialize<string>(json); }
        catch (JsonException) { return null; }
    }
}
