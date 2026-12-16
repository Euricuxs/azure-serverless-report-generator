using System.Text.Json;
using Microsoft.Azure.Functions.Worker;
using Microsoft.Extensions.Logging;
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
            logger.LogWarning(exception, "Report job queue message could not be deserialized.");
            throw new InvalidDataException("The report job queue message is not valid JSON.", exception);
        }

        var validationErrors = ReportJobValidator.Validate(reportJob);
        if (validationErrors.Count > 0)
        {
            logger.LogWarning("Report job {ReportJobId} failed validation: {ValidationErrors}", reportJob.Id, string.Join("; ", validationErrors));
            throw new InvalidDataException($"The report job message is invalid: {string.Join("; ", validationErrors)}");
        }

        var leaseId = Guid.NewGuid().ToString("N");
        var claim = await reportStatusRepository.TryClaimProcessingAsync(
            reportJob.Id,
            leaseId,
            DateTimeOffset.UtcNow,
            ProcessingLeaseDuration,
            cancellationToken);

        switch (claim.Outcome)
        {
            case ReportStatusClaimOutcome.AlreadyCompleted:
            case ReportStatusClaimOutcome.AlreadyFailed:
                logger.LogInformation("Report job {ReportJobId} is already terminal with claim outcome {ClaimOutcome}; skipping processing.", reportJob.Id, claim.Outcome);
                return;
            case ReportStatusClaimOutcome.SubmissionFailed:
                logger.LogInformation("Report job {ReportJobId} has terminal SubmissionFailed status; skipping processing.", reportJob.Id);
                return;
            case ReportStatusClaimOutcome.ActiveLease:
                logger.LogWarning("Report job {ReportJobId} is already owned by an active processing lease; allowing the queue retry to remain retryable.", reportJob.Id);
                throw new InvalidOperationException("The report job is currently being processed by another worker.");
            case ReportStatusClaimOutcome.Missing:
                throw new InvalidDataException($"No report status record exists for report job {reportJob.Id}.");
            case ReportStatusClaimOutcome.ConcurrencyConflict:
                logger.LogWarning("Report job {ReportJobId} processing claim conflicted with another worker.", reportJob.Id);
                throw new InvalidOperationException("The report job processing claim conflicted with another worker.");
            case ReportStatusClaimOutcome.Claimed:
                logger.LogInformation("Claimed report job {ReportJobId} for processing.", reportJob.Id);
                break;
            case ReportStatusClaimOutcome.LeaseReclaimed:
                logger.LogWarning("Reclaimed expired processing lease for report job {ReportJobId}.", reportJob.Id);
                break;
            default:
                throw new InvalidOperationException("The report job processing claim returned an unknown result.");
        }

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
            logger.LogError(exception, "Report job {ReportJobId} failed during CSV generation.", reportJob.Id);
            throw;
        }
        logger.LogInformation("Generated report {ReportJobId} for report type {ReportType}: file {FileName}, content type {ContentType}, content length {ContentLength} bytes.", reportJob.Id, reportJob.ReportType, generatedReport.FileName, generatedReport.ContentType, generatedReport.Content.Length);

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
            logger.LogError(exception, "Report job {ReportJobId} failed during Blob storage.", reportJob.Id);
            throw;
        }
        logger.LogInformation("Stored report {ReportJobId} for report type {ReportType}: container {ContainerName}, blob {BlobName}, content type {ContentType}, content length {ContentLength} bytes.", reportJob.Id, reportJob.ReportType, storageReference.ContainerName, storageReference.BlobName, storageReference.ContentType, storageReference.ContentLength);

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
            logger.LogError(exception, "Report job {ReportJobId} failed during completion persistence after Blob storage succeeded.", reportJob.Id);
            throw;
        }

        logger.LogInformation("Report job {ReportJobId} completed successfully.", reportJob.Id);
    }
}