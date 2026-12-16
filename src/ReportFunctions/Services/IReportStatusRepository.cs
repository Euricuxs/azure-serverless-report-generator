using ReportFunctions.Models;

namespace ReportFunctions.Services;

public interface IReportStatusRepository
{
    Task CreatePendingAsync(ReportStatusRecord record, CancellationToken cancellationToken = default);

    Task<ReportStatusRecord?> GetAsync(Guid reportId, CancellationToken cancellationToken = default);

    Task<ReportStatusRecord?> GetOwnedAsync(
        Guid reportId,
        string ownerId,
        CancellationToken cancellationToken = default);

    Task<ReportStatusClaimResult> TryClaimProcessingAsync(
        Guid reportId,
        string leaseId,
        DateTimeOffset now,
        TimeSpan leaseDuration,
        CancellationToken cancellationToken = default);

    Task MarkSubmissionFailedAsync(
        Guid reportId,
        string failureCode,
        CancellationToken cancellationToken = default);

    Task MarkCompletedAsync(
        Guid reportId,
        string leaseId,
        ReportStorageReference storageReference,
        DateTimeOffset completedAt,
        CancellationToken cancellationToken = default);

    Task<ReportPoisonTransitionResult> TryMarkPoisonFailedAsync(
        Guid reportId,
        string failureCode,
        string? failureMessage,
        DateTimeOffset now,
        CancellationToken cancellationToken = default);

    Task MarkFailedAsync(
        Guid reportId,
        string failureCode,
        string? failureMessage = null,
        CancellationToken cancellationToken = default);
}
