using System.Text.Json;
using Clarity.Contracts;
using Clarity.Core;
using Clarity.Infrastructure;
using Microsoft.EntityFrameworkCore;

namespace Clarity.Web.Services;

public sealed record RunView(Guid Id, string ProducerId, string ProducerVersion, string ScopeJson, DateTimeOffset StartedAtUtc,
    DateTimeOffset CompletedAtUtc, CollectionRunState State, DateTimeOffset? ConfirmedAtUtc, string ContentHash, Guid ExternalRunId);
public sealed record RequestView(Guid Id, string ScopeJson, string ScriptVersion, CollectionRequestState State, DateTimeOffset CreatedAtUtc,
    string ProducerId = "clarity.ad");
public sealed record JobView(Guid Id, CollectionJobKind Kind, CollectionRunState State, int Attempt, int Progress,
    bool CancellationRequested, string? ErrorCode, string CorrelationId, DateTimeOffset CreatedAtUtc);
public sealed record CoverageView(Guid RunId, string CapabilityId, string ScopeJson, CoverageStatus? Coverage,
    long? ObjectCount, long? RelationshipCount, DateTimeOffset? LastValidAtUtc, Guid? LastValidRunId, Guid SectionRunId);
public enum CoverageUnitState { NotCollected, NotPublished, Complete, Partial, Failed, NotApplicable }
public sealed record CoverageUnitView(string FamilyId, string CapabilityId, CoverageUnitState State, CoverageView? Observation);
public sealed record CoverageUnitCount(string FamilyId, CoverageUnitState State, int Count);
public sealed record ConnectionView(Guid Id, string Name, Guid TenantId, DateTimeOffset? TestedAtUtc, IReadOnlyList<SectionAccess> Checks);
public sealed record PreviewView(RunView Run, IReadOnlyList<SectionResult> Sections, IReadOnlyList<ObjectRecord> Objects,
    IReadOnlyList<RelationshipRecord> Relationships, int NewObjects, int ExistingObjects, ReportDiagnostics? Report = null);

public sealed class DiscoveryQueries(IDbContextFactory<ClarityDbContext> factory, IProjectAccess access, DiscoveryCatalog catalog)
{
    public async Task<PageResult<RunView>> RunsAsync(Guid projectId, Guid environmentId, PageRequest page, CancellationToken ct = default)
    {
        page.Validate();
        var project = await access.RequireAsync(projectId, WorkspaceOperation.Read, ct);
        await using var db = await factory.CreateDbContextAsync(ct);
        var query = from run in db.CollectionRuns.AsNoTracking()
                    where run.WorkspaceId == project.WorkspaceId && run.ProjectId == projectId && run.EnvironmentId == environmentId
                        && run.ProducerId.Contains(page.Search)
                    join job in db.CollectionJobs on new { run.WorkspaceId, run.Id } equals new { job.WorkspaceId, job.Id } into jobs
                    from job in jobs.DefaultIfEmpty()
                    select new { Run = run, State = job == null ? run.State : job.State };
        var count = await query.CountAsync(ct);
        // Sort before projecting: SQL Server cannot translate an ORDER BY on members of a constructor-projected record.
        var ordered = page.Descending ? query.OrderByDescending(x => x.Run.StartedAtUtc).ThenBy(x => x.Run.Id)
            : query.OrderBy(x => x.Run.StartedAtUtc).ThenBy(x => x.Run.Id);
        return new(await ordered.Skip(page.Start).Take(page.Count).Select(x => new RunView(x.Run.Id, x.Run.ProducerId, x.Run.ProducerVersion,
            x.Run.ScopeJson, x.Run.StartedAtUtc, x.Run.CompletedAtUtc, x.State, x.Run.ConfirmedAtUtc, x.Run.ContentHash, x.Run.ExternalRunId))
            .ToListAsync(ct), count);
    }

