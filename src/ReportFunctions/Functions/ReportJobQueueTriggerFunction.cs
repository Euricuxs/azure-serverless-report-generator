using System.Diagnostics;
using System.Text.Json;
using Microsoft.Azure.Functions.Worker;
using Microsoft.Extensions.Logging;
using ReportFunctions.Logging;
using ReportFunctions.Models;
using ReportFunctions.Services;

namespace ReportFunctions.Functions;

public sealed class ReportJobQueueTriggerFunction
{
    public static readonly TimeSpan QueueRetryDelay = TimeSpan.FromSeconds(60);
    public static readonly TimeSpan ProcessingLeaseDuration = TimeSpan.FromSeconds(45);

    private readonly IReportCsvGenerator reportCsvGenerator;
    private readonly IReportStorage reportStorage;
    private readonly IReportStatusRepository reportStatusRepository;
    private readonly ILogger<ReportJobQueueTriggerFunction> logger;

    public ReportJobQueueTriggerFunction(
        IReportCsvGenerator reportCsvGenerator,
        IReportStorage reportStorage,
        IReportStatusRepository reportStatusRepository,
        ILogger<ReportJobQueueTriggerFunction> logger)
    {
        ArgumentNullException.ThrowIfNull(reportCsvGenerator);
        ArgumentNullException.ThrowIfNull(reportStorage);
        ArgumentNullException.ThrowIfNull(reportStatusRepository);
        ArgumentNullException.ThrowIfNull(logger);
        this.reportCsvGenerator = reportCsvGenerator;
        this.reportStorage = reportStorage;
        this.reportStatusRepository = reportStatusRepository;
        this.logger = logger;
    }

