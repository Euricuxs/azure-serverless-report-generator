using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Azure.Functions.Worker;
using Microsoft.Extensions.Logging;
using ReportFunctions.Logging;
using ReportFunctions.Models;
using ReportFunctions.Security;
using ReportFunctions.Services;

namespace ReportFunctions.Functions;

public sealed class ReportStatusFunction
{
    private readonly IReportStatusRepository reportStatusRepository;
    private readonly ILogger<ReportStatusFunction> logger;

    public ReportStatusFunction(
        IReportStatusRepository reportStatusRepository,
        ILogger<ReportStatusFunction> logger)
    {
        ArgumentNullException.ThrowIfNull(reportStatusRepository);
        ArgumentNullException.ThrowIfNull(logger);
        this.reportStatusRepository = reportStatusRepository;
        this.logger = logger;
    }

    [Function("GetReportStatus")]
    public async Task<IActionResult> Run(
        [HttpTrigger(AuthorizationLevel.Anonymous, "get", Route = "reports/{id}")] HttpRequest request,
        FunctionContext functionContext,
        string id,
        CancellationToken cancellationToken)
    {
        if (!AuthenticatedIdentityAccessor.TryGet(functionContext, out var identity))
        {
            return AuthenticationRequired();
        }

        if (!Guid.TryParse(id, out var reportId) || reportId == Guid.Empty)
        {
            return new BadRequestObjectResult(new { error = "Report ID must be a valid identifier." });
        }

        using var reportScope = ReportLog.BeginReportScope(logger, reportId);
        ReportStatusRecord? record;
        try
        {
            record = await reportStatusRepository.GetOwnedAsync(reportId, identity!.Subject, cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception exception)
        {
            var metadata = ReportLog.DescribeException(exception);
            logger.LogError(
                ReportLog.Events.ReportStatusLookupFailed,
                "Report status lookup failed for {ReportJobId}. Storage operation {StorageOperation}, failure category {FailureCategory}, exception type {ExceptionType}, status code {StatusCode}, error code {ErrorCode}.",
                reportId,
                "TableStatus",
                "StatusLookup",
                metadata.ExceptionType,
                metadata.StatusCode,
                metadata.ErrorCode);
            return new ObjectResult(new { error = "Report status is temporarily unavailable." })
            {
                StatusCode = StatusCodes.Status503ServiceUnavailable
            };
        }

        if (record is null)
        {
            return new NotFoundObjectResult(new { error = "Report was not found." });
        }

        logger.LogDebug(
            ReportLog.Events.ReportStatusRetrieved,
            "Report status retrieved for {ReportJobId} with report status {ReportStatus}.",
            reportId,
            record.Status);
        return new OkObjectResult(ToResponse(record));
    }

    private static UnauthorizedObjectResult AuthenticationRequired() => new(new { error = "Authentication is required." });

    private static ReportStatusResponse ToResponse(ReportStatusRecord record) => new()
    {
        Id = record.Id,
        ReportType = record.ReportType,
        Status = record.Status,
        FileName = record.FileName,
        ContentType = record.ContentType,
        ContentLength = record.ContentLength,
        CreatedAt = record.CreatedAt,
        StartedAt = record.StartedAt,
        CompletedAt = record.CompletedAt,
        FailureCode = record.FailureCode
    };
}