    public async Task<PageResult<RequestView>> RequestsAsync(Guid projectId, Guid environmentId, PageRequest page, CancellationToken ct = default)
    {
        page.Validate();
        var project = await access.RequireAsync(projectId, WorkspaceOperation.Read, ct);
        await using var db = await factory.CreateDbContextAsync(ct);
        var query = db.CollectionRequests.AsNoTracking().Where(x => x.WorkspaceId == project.WorkspaceId
            && x.ProjectId == projectId && x.EnvironmentId == environmentId && x.ScopeJson.Contains(page.Search));
        var count = await query.CountAsync(ct);
        var ordered = page.Descending ? query.OrderByDescending(x => x.CreatedAtUtc).ThenBy(x => x.Id) : query.OrderBy(x => x.CreatedAtUtc).ThenBy(x => x.Id);
        return new(await ordered.Skip(page.Start).Take(page.Count)
            .Select(x => new RequestView(x.Id, x.ScopeJson, x.ScriptVersion, x.State, x.CreatedAtUtc, x.ProducerId)).ToListAsync(ct), count);
    }

    public async Task<PageResult<JobView>> JobsAsync(Guid projectId, PageRequest page, CancellationToken ct = default)
    {
        page.Validate();
        var project = await access.RequireAsync(projectId, WorkspaceOperation.Read, ct);
        await using var db = await factory.CreateDbContextAsync(ct);
        var query = db.CollectionJobs.AsNoTracking().Where(x => x.WorkspaceId == project.WorkspaceId && x.ProjectId == projectId
                && x.Kind != CollectionJobKind.Export);
        var count = await query.CountAsync(ct);
        var ordered = page.Descending ? query.OrderByDescending(x => x.CreatedAtUtc).ThenBy(x => x.Id) : query.OrderBy(x => x.CreatedAtUtc).ThenBy(x => x.Id);
        return new(await ordered.Skip(page.Start).Take(page.Count).Select(x => new JobView(x.Id, x.Kind, x.State, x.Attempt, x.Progress,
            x.CancellationRequested, x.ErrorCode, x.CorrelationId, x.CreatedAtUtc)).ToListAsync(ct), count);
    }

    public async Task<PageResult<CoverageView>> CoverageAsync(Guid projectId, Guid environmentId, PageRequest page, CancellationToken ct = default)
    {
        page.Validate();
        var project = await access.RequireAsync(projectId, WorkspaceOperation.Read, ct);
        await using var db = await factory.CreateDbContextAsync(ct);
        var sections = from section in db.SectionRuns.AsNoTracking()
                       join run in db.CollectionRuns on new { section.WorkspaceId, Id = section.RunId } equals new { run.WorkspaceId, run.Id }
                       where run.WorkspaceId == project.WorkspaceId && run.ProjectId == projectId && run.EnvironmentId == environmentId
                       select new { Section = section, Run = run };
        var units = sections.Select(x => new { x.Section.CapabilityId, x.Section.ScopeHash }).Distinct()
            .Where(x => x.CapabilityId.Contains(page.Search));
        var count = await units.CountAsync(ct);
        var ordered = page.Descending ? units.OrderByDescending(x => x.CapabilityId).ThenBy(x => x.ScopeHash)
            : units.OrderBy(x => x.CapabilityId).ThenBy(x => x.ScopeHash);
        var keys = await ordered.Skip(page.Start).Take(page.Count).ToListAsync(ct);
        var rows = new List<CoverageView>();
        foreach (var key in keys)
        {
            var unit = sections.Where(x => x.Section.CapabilityId == key.CapabilityId && x.Section.ScopeHash == key.ScopeHash);
            var latest = await unit.OrderByDescending(x => x.Run.StartedAtUtc).ThenByDescending(x => x.Run.UploadedAtUtc).FirstAsync(ct);
            var valid = await unit.Where(x => x.Section.PublishedAtUtc != null
                && (x.Section.Coverage == CoverageStatus.Complete || x.Section.Coverage == CoverageStatus.Partial))
                .OrderByDescending(x => x.Run.CompletedAtUtc).Select(x => new { x.Run.CompletedAtUtc, x.Run.Id }).FirstOrDefaultAsync(ct);
            var published = latest.Section.PublishedAtUtc is not null;
            rows.Add(new(latest.Run.Id, key.CapabilityId, latest.Section.ScopeJson, published ? latest.Section.Coverage : null,
                published ? latest.Section.ObjectCount : null, published ? latest.Section.RelationshipCount : null, valid?.CompletedAtUtc, valid?.Id, latest.Section.Id));
        }
        return new(rows, count);
    }

