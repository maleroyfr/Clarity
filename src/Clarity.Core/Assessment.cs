namespace Clarity.Core;

public enum AssessmentKind { SsoDependency, TeamsChatScope, TeamsTelephonyScope, ApplicationPriority, ApplicationPreparation, ApplicationVerification }
public enum SsoDependencyValue { Unknown, Required, NotRequired }
public enum SsoProtocol { Unknown, Saml, OpenIdConnect, Password, Other, ClientCredentials, ManagedIdentity }
public enum QualificationScopeValue { Unknown, Included, Excluded }
public enum ApplicationPriorityValue { ToQualify, High, Normal, Low }
public enum ApplicationPreparationAction { Unselected, Retain, RecreateRegistration, InstantiateEnterpriseApplication, Replace, NotApplicable }
public enum ApplicationVerificationValue { NotVerified, RecreationReported, ConfigurationVerified, FunctionVerified }

public sealed class Assessment : WorkspaceEntity
{
    public Guid ProjectId { get; init; }
    public Guid EnvironmentId { get; init; }
    public Guid ObjectId { get; init; }
    public Guid? TargetEnvironmentId { get; init; }
    public AssessmentKind Kind { get; init; }
    public long Revision { get; init; }
    public SsoDependencyValue Value { get; init; }
    public SsoProtocol Protocol { get; init; }
    public QualificationScopeValue? ScopeValue { get; init; }
    public ApplicationPriorityValue? Priority { get; init; }
    public ApplicationPreparationAction? PreparationAction { get; init; }
    public ApplicationVerificationValue? VerificationValue { get; init; }
    public string? Prerequisites { get; init; }
    public string? ResponsibleOwner { get; init; }
    public required string Reason { get; init; }
    public string EvidenceReference { get; init; } = "";
    public Guid? EvidenceObservationId { get; init; }
    public required string MetadataFingerprint { get; init; }
    /// <summary>Critical facts behind <see cref="MetadataFingerprint"/>; null for assessments recorded before bases were kept.</summary>
    public string? BasisJson { get; init; }
    public Guid AuthorTenantId { get; init; }
    public Guid AuthorObjectId { get; init; }
    public DateTimeOffset RecordedAtUtc { get; init; } = DateTimeOffset.UtcNow;
}
