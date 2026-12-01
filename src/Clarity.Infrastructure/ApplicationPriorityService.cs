using Clarity.Core;
using Microsoft.EntityFrameworkCore;

namespace Clarity.Infrastructure;

public sealed record ApplicationPriorityInput(Guid OperationId, long ExpectedRevision, string MetadataFingerprint,
    ApplicationPriorityValue Priority, string ResponsibleOwner, string Reason);

public sealed class ApplicationPriorityService(IDbContextFactory<ClarityDbContext> factory, IProjectAccess access, IWorkspaceContext scope)
{
    private readonly AssessmentService assessments = new(factory, access, scope, new(AssessmentKind.ApplicationPriority,
        DecisionReview.SsoTypes, [], "ApplicationPriority.Recorded"));

    public Task<QualificationState> ReadAsync(Guid projectId, Guid objectId, CancellationToken token = default) =>
        assessments.ReadAsync(projectId, objectId, token);

    public Task<PageResult<Assessment>> HistoryAsync(Guid projectId, Guid objectId, PageRequest page, CancellationToken token = default) =>
        assessments.HistoryAsync(projectId, objectId, page, token);

    public Task RecordAsync(Guid projectId, Guid objectId, ApplicationPriorityInput input, CancellationToken token = default) =>
        assessments.RecordAsync(projectId, objectId, new(input.OperationId, input.ExpectedRevision, input.MetadataFingerprint,
            SsoDependencyValue.Unknown, SsoProtocol.Unknown, input.Reason, "", null, Priority: input.Priority, ResponsibleOwner: input.ResponsibleOwner), token);
}
