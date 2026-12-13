using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Azure.Functions.Worker;
using Microsoft.Extensions.Logging;
using ReportFunctions.Models;
using ReportFunctions.Services;
using ReportFunctions.Security;

namespace ReportFunctions.Functions;

public sealed class ReportSubmissionFunction
{
    private readonly IReportJobQueue reportJobQueue;
    private readonly IReportStatusRepository reportStatusRepository;
    private readonly ILogger<ReportSubmissionFunction> logger;

    public ReportSubmissionFunction(
        IReportJobQueue reportJobQueue,
        IReportStatusRepository reportStatusRepository,
        ILogger<ReportSubmissionFunction> logger)
    {
        ArgumentNullException.ThrowIfNull(reportJobQueue);
        ArgumentNullException.ThrowIfNull(reportStatusRepository);
        ArgumentNullException.ThrowIfNull(logger);
        this.reportJobQueue = reportJobQueue;
        this.reportStatusRepository = reportStatusRepository;
        this.logger = logger;
    }

    [Function("SubmitReport")]
    public async Task<IActionResult> Run(
        [HttpTrigger(AuthorizationLevel.Anonymous, "post", Route = "reports")] HttpRequest request,
        FunctionContext functionContext,
        CancellationToken cancellationToken)
    {
        if (!AuthenticatedIdentityAccessor.TryGet(functionContext, out var identity))
        {
            return AuthenticationRequired();
        }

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
        var statusRecord = new ReportStatusRecord
        {
            Id = reportJob.Id,
            ReportType = reportJob.ReportType,
            OwnerId = identity!.Subject,
            Status = ReportStatus.Pending,
            CreatedAt = reportJob.CreatedAt,
            LastUpdatedAt = reportJob.CreatedAt
        };

        try
        {
            await reportStatusRepository.CreatePendingAsync(statusRecord, cancellationToken);
            await reportJobQueue.EnqueueAsync(reportJob, cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            logger.LogInformation("Report job submission was cancelled for {ReportJobId}.", reportJob.Id);
            throw;
        }
        catch (QueueSubmissionException exception)
        {
            if (exception.OutcomeIsAmbiguous)
            {
                logger.LogError(exception, "Queue submission outcome is unresolved for report job {ReportJobId}.", reportJob.Id);
            }
            else
            {
                logger.LogError(exception, "Queue submission was rejected for report job {ReportJobId}.", reportJob.Id);
                try
                {
                    await reportStatusRepository.MarkSubmissionFailedAsync(reportJob.Id, "QueueSubmissionFailed", cancellationToken);
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    throw;
                }

                catch (Exception statusException)
                {
                    logger.LogError(statusException, "Could not persist SubmissionFailed for report job {ReportJobId}.", reportJob.Id);
                    return new ObjectResult(new { error = "The report submission status could not be persisted." })
                    {
                        StatusCode = StatusCodes.Status503ServiceUnavailable
                    };
                }
            }

            return new ObjectResult(new { error = "The report job could not be submitted." })
            {
                StatusCode = StatusCodes.Status500InternalServerError
            };
        }
        catch (Exception exception)
        {
            logger.LogError(exception, "Report job submission failed for {ReportJobId}.", reportJob.Id);
            return new ObjectResult(new { error = "The report job could not be submitted." })
            {
                StatusCode = StatusCodes.Status500InternalServerError
            };
        }

        return new ObjectResult(new
        {
            id = reportJob.Id,
            reportType = reportJob.ReportType,
            status = statusRecord.Status.ToString(),
            createdAt = reportJob.CreatedAt
        })
        {
            StatusCode = StatusCodes.Status202Accepted
        };
    }

    private static UnauthorizedObjectResult AuthenticationRequired() => new(new { error = "Authentication is required." });
}
