using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Azure.Functions.Worker;
using Microsoft.Extensions.Logging;
using ReportFunctions.Models;
using ReportFunctions.Services;

namespace ReportFunctions.Functions;

public sealed class ReportSubmissionFunction
{
    private readonly IReportJobQueue reportJobQueue;
    private readonly ILogger<ReportSubmissionFunction> logger;

    public ReportSubmissionFunction(
        IReportJobQueue reportJobQueue,
        ILogger<ReportSubmissionFunction> logger)
    {
        this.reportJobQueue = reportJobQueue;
        this.logger = logger;
    }

    [Function("SubmitReport")]
    public async Task<IActionResult> Run(
        [HttpTrigger(AuthorizationLevel.Anonymous, "post", Route = "reports")] HttpRequest request,
        CancellationToken cancellationToken)
    {
        ReportSubmissionRequest? submission;

        try
        {
            submission = await request.ReadFromJsonAsync<ReportSubmissionRequest>(cancellationToken);
        }
        catch (JsonException)
        {
            return new BadRequestObjectResult(new { error = "Request body must contain valid JSON." });
        }

        var reportType = submission?.ReportType?.Trim();

        if (string.IsNullOrWhiteSpace(reportType))
        {
            return new BadRequestObjectResult(new { error = "ReportType is required." });
        }

        if (reportType.Length > 100)
        {
            return new BadRequestObjectResult(new { error = "ReportType must be 100 characters or fewer." });
        }

        var reportJob = new ReportJob
        {
            Id = Guid.NewGuid(),
            ReportType = reportType,
            Status = ReportJobStatus.Pending,
            CreatedAt = DateTimeOffset.UtcNow
        };

        try
        {
            await reportJobQueue.EnqueueAsync(reportJob, cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            logger.LogInformation("Report job submission was cancelled for {ReportJobId}.", reportJob.Id);
            throw;
        }
        catch (Exception exception)
        {
            logger.LogError(exception, "Failed to enqueue report job {ReportJobId}.", reportJob.Id);
            return new ObjectResult(new { error = "The report job could not be submitted." })
            {
                StatusCode = StatusCodes.Status500InternalServerError
            };
        }

        return new ObjectResult(new
        {
            id = reportJob.Id,
            reportType = reportJob.ReportType,
            status = reportJob.Status.ToString(),
            createdAt = reportJob.CreatedAt
        })
        {
            StatusCode = StatusCodes.Status202Accepted
        };
    }
}
