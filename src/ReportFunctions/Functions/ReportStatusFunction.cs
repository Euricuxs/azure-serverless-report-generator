using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Azure.Functions.Worker;
using Microsoft.Extensions.Logging;
using ReportFunctions.Models;
using ReportFunctions.Services;
using ReportFunctions.Security;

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
            logger.LogError(exception, "Report status lookup failed for {ReportJobId}.", reportId);
            return new ObjectResult(new { error = "Report status is temporarily unavailable." })
            {
                StatusCode = StatusCodes.Status503ServiceUnavailable
            };
        }

        return record is null
            ? new NotFoundObjectResult(new { error = "Report was not found." })
            : new OkObjectResult(ToResponse(record));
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