    public async Task<IReadOnlyList<string>> UncollectedAsync(Guid projectId, Guid environmentId, CancellationToken ct = default)
    {
        var project = await access.RequireAsync(projectId, WorkspaceOperation.Read, ct);
        await using var db = await factory.CreateDbContextAsync(ct);
        var environment = await db.Environments.AsNoTracking().SingleOrDefaultAsync(x => x.WorkspaceId == project.WorkspaceId
            && x.ProjectId == projectId && x.Id == environmentId, ct) ?? throw new AccessDeniedException();
        var collected = await (from section in db.SectionRuns
                               join run in db.CollectionRuns on new { section.WorkspaceId, Id = section.RunId } equals new { run.WorkspaceId, run.Id }
                               where run.ProjectId == projectId && run.WorkspaceId == project.WorkspaceId && run.EnvironmentId == environmentId
                               select section.CapabilityId).Distinct().ToListAsync(ct);
        return catalog.Families.Where(x => x.EnvironmentKind == environment.Kind.ToString())
            .SelectMany(x => x.Sections).Where(x => x.ProducerIds.Any(id => catalog.Producers[id].Readiness == "SyntheticValidated"))
            .Select(x => x.Id).Except(collected, StringComparer.Ordinal).ToArray();
    }

    public async Task<IReadOnlyList<CoverageUnitCount>> CoverageDistributionAsync(Guid projectId, Guid environmentId, CancellationToken ct = default)
    {
        var project = await access.RequireAsync(projectId, WorkspaceOperation.Read, ct);
        await using var db = await factory.CreateDbContextAsync(ct);
        var expected = await ExpectedCoverageAsync(db, project, environmentId, ct);
        var ids = expected.Keys.ToArray();
        var latest = LatestCoverage(db, project, environmentId).Where(x => ids.Contains(x.CapabilityId));
        var counts = await latest.GroupBy(x => new { x.CapabilityId, Published = x.PublishedAtUtc != null, x.Coverage })
            .Select(group => new { group.Key.CapabilityId, group.Key.Published, group.Key.Coverage, Count = group.Count() })
            .ToListAsync(ct);
        var collected = counts.Select(x => x.CapabilityId).ToHashSet(StringComparer.Ordinal);
        var units = counts.Select(x => new CoverageUnitCount(expected[x.CapabilityId],
                State(x.Published, x.Coverage), x.Count))
            .Concat(expected.Where(x => !collected.Contains(x.Key)).Select(x => new CoverageUnitCount(x.Value, CoverageUnitState.NotCollected, 1)));
        return units.GroupBy(x => new { x.FamilyId, x.State })
            .Select(group => new CoverageUnitCount(group.Key.FamilyId, group.Key.State, group.Sum(x => x.Count)))
            .OrderBy(x => x.FamilyId, StringComparer.Ordinal).ThenBy(x => x.State).ToArray();
    }

