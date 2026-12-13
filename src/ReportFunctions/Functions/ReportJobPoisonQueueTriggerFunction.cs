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

        try
        {
            await reportStatusRepository.MarkFailedAsync(
                reportJob.Id,
                "ProcessingFailed",
                "The report exceeded the configured queue retry limit.",
                cancellationToken);

            logger.LogWarning("Report job {ReportJobId} was marked Failed after reaching the poison queue.", reportJob.Id);
        }
        catch (ReportStatusNotFoundException exception)
        {
            logger.LogWarning(
                exception,
                "Poison report job {ReportJobId} has no status record; acknowledging the poison message without creating a record.",
                reportJob.Id);
        }
    }
}
