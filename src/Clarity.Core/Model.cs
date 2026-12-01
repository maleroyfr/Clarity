namespace Clarity.Core;

public enum WorkspaceStatus { Active, Archived, Deleted }
public enum WorkspaceRole { WorkspaceManager, Consultant, Reader }
public enum ProjectScenario { TenantToTenant, CarveOut, CarveIn, AuditOnly }
public enum ProjectStatus { Active, Archived, Deleting }
public enum EnvironmentRole { Source, Target }
public enum EnvironmentKind { M365Tenant, AdForest, AzureScope, Other }
public enum TargetState { Planned, Existing }

public readonly record struct UserIdentity(Guid TenantId, Guid ObjectId);

public interface IWorkspaceContext
{
    UserIdentity Identity { get; }
    IReadOnlyList<Guid> WorkspaceIds { get; }
    bool IsPlatformAdmin { get; }
}

public sealed record WorkspaceScope(
    UserIdentity Identity, IReadOnlyList<Guid> WorkspaceIds, bool IsPlatformAdmin = false) : IWorkspaceContext;

public abstract class WorkspaceEntity
{
    public Guid Id { get; init; } = Guid.NewGuid();
    public Guid WorkspaceId { get; init; }
}

public sealed class ClientWorkspace
{
    public Guid Id { get; init; } = Guid.NewGuid();
    public required string Name { get; set; }
    public WorkspaceStatus Status { get; private set; }
    public DateTimeOffset? DeletedAtUtc { get; private set; }

    public void Archive()
    {
        if (Status == WorkspaceStatus.Deleted) { throw new InvalidOperationException("A deleted client cannot be archived."); }
        Status = WorkspaceStatus.Archived;
    }

    /// <summary>
    /// Turns an archived client into a hidden tombstone that only keeps its identifier, so its audit events stay valid until retention removes
    /// them; the client name is identifying and is cleared.
    /// </summary>
    public void MarkDeleted(DateTimeOffset now)
    {
        if (Status != WorkspaceStatus.Archived) { throw new InvalidOperationException("Only an archived client can be deleted."); }
        Status = WorkspaceStatus.Deleted;
        Name = string.Empty;
        DeletedAtUtc = now;
    }
}

public sealed class WorkspaceMember : WorkspaceEntity
{
    public Guid TenantId { get; init; }
    public Guid ObjectId { get; init; }
    public WorkspaceRole Role { get; set; }
}

public sealed class PlatformAdmin
{
    public Guid TenantId { get; init; }
    public Guid ObjectId { get; init; }
}

public sealed class Project : WorkspaceEntity
{
    public required string Name { get; set; }
    public ProjectScenario Scenario { get; init; }
    public string Description { get; set; } = "";
    public ProjectStatus Status { get; private set; }
    public DateTimeOffset? ArchivedAtUtc { get; private set; }
    public string ScopingParameters { get; set; } = "{}";

    /// <summary>Archives an active project once; archiving again, or archiving a project being deleted, changes nothing.</summary>
    public void Archive(DateTimeOffset? atUtc = null)
    {
        if (Status != ProjectStatus.Active) { return; }
        Status = ProjectStatus.Archived;
        ArchivedAtUtc = atUtc ?? DateTimeOffset.UtcNow;
    }

    /// <summary>Starts the controlled deletion of an archived project; there is no way back to an archived or active state.</summary>
    public void BeginDeletion()
    {
        if (Status == ProjectStatus.Active) { throw new InvalidOperationException("Only an archived project can be deleted."); }
        Status = ProjectStatus.Deleting;
    }
}

public static class ProjectLifecycle
{
    /// <summary>
    /// Whether the project's lifecycle state permits an operation once the role allows it: an archived project stays readable, only its
    /// deletion is possible while it is being deleted, and every change needs an active project in an active workspace.
    /// </summary>
    public static bool Permits(ProjectStatus status, bool workspaceActive, WorkspaceOperation operation) => operation switch
    {
        WorkspaceOperation.DeleteProject => status is ProjectStatus.Archived or ProjectStatus.Deleting,
        WorkspaceOperation.Read => status != ProjectStatus.Deleting,
        _ => status == ProjectStatus.Active && workspaceActive
    };
}

