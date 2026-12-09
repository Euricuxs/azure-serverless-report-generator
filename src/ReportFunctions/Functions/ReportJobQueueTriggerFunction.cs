using System.Text.Json;
using Microsoft.Azure.Functions.Worker;
using Microsoft.Extensions.Logging;
using ReportFunctions.Services;

namespace ReportFunctions.Functions;

public sealed class ReportJobQueueTriggerFunction
{
    private readonly IReportCsvGenerator reportCsvGenerator;
    private readonly IReportStorage reportStorage;
    private readonly ILogger<ReportJobQueueTriggerFunction> logger;

    public ReportJobQueueTriggerFunction(
        IReportCsvGenerator reportCsvGenerator,
        IReportStorage reportStorage,
        ILogger<ReportJobQueueTriggerFunction> logger)
    {
        ArgumentNullException.ThrowIfNull(reportCsvGenerator);
        ArgumentNullException.ThrowIfNull(reportStorage);
        ArgumentNullException.ThrowIfNull(logger);

        this.reportCsvGenerator = reportCsvGenerator;
        this.reportStorage = reportStorage;
        this.logger = logger;
    }

    [Function("ProcessReportJob")]
    public async Task Run(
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

        cancellationToken.ThrowIfCancellationRequested();
        var generatedReport = await reportCsvGenerator.GenerateAsync(reportJob, cancellationToken);

        logger.LogInformation(
            "Generated report {ReportJobId} for report type {ReportType}: file {FileName}, content type {ContentType}, content length {ContentLength} bytes.",
            reportJob.Id,
            reportJob.ReportType,
            generatedReport.FileName,
            generatedReport.ContentType,
            generatedReport.Content.Length);

        cancellationToken.ThrowIfCancellationRequested();
        var storageReference = await reportStorage.StoreAsync(reportJob, generatedReport, cancellationToken);

        logger.LogInformation(
            "Stored report {ReportJobId} for report type {ReportType}: container {ContainerName}, blob {BlobName}, content type {ContentType}, content length {ContentLength} bytes.",
            reportJob.Id,
            reportJob.ReportType,
            storageReference.ContainerName,
            storageReference.BlobName,
            storageReference.ContentType,
            storageReference.ContentLength);

        cancellationToken.ThrowIfCancellationRequested();
    }
}
