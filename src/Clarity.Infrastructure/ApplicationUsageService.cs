using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Clarity.Contracts;
using Clarity.Core;
using Microsoft.EntityFrameworkCore;

namespace Clarity.Infrastructure;

public enum ApplicationUsageMatch { Unresolved, Matched, Ambiguous }
public enum ApplicationUsageMetric { Users, SuccessfulEvents, MixedEvents }
public sealed record ApplicationUsageRank(string AppId, string? DisplayName, long Count);
public sealed record ApplicationUsageSnapshotView(Guid Id, Guid EnvironmentId, DateTimeOffset CreatedAtUtc,
    DateTimeOffset? ConfirmedAtUtc, DateTimeOffset? PurgedAtUtc, string ContentHash, ApplicationUsageContext Context);
public sealed record ApplicationUsagePreviewRow(ApplicationUsageRow Row, ApplicationUsageMatch Match,
    Guid? RegistrationId, Guid? ServicePrincipalId);
public sealed record ApplicationUsageSample(int Line, ApplicationUsageUser User, ApplicationUsageMatch Match, Guid? UserObjectId,
    ScopeValue? Scope, string? Wave);
public sealed record ApplicationUsageResolutionCounts(int Matched, int Unresolved, int Ambiguous);
public sealed record ApplicationConfiguredAssignment(Guid ObjectId, string Label, string Type, ScopeValue? Scope, string? Wave);
public sealed record ApplicationConfiguredAssignments(bool PrincipalResolved, IReadOnlyList<ApplicationConfiguredAssignment> Items, bool Truncated);
public sealed record ApplicationUsagePreview(ApplicationUsageSnapshotView Snapshot, ApplicationUsageContext Context,
    ApplicationUsageDiagnostics Diagnostics, ApplicationUsageResolutionCounts Resolution, IReadOnlyList<ApplicationUsagePreviewRow> Rows,
    IReadOnlyList<ApplicationUsageSample> Samples, bool SamplesTruncated);