public sealed class ProjectEnvironment : WorkspaceEntity
{
    public Guid ProjectId { get; init; }
    public EnvironmentRole Role { get; init; }
    public EnvironmentKind Kind { get; init; }
    public required string ExternalId { get; init; }
    public string DeclaredScope { get; init; } = "";
    public TargetState TargetState { get; init; } = TargetState.Existing;
    public string Hypotheses { get; init; } = "";
}

public sealed class AuditEvent : WorkspaceEntity
{
    public Guid ActorTenantId { get; init; }
    public Guid ActorObjectId { get; init; }
    public DateTimeOffset OccurredAtUtc { get; init; } = DateTimeOffset.UtcNow;
    public required string Action { get; init; }
    public Guid? ResourceId { get; init; }
    public required string CorrelationId { get; init; }
}

public static class ModelRules
{
    public static void Validate(object entity)
    {
        if (entity is WorkspaceEntity owned && owned.WorkspaceId == Guid.Empty)
        {
            throw new ArgumentException("A client workspace is required.");
        }

        switch (entity)
        {
            case Connection connection:
                Name(connection.Name);
                if (connection.TenantId == Guid.Empty || string.IsNullOrWhiteSpace(connection.ConfigurationReference))
                {
                    throw new ArgumentException("A tenant and server configuration reference are required.");
                }
                break;
            case CollectionRequest request:
                DiscoveryScope.Validate(request.ScopeJson, request.ScopeHash);
                break;
            case CollectionRun run:
                DiscoveryScope.Validate(run.ScopeJson, run.ScopeHash);
                if (run.ExternalRunId == Guid.Empty || run.CompletedAtUtc < run.StartedAtUtc)
                {
                    throw new ArgumentException("Invalid run identity or dates.");
                }
                break;
            case SectionRun section:
                DiscoveryScope.Validate(section.ScopeJson, section.ScopeHash);
                break;
            case RawArtifact artifact:
                if (artifact.CompressedBytes < 0 || artifact.UncompressedBytes < 0
                    || artifact.ContentHash.Length != 64 || !artifact.ContentHash.All(Uri.IsHexDigit)
                    || !artifact.BlobName.StartsWith(artifact.WorkspaceId.ToString("N") + "/", StringComparison.Ordinal))
                {
                    throw new ArgumentException("Invalid private artifact metadata.");
                }
                break;
            case ApplicationUsageSnapshot snapshot:
                if (snapshot.ContentBytes < 0 || snapshot.ContentHash.Length != 64 || !snapshot.ContentHash.All(Uri.IsHexDigit)
                    || snapshot.InterpretationHash.Length != 64 || !snapshot.InterpretationHash.All(Uri.IsHexDigit)
                    || !snapshot.BlobName.StartsWith(snapshot.WorkspaceId.ToString("N") + "/", StringComparison.Ordinal))
                {
                    throw new ArgumentException("Invalid private usage artifact metadata.");
                }
                break;
            case ClientWorkspace workspace:
                // A deleted client keeps only a nameless tombstone for audit retention.
                if (workspace.Status != WorkspaceStatus.Deleted || workspace.Name.Length != 0) { Name(workspace.Name); }
                break;
            case Population population:
                Name(population.Name);
                if (!Enum.IsDefined(population.Kind) || population.Criterion.Length > 1000 || population.ObjectType is { Length: > 100 }
                    || population.Status is { Length: > 50 } || population.MemberCount is < 0 or > ScopeRules.MaxPopulation
                    || (population.Kind == PopulationKind.ImportedList) != population.Identifier.HasValue
                    || (population.Kind == PopulationKind.Group) != population.RootObjectId.HasValue
                    || population.Identifier is { } identifier && !Enum.IsDefined(identifier))
                {
                    throw new ArgumentException("Invalid population definition.");
                }
                break;
            case PopulationEntry entry:
                if (entry.Value.Length is < 1 or > 500 || !Enum.IsDefined(entry.Resolution) || entry.Line < 1
                    || (entry.Resolution is ImportResolution.Matched or ImportResolution.Chosen) != entry.ObjectId.HasValue)
                {
                    throw new ArgumentException("Invalid imported list entry.");
                }
                break;
            case ScopeDecision decision:
                if (!Enum.IsDefined(decision.Value) || decision.Wave is { Length: > 100 } || decision.Fingerprint.Length != 64)
                {
                    throw new ArgumentException("Invalid scope decision.");
                }
                break;
            case DependencyResource resource:
                if (!Enum.IsDefined(resource.Family) || !Enum.IsDefined(resource.Classification) || resource.Type.Length is < 1 or > 100
                    || resource.MigratingCount < 1 || resource.OtherWaveCount < 0 || resource.ArbitrateCount < 0 || resource.RemainingCount < 0
                    || resource.VolumeBytes < 0 || !resource.VolumeApplies && resource.VolumeBytes is not null)
                {
                    throw new ArgumentException("Invalid dependency resource.");
                }
                break;
            case DependencyLink link:
                if (!Enum.IsDefined(link.Kind) || link.Route.Length is < 1 or > 1000 || (link.Kind == DependencyLinkKind.Principal) != link.Side.HasValue)
                {
                    throw new ArgumentException("Invalid dependency link.");
                }
                break;
            case TargetMappingRule targetRule:
                TargetComparisonRules.Validate(targetRule);
                break;
            case TargetComparisonItem targetItem:
                TargetComparisonRules.Validate(targetItem);
                break;
            case TargetComparison targetComparison:
                if (!Enum.IsDefined(targetComparison.Data) || targetComparison.SourceEnvironmentId == targetComparison.TargetEnvironmentId)
                {
                    throw new ArgumentException("Invalid target comparison.");
                }
                break;
            case MappingDecision mapping:
                if (!Enum.IsDefined(mapping.Kind) || !Enum.IsDefined(mapping.Rule) || !Enum.IsDefined(mapping.State))
                {
                    throw new ArgumentException("Invalid mapping decision.");
                }
                break;
            case PlanItem planItem:
                PlanningRules.Validate(planItem);
                break;
            case PlanDependency planDependency:
                if (planDependency.ProjectId == Guid.Empty || planDependency.PredecessorId == planDependency.SuccessorId)
                {
                    throw new ArgumentException("Invalid timeline dependency.");
                }
                break;
            case ExportJob export:
                ExportRules.Validate(export);
                break;
            case ExportArtifact exportArtifact:
                ExportRules.Validate(exportArtifact);
                break;
            case Project project:
                Name(project.Name);
                if (!Enum.IsDefined(project.Scenario))
                {
                    throw new ArgumentException("Unknown project scenario.");
                }
                using (System.Text.Json.JsonDocument.Parse(project.ScopingParameters)) { }
                break;
            case WorkspaceMember member:
                if (member.TenantId == Guid.Empty || member.ObjectId == Guid.Empty || !Enum.IsDefined(member.Role))
                {
                    throw new ArgumentException("A stable Entra identity and valid role are required.");
                }
                break;
            case ProjectEnvironment environment:
                if (!Enum.IsDefined(environment.Role) || !Enum.IsDefined(environment.Kind)
                    || !Enum.IsDefined(environment.TargetState))
                {
                    throw new ArgumentException("Unknown environment classification.");
                }
                if (environment.Role == EnvironmentRole.Source && environment.TargetState == TargetState.Planned)
                {
                    throw new ArgumentException("Only a target can be planned.");
                }
                if (string.IsNullOrWhiteSpace(environment.ExternalId) && environment.TargetState == TargetState.Existing)
                {
                    throw new ArgumentException("An existing environment requires an external identifier.");
                }
                break;
        }
    }

    private static void Name(string name)
    {
        if (string.IsNullOrWhiteSpace(name) || name.Length > 200)
        {
            throw new ArgumentException("A name of 1 to 200 characters is required.");
        }
    }
}