    [Function("ProcessReportJob")]
    public async Task Run(
        [QueueTrigger(AzureQueueReportJobQueue.QueueName, Connection = "AzureWebJobsStorage")] string queueMessage,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        ReportJob reportJob;

        try
        {
            reportJob = ReportJobValidator.Normalize(ReportJobJsonSerializer.Deserialize(queueMessage));
        }
        catch (JsonException exception)
        {
            var metadata = ReportLog.DescribeException(exception);
            logger.LogWarning(
                "Report job queue message could not be deserialized. Exception type {ExceptionType}.",
                metadata.ExceptionType);
            throw new InvalidDataException("The report job queue message is not valid JSON.", exception);
        }

        var validationErrors = ReportJobValidator.Validate(reportJob);
        if (validationErrors.Count > 0)
        {
            logger.LogWarning(
                "Report job {ReportJobId} failed validation: {ValidationErrors}",
                reportJob.Id,
                string.Join("; ", validationErrors));
            throw new InvalidDataException($"The report job message is invalid: {string.Join("; ", validationErrors)}");
        }

        using var reportScope = ReportLog.BeginReportScope(logger, reportJob.Id, reportJob.ReportType);
        var leaseId = Guid.NewGuid().ToString("N");
        ReportStatusClaimResult claim;

        try
        {
            claim = await reportStatusRepository.TryClaimProcessingAsync(
                reportJob.Id,
                leaseId,
                DateTimeOffset.UtcNow,
                ProcessingLeaseDuration,
                cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception exception)
        {
            var metadata = ReportLog.DescribeException(exception);
            logger.LogError(
                ReportLog.Events.ReportStatusClaimFailed,
                "Report status claim failed for {ReportJobId}. Storage operation {StorageOperation}, failure category {FailureCategory}, exception type {ExceptionType}, status code {StatusCode}, error code {ErrorCode}, retryable {Retryable}.",
                reportJob.Id,
                "TableStatus",
                "StatusClaim",
                metadata.ExceptionType,
                metadata.StatusCode,
                metadata.ErrorCode,
                true);
            throw;
        }

        switch (claim.Outcome)
        {
            case ReportStatusClaimOutcome.AlreadyCompleted:
            case ReportStatusClaimOutcome.AlreadyFailed:
                logger.LogDebug(
                    ReportLog.Events.ReportProcessingSkipped,
                    "Report job {ReportJobId} is already terminal with claim outcome {ClaimOutcome}; skipping processing.",
                    reportJob.Id,
                    claim.Outcome);
                return;
            case ReportStatusClaimOutcome.SubmissionFailed:
                logger.LogDebug(
                    ReportLog.Events.ReportProcessingSkipped,
                    "Report job {ReportJobId} has terminal SubmissionFailed status; skipping processing.",
                    reportJob.Id);
                return;
            case ReportStatusClaimOutcome.ActiveLease:
                logger.LogWarning(
                    ReportLog.Events.ReportProcessingLeaseRejected,
                    "Report job {ReportJobId} is already owned by an active processing lease; allowing the queue retry to remain retryable. Failure category {FailureCategory}, claim outcome {ClaimOutcome}, retryable {Retryable}.",
                    reportJob.Id,
                    "ActiveLease",
                    claim.Outcome,
                    true);
                throw new InvalidOperationException("The report job is currently being processed by another worker.");
            case ReportStatusClaimOutcome.Missing:
                throw new InvalidDataException($"No report status record exists for report job {reportJob.Id}.");
            case ReportStatusClaimOutcome.ConcurrencyConflict:
                logger.LogWarning(
                    ReportLog.Events.ReportProcessingLeaseRejected,
                    "Report job {ReportJobId} processing claim conflicted with another worker. Failure category {FailureCategory}, claim outcome {ClaimOutcome}, retryable {Retryable}.",
                    reportJob.Id,
                    "ConcurrencyConflict",
                    claim.Outcome,
                    true);
                throw new InvalidOperationException("The report job processing claim conflicted with another worker.");
            case ReportStatusClaimOutcome.Claimed:
                ReportLog.ProcessingStarted(logger, reportJob.Id, ReportStatus.Processing.ToString(), claim.Outcome.ToString(), claim.Record?.AttemptCount);
                break;
            case ReportStatusClaimOutcome.LeaseReclaimed:
                logger.LogWarning(
                    ReportLog.Events.ReportProcessingLeaseReclaimed,
                    "Reclaimed an expired processing lease for {ReportJobId}. Report status {ReportStatus}, claim outcome {ClaimOutcome}, attempt count {AttemptCount}.",
                    reportJob.Id,
                    ReportStatus.Processing,
                    claim.Outcome,
                    claim.Record?.AttemptCount);
                break;
            default:
                throw new InvalidOperationException("The report job processing claim returned an unknown result.");
        }

        var processingStopwatch = Stopwatch.StartNew();
        cancellationToken.ThrowIfCancellationRequested();
        GeneratedReport generatedReport;
        try
        {
            generatedReport = await reportCsvGenerator.GenerateAsync(reportJob, cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            logger.LogInformation("Report job {ReportJobId} was cancelled during CSV generation.", reportJob.Id);
            throw;
        }
        catch (Exception exception)
        {
            var metadata = ReportLog.DescribeException(exception);
            logger.LogError(
                ReportLog.Events.ReportGenerationFailed,
                "Report generation failed for {ReportJobId}. Failure category {FailureCategory}, retryable {Retryable}, processing duration {ProcessingDurationMs} ms, exception type {ExceptionType}, status code {StatusCode}, error code {ErrorCode}.",
                reportJob.Id,
                "Generation",
                true,
                processingStopwatch.ElapsedMilliseconds,
                metadata.ExceptionType,
                metadata.StatusCode,
                metadata.ErrorCode);
            throw;
        }

        logger.LogDebug(
            ReportLog.Events.ReportGenerationSucceeded,
            "Generated report {ReportJobId} for report type {ReportType}: file {FileName}, content type {ContentType}, content length {ContentLength} bytes.",
            reportJob.Id,
            ReportLog.SafeValue(reportJob.ReportType, 100),
            generatedReport.FileName,
            generatedReport.ContentType,
            generatedReport.Content.LongLength);

        cancellationToken.ThrowIfCancellationRequested();
        ReportStorageReference storageReference;
        try
        {
            storageReference = await reportStorage.StoreAsync(reportJob, generatedReport, cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            logger.LogInformation("Report job {ReportJobId} was cancelled during Blob storage.", reportJob.Id);
            throw;
        }
        catch (Exception exception)
        {
            var metadata = ReportLog.DescribeException(exception);
            logger.LogError(
                ReportLog.Events.BlobUploadFailed,
                "Blob upload failed for {ReportJobId}. Storage operation {StorageOperation}, failure category {FailureCategory}, retryable {Retryable}, processing duration {ProcessingDurationMs} ms, exception type {ExceptionType}, status code {StatusCode}, error code {ErrorCode}.",
                reportJob.Id,
                "BlobUpload",
                "BlobUpload",
                true,
                processingStopwatch.ElapsedMilliseconds,
                metadata.ExceptionType,
                metadata.StatusCode,
                metadata.ErrorCode);
            throw;
        }

        logger.LogInformation(
            ReportLog.Events.BlobUploadSucceeded,
            "Stored report {ReportJobId} for report type {ReportType}: storage operation {StorageOperation}, container {ContainerName}, blob {BlobName}, content type {ContentType}, content length {ContentLength} bytes.",
            reportJob.Id,
            ReportLog.SafeValue(reportJob.ReportType, 100),
            "BlobUpload",
            storageReference.ContainerName,
            storageReference.BlobName,
            storageReference.ContentType,
            storageReference.ContentLength);

        cancellationToken.ThrowIfCancellationRequested();
        try
        {
            await reportStatusRepository.MarkCompletedAsync(reportJob.Id, leaseId, storageReference, DateTimeOffset.UtcNow, cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            logger.LogInformation("Report job {ReportJobId} was cancelled during completion persistence.", reportJob.Id);
            throw;
        }
        catch (Exception exception)
        {
            var metadata = ReportLog.DescribeException(exception);
            logger.LogError(
                ReportLog.Events.ReportStatusCompletionFailed,
                "Report status completion failed for {ReportJobId} after Blob storage succeeded. Storage operation {StorageOperation}, failure category {FailureCategory}, retryable {Retryable}, processing duration {ProcessingDurationMs} ms, exception type {ExceptionType}, status code {StatusCode}, error code {ErrorCode}.",
                reportJob.Id,
                "TableStatus",
                "StatusCompletion",
                true,
                processingStopwatch.ElapsedMilliseconds,
                metadata.ExceptionType,
                metadata.StatusCode,
                metadata.ErrorCode);
            throw;
        }

        ReportLog.ProcessingCompleted(
            logger,
            reportJob.Id,
            ReportStatus.Completed.ToString(),
            claim.Record?.AttemptCount,
            processingStopwatch.ElapsedMilliseconds);
    }
}
