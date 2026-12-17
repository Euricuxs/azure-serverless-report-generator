using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Azure.Functions.Worker;
using Microsoft.Extensions.Logging;
using ReportFunctions.Logging;
using ReportFunctions.Models;
using ReportFunctions.Security;
using ReportFunctions.Services;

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

        using var reportScope = ReportLog.BeginReportScope(logger, reportJob.Id, reportJob.ReportType);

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
            var metadata = ReportLog.DescribeException(exception.InnerException ?? exception);
            logger.LogError(
                ReportLog.Events.ReportQueueSubmissionFailed,
                "Queue submission failed for {ReportJobId}. Failure category {FailureCategory}, queue stage {QueueStage}, ambiguous outcome {OutcomeIsAmbiguous}, exception type {ExceptionType}, status code {StatusCode}, error code {ErrorCode}.",
                reportJob.Id,
                exception.OutcomeIsAmbiguous ? "QueueSubmissionAmbiguous" : "QueueSubmissionRejected",
                exception.Stage,
                exception.OutcomeIsAmbiguous,
                metadata.ExceptionType,
                metadata.StatusCode,
                metadata.ErrorCode);

            if (!exception.OutcomeIsAmbiguous)
            {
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
                    var statusMetadata = ReportLog.DescribeException(statusException);
                    logger.LogError(
                        ReportLog.Events.ReportSubmissionStatusPersistenceFailed,
                        "Could not persist SubmissionFailed for {ReportJobId}. Storage operation {StorageOperation}, failure category {FailureCategory}, exception type {ExceptionType}, status code {StatusCode}, error code {ErrorCode}.",
                        reportJob.Id,
                        "TableStatus",
                        "SubmissionStatusPersistence",
                        statusMetadata.ExceptionType,
                        statusMetadata.StatusCode,
                        statusMetadata.ErrorCode);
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
            var metadata = ReportLog.DescribeException(exception);
            logger.LogError(
                ReportLog.Events.ReportQueueSubmissionFailed,
                "Report submission failed for {ReportJobId}. Failure category {FailureCategory}, exception type {ExceptionType}, status code {StatusCode}, error code {ErrorCode}.",
                reportJob.Id,
                "Submission",
                metadata.ExceptionType,
                metadata.StatusCode,
                metadata.ErrorCode);
            return new ObjectResult(new { error = "The report job could not be submitted." })
            {
                StatusCode = StatusCodes.Status500InternalServerError
            };
        }

        ReportLog.SubmissionAccepted(
            logger,
            reportJob.Id,
            ReportLog.SafeValue(reportJob.ReportType, 100) ?? string.Empty,
            statusRecord.Status.ToString());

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
