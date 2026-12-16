using System.Text.Json;
using Microsoft.Azure.Functions.Worker;
using Microsoft.Extensions.Logging;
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
            logger.LogWarning("A poison report job message could not be associated with a report ID. Message parsing exception type: {ExceptionType}.", exception.GetType().Name);
            return;
        }

        if (reportJob.Id == Guid.Empty)
        {
            logger.LogWarning("A poison report job message contained no usable report ID.");
            return;
        }

        var transition = await reportStatusRepository.TryMarkPoisonFailedAsync(
            reportJob.Id,
            "ProcessingFailed",
            "The report exceeded the configured queue retry limit.",
            DateTimeOffset.UtcNow,
            cancellationToken);

        switch (transition.Outcome)
        {
            case ReportPoisonTransitionOutcome.MarkedFailed:
                logger.LogWarning("Report job {ReportJobId} was marked Failed after reaching the poison queue.", reportJob.Id);
                return;
            case ReportPoisonTransitionOutcome.AlreadyCompleted:
                logger.LogInformation("Poison report job {ReportJobId} was already Completed; preserving terminal status.", reportJob.Id);
                return;
            case ReportPoisonTransitionOutcome.AlreadyFailed:
                logger.LogInformation("Poison report job {ReportJobId} was already Failed; preserving existing failure information.", reportJob.Id);
                return;
            case ReportPoisonTransitionOutcome.SubmissionFailed:
                logger.LogInformation("Poison report job {ReportJobId} was already SubmissionFailed; preserving terminal status.", reportJob.Id);
                return;
            case ReportPoisonTransitionOutcome.ActiveLease:
                logger.LogInformation("Poison report job {ReportJobId} found an active newer processing lease; acknowledging this old poison message without changing the report.", reportJob.Id);
                return;
            case ReportPoisonTransitionOutcome.Missing:
                logger.LogWarning("Poison report job {ReportJobId} has no status record; acknowledging without creating a record.", reportJob.Id);
                return;
            case ReportPoisonTransitionOutcome.ConcurrencyConflict:
                throw new ReportStatusConcurrencyException($"Poison failure transition conflicted for report job {reportJob.Id}.");
            default:
                throw new InvalidOperationException("The poison failure transition returned an unknown result.");
        }
    }
}