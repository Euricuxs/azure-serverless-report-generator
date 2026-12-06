using System.Text.Json;
using Microsoft.Azure.Functions.Worker;
using Microsoft.Extensions.Logging;
using ReportFunctions.Services;

namespace ReportFunctions.Functions;

public sealed class ReportJobQueueTriggerFunction
{
    private readonly ILogger<ReportJobQueueTriggerFunction> logger;

    public ReportJobQueueTriggerFunction(ILogger<ReportJobQueueTriggerFunction> logger)
    {
        this.logger = logger;
    }

    [Function("ProcessReportJob")]
    public Task Run(
        [QueueTrigger(AzureQueueReportJobQueue.QueueName, Connection = "AzureWebJobsStorage")] string queueMessage,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        ReportFunctions.Models.ReportJob reportJob;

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
            logger.LogWarning(
                "Report job {ReportJobId} failed validation: {ValidationErrors}",
                reportJob.Id,
                string.Join("; ", validationErrors));
            throw new InvalidDataException(
                $"The report job message is invalid: {string.Join("; ", validationErrors)}");
        }

        logger.LogInformation(
            "Received report job {ReportJobId} for report type {ReportType} with status {Status}, created at {CreatedAt}.",
            reportJob.Id,
            reportJob.ReportType,
            reportJob.Status,
            reportJob.CreatedAt);

        cancellationToken.ThrowIfCancellationRequested();
        return Task.CompletedTask;
    }
}

