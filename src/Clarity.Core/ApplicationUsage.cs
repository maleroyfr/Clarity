using Clarity.Contracts;

namespace Clarity.Core;

/// <summary>A consultant-declared observation window, separate from Discovery inventory and SSO decisions.</summary>
public sealed class ApplicationUsageSnapshot : WorkspaceEntity
{
    public Guid ProjectId { get; init; }
    public Guid EnvironmentId { get; init; }
    public required string ContextJson { get; init; }
    public required string DiagnosticsJson { get; init; }
    public required string InterpretationHash { get; init; }
    public required string ContentHash { get; init; }
    public required string BlobName { get; init; }
    public long ContentBytes { get; init; }
    public DateTimeOffset CreatedAtUtc { get; init; } = DateTimeOffset.UtcNow;
    public DateTimeOffset? ConfirmedAtUtc { get; set; }
    public DateTimeOffset? PurgedAtUtc { get; set; }
    public Guid ActorTenantId { get; init; }
    public Guid ActorObjectId { get; init; }
    public required string CorrelationId { get; init; }
}

/// <summary>One uncombined source row. User samples are never stored in this table.</summary>
public sealed class ApplicationUsageRow : WorkspaceEntity
{
    public Guid SnapshotId { get; init; }
    public int Line { get; init; }
    public string? AppId { get; init; }
    public string? AppDisplayName { get; init; }
    public long? MixedEvents { get; init; }
    public long? SuccessfulEvents { get; init; }
    public long? FailedEvents { get; init; }
    public long? UnknownOutcomeEvents { get; init; }
    public long? IdentifiableUsers { get; init; }
    public long? UnidentifiedEvents { get; init; }
    public DateTimeOffset? FirstSeenUtc { get; init; }
    public DateTimeOffset? LastSeenUtc { get; init; }
    public UsageSampleCoverage SampleCoverage { get; init; }
}