    public async Task<PageResult<CoverageUnitView>> CoverageUnitsAsync(Guid projectId, Guid environmentId,
        string? familyId, CoverageUnitState? state, PageRequest page, CancellationToken ct = default)
    {
        page.Validate();
        if (state.HasValue && !Enum.IsDefined(state.Value)) { throw new ArgumentException("Invalid coverage state."); }
        var project = await access.RequireAsync(projectId, WorkspaceOperation.Read, ct);
        await using var db = await factory.CreateDbContextAsync(ct);
        var expected = await ExpectedCoverageAsync(db, project, environmentId, ct);
        if (familyId is not null && !expected.Values.Contains(familyId, StringComparer.Ordinal))
        {
            throw new ArgumentException("Invalid coverage family.");
        }
        var ids = expected.Where(x => familyId is null || x.Value == familyId).Select(x => x.Key).ToArray();
        var all = LatestCoverage(db, project, environmentId).Where(x => ids.Contains(x.CapabilityId));
        var collected = await all.Select(x => x.CapabilityId).Distinct().ToListAsync(ct);
        var missing = state is null or CoverageUnitState.NotCollected
            ? ids.Except(collected, StringComparer.Ordinal).Where(id => id.Contains(page.Search, StringComparison.OrdinalIgnoreCase))
                .Order(StringComparer.Ordinal).ToArray()
            : [];
        var observed = all.Where(x => x.CapabilityId.Contains(page.Search));
        if (state == CoverageUnitState.NotCollected) { observed = observed.Where(_ => false); }
        else if (state == CoverageUnitState.NotPublished) { observed = observed.Where(x => x.PublishedAtUtc == null); }
        else if (state.HasValue)
        {
            var coverage = state.Value switch
            {
                CoverageUnitState.Complete => CoverageStatus.Complete,
                CoverageUnitState.Partial => CoverageStatus.Partial,
                CoverageUnitState.Failed => CoverageStatus.Failed,
                CoverageUnitState.NotApplicable => CoverageStatus.NotApplicable,
                _ => throw new ArgumentException("Invalid coverage state.")
            };
            observed = observed.Where(x => x.PublishedAtUtc != null && x.Coverage == coverage);
        }
        var total = missing.Length + await observed.CountAsync(ct);
        var missingPage = missing.Skip(page.Start).Take(page.Count)
            .Select(id => new CoverageUnitView(expected[id], id, CoverageUnitState.NotCollected, null)).ToList();
        var remaining = page.Count - missingPage.Count;
        if (remaining > 0)
        {
            var start = Math.Max(0, page.Start - missing.Length);
            var ordered = page.Descending ? observed.OrderByDescending(x => x.CapabilityId).ThenBy(x => x.ScopeHash)
                : observed.OrderBy(x => x.CapabilityId).ThenBy(x => x.ScopeHash);
            var rows = await ordered.Skip(start).Take(remaining).ToListAsync(ct);
            foreach (var row in rows)
            {
                var valid = await (from section in db.SectionRuns.AsNoTracking()
                                   join run in db.CollectionRuns.AsNoTracking() on new { section.WorkspaceId, Id = section.RunId } equals new { run.WorkspaceId, run.Id }
                                   where run.WorkspaceId == project.WorkspaceId && run.ProjectId == project.Id && run.EnvironmentId == environmentId
                                       && section.CapabilityId == row.CapabilityId && section.ScopeHash == row.ScopeHash
                                       && section.PublishedAtUtc != null && (section.Coverage == CoverageStatus.Complete || section.Coverage == CoverageStatus.Partial)
                                   orderby run.CompletedAtUtc descending
                                   select new { run.CompletedAtUtc, run.Id }).FirstOrDefaultAsync(ct);
                var published = row.PublishedAtUtc is not null;
                var view = new CoverageView(row.RunId, row.CapabilityId, row.ScopeJson, published ? row.Coverage : null,
                    published ? row.ObjectCount : null, published ? row.RelationshipCount : null, valid?.CompletedAtUtc, valid?.Id, row.SectionRunId);
                missingPage.Add(new(expected[row.CapabilityId], row.CapabilityId, State(published, row.Coverage), view));
            }
        }
        return new(missingPage, total);
    }

    private async Task<Dictionary<string, string>> ExpectedCoverageAsync(ClarityDbContext db, Project project, Guid environmentId, CancellationToken ct)
    {
        var environment = await db.Environments.AsNoTracking().SingleOrDefaultAsync(x => x.WorkspaceId == project.WorkspaceId
            && x.ProjectId == project.Id && x.Id == environmentId, ct) ?? throw new AccessDeniedException();
        return catalog.Families.Where(x => x.EnvironmentKind == environment.Kind.ToString())
            .SelectMany(family => family.Sections.Where(section => section.ProducerIds.Any(id => catalog.Producers[id].Readiness == "SyntheticValidated"))
                .Select(section => (section.Id, FamilyId: family.Id)))
            .ToDictionary(x => x.Id, x => x.FamilyId, StringComparer.Ordinal);
    }