/// <summary>Stages consultant-supplied sign-in evidence without publishing inventory or changing decisions.</summary>
public sealed class ApplicationUsageService(IDbContextFactory<ClarityDbContext> factory, IProjectAccess access,
    IWorkspaceContext scope, IArtifactStore store)
{
    public async Task<Guid> StageAsync(Guid projectId, Guid environmentId, ApplicationUsageContext requested,
        Stream source, CancellationToken ct = default)
    {
        var project = await access.RequireAsync(projectId, WorkspaceOperation.Import, ct);
        await using var db = await factory.CreateDbContextAsync(ct);
        var environment = await ImportService.EnvironmentAsync(db, project, environmentId, ct);
        var context = requested.Normalize();
        if (environment.Kind != EnvironmentKind.M365Tenant || !Guid.TryParse(environment.ExternalId, out var tenant)
            || tenant != context.TenantId)
        {
            throw new ContractException("UsageEnvironmentMismatch", "context");
        }

        using var buffer = new MemoryStream();
        try
        {
            await using var bounded = new LimitedReadStream(source, ApplicationUsageReport.Limits.Bytes, leaveOpen: true);
            await bounded.CopyToAsync(buffer, ct);
        }
        catch (ContractException error) when (error.Code == "SizeLimit")
        {
            throw new ContractException("ReportFileTooLarge", CsvReportReader.FileName);
        }
        var conversion = ApplicationUsageReport.Convert(buffer.GetBuffer().AsSpan(0, checked((int)buffer.Length)), context);
        var contextJson = JsonSerializer.Serialize(conversion.Context, ContractJson.Options);
        var diagnosticsJson = JsonSerializer.Serialize(conversion.Diagnostics, ContractJson.Options);
        var hash = Convert.ToHexStringLower(SHA256.HashData(conversion.RetainedContent));
        var interpretation = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes($"{hash}\n{contextJson}\n{diagnosticsJson}")));
        using var sanitized = new MemoryStream(conversion.RetainedContent, writable: false);
        var artifact = await store.SaveAsync(project.WorkspaceId, sanitized, ApplicationUsageReport.Limits.Bytes, ct);
        var keep = false;
        try
        {
            if (!string.Equals(artifact.ContentHash, hash, StringComparison.Ordinal)) { throw new ConflictException(); }
            await using var transaction = await db.Database.BeginTransactionAsync(ct);
            await PublicationService.LockEnvironmentAsync(db, project.WorkspaceId, environment.Id, ct);
            var existing = await db.ApplicationUsageSnapshots.SingleOrDefaultAsync(x => x.WorkspaceId == project.WorkspaceId
                && x.ProjectId == project.Id && x.EnvironmentId == environment.Id && x.InterpretationHash == interpretation
                && x.PurgedAtUtc == null, ct);
            if (existing is not null) { return existing.Id; }
            var snapshot = new ApplicationUsageSnapshot
            {
                WorkspaceId = project.WorkspaceId,
                ProjectId = project.Id,
                EnvironmentId = environment.Id,
                ContextJson = contextJson,
                DiagnosticsJson = diagnosticsJson,
                InterpretationHash = interpretation,
                ContentHash = artifact.ContentHash,
                BlobName = artifact.BlobName,
                ContentBytes = artifact.Bytes,
                ActorTenantId = scope.Identity.TenantId,
                ActorObjectId = scope.Identity.ObjectId,
                CorrelationId = Correlation()
            };
            db.ApplicationUsageSnapshots.Add(snapshot);
            db.ApplicationUsageRows.AddRange(conversion.Rows.Select(row => new ApplicationUsageRow
            {
                WorkspaceId = project.WorkspaceId,
                SnapshotId = snapshot.Id,
                Line = row.Line,
                AppId = row.AppId,
                AppDisplayName = row.AppDisplayName,
                MixedEvents = row.MixedEvents,
                SuccessfulEvents = row.SuccessfulEvents,
                FailedEvents = row.FailedEvents,
                UnknownOutcomeEvents = row.UnknownOutcomeEvents,
                IdentifiableUsers = row.IdentifiableUsers,
                UnidentifiedEvents = row.UnidentifiedEvents,
                FirstSeenUtc = row.FirstSeenUtc,
                LastSeenUtc = row.LastSeenUtc,
                SampleCoverage = row.SampleCoverage
            }));
            Audit(db, project.WorkspaceId, snapshot.Id, "ApplicationUsageStaged", snapshot.CorrelationId);
            await db.SaveChangesAsync(ct);
            await transaction.CommitAsync(ct);
            keep = true;
            return snapshot.Id;
        }
        finally
        {
            if (!keep) { await store.DeleteAsync(project.WorkspaceId, artifact.BlobName, CancellationToken.None); }
        }
    }

    public Task<ApplicationUsagePreview> PreviewAsync(Guid projectId, Guid snapshotId, CancellationToken ct = default) =>
        PreviewAsync(projectId, snapshotId, null, ct);

    public async Task<ApplicationUsagePreview> PreviewAsync(Guid projectId, Guid snapshotId, string? appId, CancellationToken ct = default)
    {
        if (appId is not null && (!Guid.TryParse(appId, out var parsed) || parsed == Guid.Empty))
        {
            throw new ContractException("UsageInvalidAppFilter", "appId");
        }
        var project = await access.RequireAsync(projectId, WorkspaceOperation.Read, ct);
        await using var db = await factory.CreateDbContextAsync(ct);
        var snapshot = await SnapshotAsync(db, project, snapshotId, ct);
        var context = Context(snapshot);
        var diagnostics = JsonSerializer.Deserialize<ApplicationUsageDiagnostics>(snapshot.DiagnosticsJson, ContractJson.Options)
            ?? throw new ConflictException();
        var sourceRows = db.ApplicationUsageRows.AsNoTracking().Where(x => x.WorkspaceId == project.WorkspaceId && x.SnapshotId == snapshot.Id);
        var resolution = await ResolutionAsync(db, snapshot, sourceRows, ct);
        var rows = await sourceRows.OrderBy(x => x.Line).Take(20).ToListAsync(ct);
        var matched = await MatchAsync(db, snapshot, rows, ct);
        var normalizedAppId = appId is null ? null : Guid.Parse(appId).ToString();
        var (samples, truncated) = context.RetainUserDetails && snapshot.PurgedAtUtc is null
            ? await SamplesAsync(db, snapshot, context, normalizedAppId, ct) : (Array.Empty<ApplicationUsageSample>(), false);
        Audit(db, project.WorkspaceId, snapshot.Id, "ApplicationUsagePreviewed", Correlation());
        await db.SaveChangesAsync(ct);
        return new(View(snapshot), context, diagnostics, resolution, matched, samples, truncated);
    }

    public Task<PageResult<ApplicationUsagePreviewRow>> RowsAsync(Guid projectId, Guid snapshotId, PageRequest page,
        CancellationToken ct = default) => RowsAsync(projectId, snapshotId, page, null, ct);

    public async Task<PageResult<ApplicationUsagePreviewRow>> RowsAsync(Guid projectId, Guid snapshotId, PageRequest page,
        string? appId, CancellationToken ct = default)
    {
        page.Validate();
        if (appId is not null && (!Guid.TryParse(appId, out var parsed) || parsed == Guid.Empty))
        {
            throw new ArgumentException("Invalid application identifier.");
        }
        var normalizedAppId = appId is null ? null : Guid.Parse(appId).ToString();
        var project = await access.RequireAsync(projectId, WorkspaceOperation.Read, ct);
        await using var db = await factory.CreateDbContextAsync(ct);
        var snapshot = await SnapshotAsync(db, project, snapshotId, ct);
        var query = db.ApplicationUsageRows.AsNoTracking().Where(x => x.WorkspaceId == project.WorkspaceId && x.SnapshotId == snapshot.Id);
        if (normalizedAppId is not null) { query = query.Where(x => x.AppId == normalizedAppId); }
        if (page.Search.Length > 0)
        {
            query = query.Where(x => x.AppId != null && x.AppId.Contains(page.Search)
                || x.AppDisplayName != null && x.AppDisplayName.Contains(page.Search));
        }
        var count = await query.CountAsync(ct);
        var rows = await query.OrderBy(x => x.Line).Skip(page.Start).Take(page.Count).ToListAsync(ct);
        return new(await MatchAsync(db, snapshot, rows, ct), count);
    }

    public async Task<IReadOnlyList<ApplicationUsageRank>> RankingAsync(Guid projectId, Guid snapshotId,
        ApplicationUsageMetric metric, CancellationToken ct = default)
    {
        var project = await access.RequireAsync(projectId, WorkspaceOperation.Read, ct);
        await using var db = await factory.CreateDbContextAsync(ct);
        var snapshot = await SnapshotAsync(db, project, snapshotId, ct);
        var context = Context(snapshot);
        if (!Enum.IsDefined(metric) || metric == ApplicationUsageMetric.SuccessfulEvents && context.Format != ApplicationUsageFormat.SigninV2
            || metric == ApplicationUsageMetric.MixedEvents && context.Format != ApplicationUsageFormat.Legacy)
        {
            throw new ArgumentException("Metric is unavailable for this snapshot.");
        }
        var rows = db.ApplicationUsageRows.AsNoTracking().Where(x => x.WorkspaceId == project.WorkspaceId && x.SnapshotId == snapshot.Id);
        var unique = rows.Where(row => row.AppId != null && rows.Count(other => other.AppId == row.AppId) == 1);
        var values = metric switch
        {
            ApplicationUsageMetric.Users => unique.Select(x => new { x.AppId, x.AppDisplayName, Count = x.IdentifiableUsers }),
            ApplicationUsageMetric.SuccessfulEvents => unique.Select(x => new { x.AppId, x.AppDisplayName, Count = x.SuccessfulEvents }),
            _ => unique.Select(x => new { x.AppId, x.AppDisplayName, Count = x.MixedEvents })
        };
        var top = await values.Where(x => x.Count != null).OrderByDescending(x => x.Count).ThenBy(x => x.AppId).Take(10).ToListAsync(ct);
        return top.Select(x => new ApplicationUsageRank(x.AppId!, x.AppDisplayName, x.Count!.Value)).ToArray();
    }

    public async Task<ApplicationConfiguredAssignments> AssignmentsAsync(Guid projectId, Guid snapshotId, string appId, CancellationToken ct = default)
    {
        if (!Guid.TryParse(appId, out var parsed) || parsed == Guid.Empty) { throw new ArgumentException("Invalid application identifier."); }
        var project = await access.RequireAsync(projectId, WorkspaceOperation.Read, ct);
        await using var db = await factory.CreateDbContextAsync(ct);
        var snapshot = await SnapshotAsync(db, project, snapshotId, ct);
        var context = Context(snapshot);
        if (!context.RetainUserDetails || snapshot.PurgedAtUtc is not null) { throw new AccessDeniedException(); }
        var normalized = parsed.ToString();
        var row = await db.ApplicationUsageRows.AsNoTracking().Where(r => r.WorkspaceId == project.WorkspaceId
            && r.SnapshotId == snapshotId && r.AppId == normalized).OrderBy(r => r.Line).FirstOrDefaultAsync(ct);
        if (row is null) { return new(false, [], false); }
        var match = (await MatchAsync(db, snapshot, [row], ct))[0];
        if (match.Match != ApplicationUsageMatch.Matched || match.ServicePrincipalId is not { } principal)
        { return new(false, [], false); }
        var query = (from resource in db.InventoryRelationships.AsNoTracking()
                     join assignment in db.InventoryRelationships.AsNoTracking()
                         on new { resource.WorkspaceId, resource.EnvironmentId, Id = resource.FromObjectId }
                         equals new { assignment.WorkspaceId, assignment.EnvironmentId, Id = assignment.FromObjectId }
                     join item in db.InventoryObjects.AsNoTracking()
                         on new { assignment.WorkspaceId, Id = assignment.ToObjectId } equals new { item.WorkspaceId, Id = (Guid?)item.Id }
                     where resource.WorkspaceId == project.WorkspaceId && resource.EnvironmentId == snapshot.EnvironmentId
                         && resource.IsCurrent && resource.RelationType == "appRoleAssignmentResource"
                         && resource.FromObjectId != null && resource.ToObjectId == principal
                         && assignment.IsCurrent && assignment.RelationType == "appRoleAssignmentPrincipal"
                         && item.EnvironmentId == snapshot.EnvironmentId
                     select new { item.Id, item.DisplayName, item.UserPrincipalName, item.Type }).Distinct();
        var found = await query.OrderBy(i => i.DisplayName).ThenBy(i => i.Id).Take(51).ToListAsync(ct);
        var ids = found.Take(50).Select(i => i.Id).ToArray();
        var decisions = await db.ScopeDecisions.AsNoTracking().Where(d => d.WorkspaceId == project.WorkspaceId && d.ProjectId == projectId
            && d.EnvironmentId == snapshot.EnvironmentId && ids.Contains(d.ObjectId))
            .Select(d => new { d.ObjectId, d.Value, d.Wave }).ToDictionaryAsync(d => d.ObjectId, ct);
        return new(true, found.Take(50).Select(item =>
        {
            var decision = decisions.GetValueOrDefault(item.Id);
            return new ApplicationConfiguredAssignment(item.Id, item.DisplayName ?? item.UserPrincipalName ?? item.Id.ToString(),
                item.Type, decision?.Value, decision?.Wave);
        }).ToArray(), found.Count > 50);
    }

    public async Task ConfirmAsync(Guid projectId, Guid snapshotId, CancellationToken ct = default)
    {
        var project = await access.RequireAsync(projectId, WorkspaceOperation.Import, ct);
        await using var db = await factory.CreateDbContextAsync(ct);
        var snapshot = await SnapshotAsync(db, project, snapshotId, ct);
        var diagnostics = JsonSerializer.Deserialize<ApplicationUsageDiagnostics>(snapshot.DiagnosticsJson, ContractJson.Options)
            ?? throw new ConflictException();
        if (diagnostics.DataRows > 0 && diagnostics.UsableRows == 0)
        {
            throw new ContractException("ReportNoUsableRows", CsvReportReader.FileName);
        }
        if (snapshot.PurgedAtUtc is not null) { throw new FileExpiredException("RawFilePurged"); }
        await using (var content = await store.OpenAsync(project.WorkspaceId, snapshot.BlobName, ct))
        await using (var bounded = new LimitedReadStream(content, ApplicationUsageReport.Limits.Bytes))
        {
            var actual = Convert.ToHexStringLower(await SHA256.HashDataAsync(bounded, ct));
            if (!string.Equals(actual, snapshot.ContentHash, StringComparison.Ordinal)) { throw new ConflictException(); }
        }
        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        await PublicationService.LockEnvironmentAsync(db, project.WorkspaceId, snapshot.EnvironmentId, ct);
        await db.Entry(snapshot).ReloadAsync(ct);
        if (snapshot.PurgedAtUtc is not null) { throw new FileExpiredException("RawFilePurged"); }
        if (snapshot.ConfirmedAtUtc is null)
        {
            snapshot.ConfirmedAtUtc = DateTimeOffset.UtcNow;
            Audit(db, project.WorkspaceId, snapshot.Id, "ApplicationUsageConfirmed", Correlation());
            await db.SaveChangesAsync(ct);
        }
        await transaction.CommitAsync(ct);
    }

    public async Task<RawDownload> DownloadAsync(Guid projectId, Guid snapshotId, CancellationToken ct = default)
    {
        var project = await access.RequireAsync(projectId, WorkspaceOperation.Read, ct);
        await using var db = await factory.CreateDbContextAsync(ct);
        var snapshot = await SnapshotAsync(db, project, snapshotId, ct);
        if (snapshot.PurgedAtUtc is not null) { throw new FileExpiredException("RawFilePurged"); }
        Audit(db, project.WorkspaceId, snapshot.Id, "ApplicationUsageDownloaded", Correlation());
        await db.SaveChangesAsync(ct);
        return new(await store.OpenAsync(project.WorkspaceId, snapshot.BlobName, ct), "text/csv", "application-signins.csv");
    }

    public async Task<PageResult<ApplicationUsageSnapshotView>> SnapshotsAsync(Guid projectId, Guid environmentId,
        PageRequest page, CancellationToken ct = default)
    {
        page.Validate();
        var project = await access.RequireAsync(projectId, WorkspaceOperation.Read, ct);
        await using var db = await factory.CreateDbContextAsync(ct);
        await ImportService.EnvironmentAsync(db, project, environmentId, ct);
        var query = db.ApplicationUsageSnapshots.AsNoTracking().Where(x => x.WorkspaceId == project.WorkspaceId
            && x.ProjectId == projectId && x.EnvironmentId == environmentId && x.ContentHash.Contains(page.Search));
        var count = await query.CountAsync(ct);
        var ordered = page.Descending ? query.OrderByDescending(x => x.CreatedAtUtc).ThenBy(x => x.Id)
            : query.OrderBy(x => x.CreatedAtUtc).ThenBy(x => x.Id);
        var snapshots = await ordered.Skip(page.Start).Take(page.Count).ToListAsync(ct);
        return new(snapshots.Select(View).ToArray(), count);
    }

    private static ApplicationUsageSnapshotView View(ApplicationUsageSnapshot snapshot) =>
        new(snapshot.Id, snapshot.EnvironmentId, snapshot.CreatedAtUtc, snapshot.ConfirmedAtUtc, snapshot.PurgedAtUtc,
            snapshot.ContentHash, Context(snapshot));

    public async Task<byte[]> DownloadQueryAsync(Guid projectId, Guid environmentId, CancellationToken ct = default)
    {
        var project = await access.RequireAsync(projectId, WorkspaceOperation.Read, ct);
        await using var db = await factory.CreateDbContextAsync(ct);
        var environment = await ImportService.EnvironmentAsync(db, project, environmentId, ct);
        if (environment.Kind != EnvironmentKind.M365Tenant) { throw new ContractException("UsageEnvironmentMismatch", "context"); }
        Audit(db, project.WorkspaceId, environment.Id, "ApplicationUsageQueryDownloaded", Correlation());
        await db.SaveChangesAsync(ct);
        return Encoding.UTF8.GetBytes(ScriptBundle.ApplicationUsageQuery());
    }

    private static ApplicationUsageContext Context(ApplicationUsageSnapshot snapshot) =>
        JsonSerializer.Deserialize<ApplicationUsageContext>(snapshot.ContextJson, ContractJson.Options)?.Normalize() ?? throw new ConflictException();

    private static async Task<ApplicationUsageSnapshot> SnapshotAsync(ClarityDbContext db, Project project, Guid id, CancellationToken ct) =>
        await db.ApplicationUsageSnapshots.SingleOrDefaultAsync(x => x.WorkspaceId == project.WorkspaceId && x.ProjectId == project.Id
            && x.Id == id, ct) ?? throw new AccessDeniedException();

    private static async Task<ApplicationUsageResolutionCounts> ResolutionAsync(ClarityDbContext db,
        ApplicationUsageSnapshot snapshot, IQueryable<ApplicationUsageRow> rows, CancellationToken ct)
    {
        var keys = from key in db.AlternateKeyPeriods.AsNoTracking()
                   join item in db.InventoryObjects.AsNoTracking() on new { key.WorkspaceId, Id = key.ObjectId }
                       equals new { item.WorkspaceId, item.Id }
                   where key.WorkspaceId == snapshot.WorkspaceId && key.EnvironmentId == snapshot.EnvironmentId
                       && key.Namespace == "appId" && key.ValidUntilUtc == null && item.Presence != InventoryPresence.Deleted
                       && (key.Type == "application" && item.Type == "application"
                           || key.Type == "servicePrincipal" && item.Type == "servicePrincipal")
                   select new { key.NormalizedValue, key.Type, key.ObjectId };
        var total = await rows.CountAsync(ct);
        var unresolved = await rows.CountAsync(row => row.AppId == null || !keys.Any(key => key.NormalizedValue == row.AppId), ct);
        var ambiguous = await rows.CountAsync(row => row.AppId != null
            && (keys.Where(key => key.NormalizedValue == row.AppId && key.Type == "application").Select(key => key.ObjectId).Distinct().Count() > 1
                || keys.Where(key => key.NormalizedValue == row.AppId && key.Type == "servicePrincipal").Select(key => key.ObjectId).Distinct().Count() > 1), ct);
        return new(total - unresolved - ambiguous, unresolved, ambiguous);
    }

    private static async Task<IReadOnlyList<ApplicationUsagePreviewRow>> MatchAsync(ClarityDbContext db,
        ApplicationUsageSnapshot snapshot, IReadOnlyList<ApplicationUsageRow> rows, CancellationToken ct)
    {
        var appIds = rows.Where(x => x.AppId is not null).Select(x => x.AppId!).Distinct().ToArray();
        var keys = await (from key in db.AlternateKeyPeriods.AsNoTracking()
                          join item in db.InventoryObjects.AsNoTracking() on new { key.WorkspaceId, Id = key.ObjectId }
                              equals new { item.WorkspaceId, item.Id }
                          where key.WorkspaceId == snapshot.WorkspaceId && key.EnvironmentId == snapshot.EnvironmentId
                              && key.Namespace == "appId" && key.ValidUntilUtc == null && item.Presence != InventoryPresence.Deleted
                              && (key.Type == "application" && item.Type == "application"
                                  || key.Type == "servicePrincipal" && item.Type == "servicePrincipal")
                              && appIds.Contains(key.NormalizedValue)
                          select new { key.NormalizedValue, key.Type, key.ObjectId }).Distinct().ToListAsync(ct);
        return rows.Select(row =>
        {
            var matches = keys.Where(x => x.NormalizedValue == row.AppId).ToArray();
            var registrations = matches.Where(x => x.Type == "application").Select(x => x.ObjectId).Distinct().ToArray();
            var principals = matches.Where(x => x.Type == "servicePrincipal").Select(x => x.ObjectId).Distinct().ToArray();
            var state = registrations.Length > 1 || principals.Length > 1 ? ApplicationUsageMatch.Ambiguous
                : matches.Length == 0 ? ApplicationUsageMatch.Unresolved : ApplicationUsageMatch.Matched;
            return new ApplicationUsagePreviewRow(row, state, state == ApplicationUsageMatch.Matched && registrations.Length == 1 ? registrations[0] : null,
                state == ApplicationUsageMatch.Matched && principals.Length == 1 ? principals[0] : null);
        }).ToArray();
    }

    private async Task<(ApplicationUsageSample[], bool)> SamplesAsync(ClarityDbContext db, ApplicationUsageSnapshot snapshot,
        ApplicationUsageContext context, string? appId, CancellationToken ct)
    {
        await using var source = await store.OpenAsync(snapshot.WorkspaceId, snapshot.BlobName, ct);
        await using var bounded = new LimitedReadStream(source, ApplicationUsageReport.Limits.Bytes);
        using var buffer = new MemoryStream();
        await bounded.CopyToAsync(buffer, ct);
        var bytes = buffer.GetBuffer().AsSpan(0, checked((int)buffer.Length));
        if (!string.Equals(Convert.ToHexStringLower(SHA256.HashData(bytes)), snapshot.ContentHash, StringComparison.Ordinal))
        {
            throw new ConflictException();
        }
        var converted = ApplicationUsageReport.Convert(bytes, context);
        var sampled = converted.Rows.Where(row => appId is null || string.Equals(row.AppId, appId, StringComparison.OrdinalIgnoreCase))
            .SelectMany(row => row.Users.Select(user => (row.Line, User: user))).Take(51).ToArray();
        var visible = sampled.Take(50).ToArray();
        var userIds = visible.Where(x => x.User.UserId is not null).Select(x => x.User.UserId!).Distinct().ToArray();
        var upns = visible.Where(x => x.User.UserId is null && x.User.UserPrincipalName is not null)
            .Select(x => x.User.UserPrincipalName!.ToUpperInvariant()).Distinct().ToArray();
        var byId = await (from key in db.ExternalKeys.AsNoTracking()
                          join item in db.InventoryObjects.AsNoTracking() on new { key.WorkspaceId, Id = key.ObjectId }
                              equals new { item.WorkspaceId, item.Id }
                          where key.WorkspaceId == snapshot.WorkspaceId && key.EnvironmentId == snapshot.EnvironmentId
                              && key.Namespace == "microsoft.graph" && key.Type == "user" && item.Type == "user"
                              && item.Presence != InventoryPresence.Deleted && userIds.Contains(key.ExternalId)
                          select new { Key = key.ExternalId, key.ObjectId }).Distinct().ToListAsync(ct);
        var byUpn = await (from key in db.AlternateKeyPeriods.AsNoTracking()
                           join item in db.InventoryObjects.AsNoTracking() on new { key.WorkspaceId, Id = key.ObjectId }
                               equals new { item.WorkspaceId, item.Id }
                           where key.WorkspaceId == snapshot.WorkspaceId && key.EnvironmentId == snapshot.EnvironmentId
                               && key.Namespace == "upn" && key.Type == "user" && item.Type == "user" && key.ValidUntilUtc == null
                               && item.Presence != InventoryPresence.Deleted && upns.Contains(key.NormalizedValue)
                           select new { Key = key.NormalizedValue, key.ObjectId }).Distinct().ToListAsync(ct);
        var result = visible.Select(entry =>
        {
            var matches = entry.User.UserId is { } id
                ? byId.Where(x => string.Equals(x.Key, id, StringComparison.OrdinalIgnoreCase)).Select(x => x.ObjectId).Distinct().ToArray()
                : byUpn.Where(x => string.Equals(x.Key, entry.User.UserPrincipalName, StringComparison.OrdinalIgnoreCase))
                    .Select(x => x.ObjectId).Distinct().ToArray();
            var state = matches.Length switch { 0 => ApplicationUsageMatch.Unresolved, 1 => ApplicationUsageMatch.Matched, _ => ApplicationUsageMatch.Ambiguous };
            return (entry.Line, entry.User, State: state, ObjectId: matches.Length == 1 ? (Guid?)matches[0] : null);
        }).ToArray();
        var objectIds = result.Where(x => x.ObjectId.HasValue).Select(x => x.ObjectId!.Value).Distinct().ToArray();
        var decisions = await db.ScopeDecisions.AsNoTracking().Where(d => d.WorkspaceId == snapshot.WorkspaceId
            && d.ProjectId == snapshot.ProjectId && d.EnvironmentId == snapshot.EnvironmentId && objectIds.Contains(d.ObjectId))
            .Select(d => new { d.ObjectId, d.Value, d.Wave }).ToDictionaryAsync(d => d.ObjectId, ct);
        return (result.Select(entry =>
        {
            var decision = entry.ObjectId is { } objectId && decisions.TryGetValue(objectId, out var found) ? found : null;
            return new ApplicationUsageSample(entry.Line, entry.User, entry.State, entry.ObjectId, decision?.Value, decision?.Wave);
        }).ToArray(), sampled.Length > visible.Length);
    }

    private void Audit(ClarityDbContext db, Guid workspaceId, Guid resourceId, string action, string correlation) =>
        db.AuditEvents.Add(new AuditEvent
        {
            WorkspaceId = workspaceId,
            ResourceId = resourceId,
            Action = action,
            ActorTenantId = scope.Identity.TenantId,
            ActorObjectId = scope.Identity.ObjectId,
            CorrelationId = correlation
        });

    private static string Correlation() => System.Diagnostics.Activity.Current?.TraceId.ToString() ?? Guid.NewGuid().ToString("N");
}
