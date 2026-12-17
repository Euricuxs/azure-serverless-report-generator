using System.Text.Json;
using Microsoft.Azure.Functions.Worker;
using Microsoft.Extensions.Logging;
using ReportFunctions.Logging;
using ReportFunctions.Models;
using ReportFunctions.Services;

namespace ReportFunctions.Functions;

public sealed class ReportJobPoisonQueueTriggerFunction
{
    private readonly IReportStatusRepository reportStatusRepository;
    private readonly ILogger<ReportJobPoisonQueueTriggerFunction> logger;

    public ReportJobPoisonQueueTriggerFunction(
        IReportStatusRepository reportStatusRepository,
        ILogger<ReportJobPoisonQueueTriggerFunction> logger)
    {
        ArgumentNullException.ThrowIfNull(reportStatusRepository);
        ArgumentNullException.ThrowIfNull(logger);
        this.reportStatusRepository = reportStatusRepository;
        this.logger = logger;
    }

    [Function("ProcessReportJobPoison")]
    public async Task Run(
        [QueueTrigger($"{AzureQueueReportJobQueue.QueueName}-poison", Connection = "AzureWebJobsStorage")] string queueMessage,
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
                "A poison report job message could not be associated with a report ID. Exception type {ExceptionType}.",
                metadata.ExceptionType);
            return;
        }

        if (reportJob.Id == Guid.Empty)
        {
            logger.LogWarning("A poison report job message contained no usable report ID.");
            return;
        }

        using var reportScope = ReportLog.BeginReportScope(logger, reportJob.Id, reportJob.ReportType);
        ReportPoisonTransitionResult transition;
        try
        {
            transition = await reportStatusRepository.TryMarkPoisonFailedAsync(
                reportJob.Id,
                "ProcessingFailed",
                "The report exceeded the configured queue retry limit.",
                DateTimeOffset.UtcNow,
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
                ReportLog.Events.ReportPoisonTransitionFailed,
                "Poison status transition failed for {ReportJobId}. Storage operation {StorageOperation}, failure category {FailureCategory}, retryable {Retryable}, exception type {ExceptionType}, status code {StatusCode}, error code {ErrorCode}.",
                reportJob.Id,
                "TableStatus",
                "PoisonQueue",
                true,
                metadata.ExceptionType,
                metadata.StatusCode,
                metadata.ErrorCode);
            throw;
        }

        switch (transition.Outcome)
        {
            case ReportPoisonTransitionOutcome.MarkedFailed:
                logger.LogWarning(
                    ReportLog.Events.ReportPoisonMarkedFailed,
                    "Report job {ReportJobId} was marked Failed after reaching the poison queue. Report status {ReportStatus}, failure category {FailureCategory}.",
                    reportJob.Id,
                    ReportStatus.Failed,
                    "PoisonQueue");
                return;
            case ReportPoisonTransitionOutcome.AlreadyCompleted:
            case ReportPoisonTransitionOutcome.AlreadyFailed:
            case ReportPoisonTransitionOutcome.SubmissionFailed:
                logger.LogDebug(
                    ReportLog.Events.ReportPoisonPreserved,
                    "Poison report job {ReportJobId} was acknowledged with preserving outcome {PoisonOutcome}.",
                    reportJob.Id,
                    transition.Outcome);
                return;
            case ReportPoisonTransitionOutcome.ActiveLease:
                logger.LogInformation(
                    ReportLog.Events.ReportPoisonPreserved,
                    "Poison report job {ReportJobId} found an active newer processing lease; acknowledging this old poison message without changing the report.",
                    reportJob.Id);
                return;
            case ReportPoisonTransitionOutcome.Missing:
                logger.LogWarning(
                    ReportLog.Events.ReportPoisonPreserved,
                    "Poison report job {ReportJobId} has no status record; acknowledging without creating a record.",
                    reportJob.Id);
                return;
            case ReportPoisonTransitionOutcome.ConcurrencyConflict:
                var concurrencyException = new ReportStatusConcurrencyException($"Poison failure transition conflicted for report job {reportJob.Id}.");
                logger.LogError(
                    ReportLog.Events.ReportPoisonTransitionFailed,
                    "Poison status transition conflicted for {ReportJobId}. Storage operation {StorageOperation}, failure category {FailureCategory}, retryable {Retryable}, exception type {ExceptionType}.",
                    reportJob.Id,
                "TableStatus",
                "PoisonQueue",
                    true,
                    concurrencyException.GetType().Name);
                throw concurrencyException;
            default:
                throw new InvalidOperationException("The poison failure transition returned an unknown result.");
        }
    }
}