    private sealed class LatestCoverageUnit
    {
        public required string CapabilityId { get; init; }
        public required string ScopeHash { get; init; }
        public required string ScopeJson { get; init; }
        public Guid RunId { get; init; }
        public Guid SectionRunId { get; init; }
        public DateTimeOffset? PublishedAtUtc { get; init; }
        public CoverageStatus Coverage { get; init; }
        public long? ObjectCount { get; init; }
        public long? RelationshipCount { get; init; }
    }

    private static IQueryable<LatestCoverageUnit> LatestCoverage(ClarityDbContext db, Project project, Guid environmentId)
    {
        var sections = from section in db.SectionRuns.AsNoTracking()
                       join run in db.CollectionRuns.AsNoTracking() on new { section.WorkspaceId, Id = section.RunId } equals new { run.WorkspaceId, run.Id }
                       where run.WorkspaceId == project.WorkspaceId && run.ProjectId == project.Id && run.EnvironmentId == environmentId
                       select new { section, run };
        return from candidate in sections
               where candidate.section.Id == sections.Where(x => x.section.CapabilityId == candidate.section.CapabilityId
                       && x.section.ScopeHash == candidate.section.ScopeHash)
                   .OrderByDescending(x => x.run.StartedAtUtc).ThenByDescending(x => x.run.UploadedAtUtc)
                   .ThenByDescending(x => x.run.Id).ThenByDescending(x => x.section.Id).Select(x => x.section.Id).First()
               select new LatestCoverageUnit
               {
                   CapabilityId = candidate.section.CapabilityId,
                   ScopeHash = candidate.section.ScopeHash,
                   ScopeJson = candidate.section.ScopeJson,
                   RunId = candidate.run.Id,
                   SectionRunId = candidate.section.Id,
                   PublishedAtUtc = candidate.section.PublishedAtUtc,
                   Coverage = candidate.section.Coverage,
                   ObjectCount = candidate.section.ObjectCount,
                   RelationshipCount = candidate.section.RelationshipCount
               };
    }

    private static CoverageUnitState State(bool published, CoverageStatus coverage) => !published
        ? CoverageUnitState.NotPublished : coverage switch
        {
            CoverageStatus.Complete => CoverageUnitState.Complete,
            CoverageStatus.Partial => CoverageUnitState.Partial,
            CoverageStatus.Failed => CoverageUnitState.Failed,
            CoverageStatus.NotApplicable => CoverageUnitState.NotApplicable,
            _ => throw new InvalidOperationException("Unknown coverage status.")
        };

    public async Task<ConnectionView?> ConnectionAsync(Guid projectId, Guid environmentId, CancellationToken ct = default,
        string producerId = GraphDiscoveryService.EntraProducerId)
    {
        var project = await access.RequireAsync(projectId, WorkspaceOperation.Read, ct);
        await using var db = await factory.CreateDbContextAsync(ct);
        var environment = await db.Environments.AsNoTracking().SingleOrDefaultAsync(x => x.WorkspaceId == project.WorkspaceId
            && x.ProjectId == projectId && x.Id == environmentId, ct) ?? throw new AccessDeniedException();
        if (environment.Kind != EnvironmentKind.M365Tenant || !Guid.TryParse(environment.ExternalId, out var tenant)) { return null; }
        var connection = await db.Connections.AsNoTracking().SingleOrDefaultAsync(x => x.WorkspaceId == project.WorkspaceId
            && x.TenantId == tenant && x.ProducerId == producerId, ct);
        return connection is null ? null : new(connection.Id, connection.Name, tenant, connection.TestedAtUtc,
            JsonSerializer.Deserialize<SectionAccess[]>(connection.AccessResultsJson, ContractJson.Options)!);
    }

    public static PreviewView Present(ImportPreview preview) => new(new(preview.Run.Id, preview.Run.ProducerId, preview.Run.ProducerVersion,
        preview.Run.ScopeJson, preview.Run.StartedAtUtc, preview.Run.CompletedAtUtc, preview.Run.State, preview.Run.ConfirmedAtUtc,
        preview.Run.ContentHash, preview.Run.ExternalRunId), preview.Sections, preview.Objects, preview.Relationships, preview.NewObjects, preview.ExistingObjects,
        preview.Report);
}
