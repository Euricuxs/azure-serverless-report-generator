using System.Collections.Generic;
using Azure;
using Microsoft.Extensions.Logging;

namespace ReportFunctions.Logging;

public static partial class ReportLog
{
    public static class Events
    {
        public static readonly EventId ReportSubmissionAccepted = new(2800, nameof(ReportSubmissionAccepted));
        public static readonly EventId ReportQueueSubmissionFailed = new(2801, nameof(ReportQueueSubmissionFailed));
        public static readonly EventId ReportProcessingStarted = new(2802, nameof(ReportProcessingStarted));
        public static readonly EventId ReportProcessingLeaseRejected = new(2803, nameof(ReportProcessingLeaseRejected));
        public static readonly EventId ReportGenerationFailed = new(2804, nameof(ReportGenerationFailed));
        public static readonly EventId BlobUploadSucceeded = new(2805, nameof(BlobUploadSucceeded));
        public static readonly EventId BlobUploadFailed = new(2806, nameof(BlobUploadFailed));
        public static readonly EventId ReportStatusCompletionFailed = new(2807, nameof(ReportStatusCompletionFailed));
        public static readonly EventId ReportProcessingCompleted = new(2808, nameof(ReportProcessingCompleted));
        public static readonly EventId ReportPoisonMarkedFailed = new(2809, nameof(ReportPoisonMarkedFailed));
        public static readonly EventId ReportPoisonTransitionFailed = new(2810, nameof(ReportPoisonTransitionFailed));
        public static readonly EventId ReportStatusLookupFailed = new(2811, nameof(ReportStatusLookupFailed));
        public static readonly EventId ReportDownloadAccepted = new(2812, nameof(ReportDownloadAccepted));
        public static readonly EventId ReportDownloadBlobMissing = new(2813, nameof(ReportDownloadBlobMissing));
        public static readonly EventId ReportDownloadStorageFailed = new(2814, nameof(ReportDownloadStorageFailed));
        public static readonly EventId ReportProcessingSkipped = new(2815, nameof(ReportProcessingSkipped));
        public static readonly EventId ReportProcessingLeaseReclaimed = new(2816, nameof(ReportProcessingLeaseReclaimed));
        public static readonly EventId ReportGenerationSucceeded = new(2817, nameof(ReportGenerationSucceeded));
        public static readonly EventId ReportStatusRetrieved = new(2818, nameof(ReportStatusRetrieved));
        public static readonly EventId ReportPoisonPreserved = new(2819, nameof(ReportPoisonPreserved));
        public static readonly EventId AuthenticationValidationFailed = new(2820, nameof(AuthenticationValidationFailed));
        public static readonly EventId ReportStatusClaimFailed = new(2821, nameof(ReportStatusClaimFailed));
        public static readonly EventId ReportSubmissionStatusPersistenceFailed = new(2822, nameof(ReportSubmissionStatusPersistenceFailed));
        public static readonly EventId ReconciliationStarted = new(2830, nameof(ReconciliationStarted));
        public static readonly EventId ReconciliationCompleted = new(2831, nameof(ReconciliationCompleted));
        public static readonly EventId ReconciliationFindingDetected = new(2832, nameof(ReconciliationFindingDetected));
        public static readonly EventId ReconciliationInspectionFailed = new(2833, nameof(ReconciliationInspectionFailed));
        public static readonly EventId ReconciliationCancelled = new(2834, nameof(ReconciliationCancelled));
    }

    public static IDisposable? BeginReportScope(
        ILogger logger,
        Guid reportJobId,
        string? reportType = null)
    {
        ArgumentNullException.ThrowIfNull(logger);
        var values = new Dictionary<string, object?>
        {
            ["ReportJobId"] = reportJobId
        };

        if (!string.IsNullOrWhiteSpace(reportType))
        {
            values["ReportType"] = SafeValue(reportType, 100);
        }

        return logger.BeginScope(values);
    }

    public static string? SafeValue(string? value, int maximumLength = 200)
    {
        if (value is null)
        {
            return null;
        }

        var sanitized = new string(value
            .Take(maximumLength)
            .Select(character => char.IsControl(character) ? '?' : character)
            .ToArray());

        return sanitized;
    }

    public static ExceptionMetadata DescribeException(Exception exception)
    {
        ArgumentNullException.ThrowIfNull(exception);

        for (var current = exception; current is not null; current = current.InnerException)
        {
            if (current is RequestFailedException requestFailed)
            {
                return new ExceptionMetadata(
                    exception.GetType().Name,
                    requestFailed.Status == 0 ? null : requestFailed.Status,
                    SafeValue(requestFailed.ErrorCode, 100));
            }
        }

        return new ExceptionMetadata(exception.GetType().Name, null, null);
    }

    public sealed record ExceptionMetadata(
        string ExceptionType,
        int? StatusCode,
        string? ErrorCode);

    [LoggerMessage(
        EventId = 2800,
        Level = LogLevel.Information,
        Message = "Report submission accepted for {ReportJobId} with report type {ReportType} and status {ReportStatus}.")]
    public static partial void SubmissionAccepted(
        ILogger logger,
        Guid reportJobId,
        string reportType,
        string reportStatus);

    [LoggerMessage(
        EventId = 2802,
        Level = LogLevel.Information,
        Message = "Report processing started for {ReportJobId} with report status {ReportStatus}, claim outcome {ClaimOutcome}, and attempt count {AttemptCount}.")]
    public static partial void ProcessingStarted(
        ILogger logger,
        Guid reportJobId,
        string reportStatus,
        string claimOutcome,
        int? attemptCount);

    [LoggerMessage(
        EventId = 2808,
        Level = LogLevel.Information,
        Message = "Report processing completed for {ReportJobId} with status {ReportStatus}, attempt count {AttemptCount}, and duration {ProcessingDurationMs} ms.")]
    public static partial void ProcessingCompleted(
        ILogger logger,
        Guid reportJobId,
        string reportStatus,
        int? attemptCount,
        long processingDurationMs);
}
