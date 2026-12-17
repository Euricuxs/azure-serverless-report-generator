using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Azure.Functions.Worker;
using Microsoft.Extensions.Logging;
using ReportFunctions.Logging;
using ReportFunctions.Models;
using ReportFunctions.Security;
using ReportFunctions.Services;

namespace ReportFunctions.Functions;

public sealed class ReportDownloadFunction
{
    private const string CsvContentType = "text/csv; charset=utf-8";

    private readonly IReportStatusRepository reportStatusRepository;
    private readonly IReportStorage reportStorage;
    private readonly ILogger<ReportDownloadFunction> logger;

    public ReportDownloadFunction(
        IReportStatusRepository reportStatusRepository,
        IReportStorage reportStorage,
        ILogger<ReportDownloadFunction> logger)
    {
        ArgumentNullException.ThrowIfNull(reportStatusRepository);
        ArgumentNullException.ThrowIfNull(reportStorage);
        ArgumentNullException.ThrowIfNull(logger);
        this.reportStatusRepository = reportStatusRepository;
        this.reportStorage = reportStorage;
        this.logger = logger;
    }

    [Function("DownloadReport")]
    public async Task<IActionResult> Run(
        [HttpTrigger(AuthorizationLevel.Anonymous, "get", Route = "reports/{id}/download")] HttpRequest request,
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
                "Report download status lookup failed for {ReportJobId}. Storage operation {StorageOperation}, failure category {FailureCategory}, exception type {ExceptionType}, status code {StatusCode}, error code {ErrorCode}.",
                reportId,
                "TableStatus",
                "StatusLookup",
                metadata.ExceptionType,
                metadata.StatusCode,
                metadata.ErrorCode);
            return ServiceUnavailable();
        }

        if (record is null)
        {
            return new NotFoundObjectResult(new { error = "Report was not found." });
        }

        if (record.Status != ReportStatus.Completed)
        {
            return record.Status is ReportStatus.Failed or ReportStatus.SubmissionFailed
                ? new ConflictObjectResult(new { error = "Report is not available." })
                : new ConflictObjectResult(new { error = "Report is not ready." });
        }

        var expectedBlobName = $"reports/{reportId:N}.csv";
        var blobName = record.BlobName;
        if (string.IsNullOrWhiteSpace(record.ContainerName) ||
            string.IsNullOrWhiteSpace(blobName) ||
            !string.Equals(blobName, expectedBlobName, StringComparison.Ordinal))
        {
            logger.LogError(
                ReportLog.Events.ReportDownloadStorageFailed,
                "Completed report {ReportJobId} has an invalid Blob storage reference. Storage operation {StorageOperation}, failure category {FailureCategory}.",
                reportId,
                "BlobDownload",
                "InvalidStorageReference");
            return ServiceUnavailable();
        }

        ReportStorageDownload download;
        try
        {
            download = await reportStorage.DownloadAsync(
                new ReportStorageLocation(record.ContainerName!, blobName),
                cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (ReportBlobNotFoundException)
        {
            logger.LogWarning(
                ReportLog.Events.ReportDownloadBlobMissing,
                "Completed report file was not found for {ReportJobId}. Storage operation {StorageOperation}, failure category {FailureCategory}.",
                reportId,
                "BlobDownload",
                "BlobMissing");
            return new NotFoundObjectResult(new { error = "Report file was not found." });
        }
        catch (ArgumentException exception)
        {
            var metadata = ReportLog.DescribeException(exception);
            logger.LogError(
                ReportLog.Events.ReportDownloadStorageFailed,
                "Completed report {ReportJobId} has an invalid storage reference. Storage operation {StorageOperation}, failure category {FailureCategory}, exception type {ExceptionType}, status code {StatusCode}, error code {ErrorCode}.",
                reportId,
                "BlobDownload",
                "InvalidStorageReference",
                metadata.ExceptionType,
                metadata.StatusCode,
                metadata.ErrorCode);
            return ServiceUnavailable();
        }
        catch (Exception exception)
        {
            var metadata = ReportLog.DescribeException(exception);
            logger.LogError(
                ReportLog.Events.ReportDownloadStorageFailed,
                "Report Blob download failed for {ReportJobId}. Storage operation {StorageOperation}, failure category {FailureCategory}, exception type {ExceptionType}, status code {StatusCode}, error code {ErrorCode}.",
                reportId,
                "BlobDownload",
                "BlobDownload",
                metadata.ExceptionType,
                metadata.StatusCode,
                metadata.ErrorCode);
            return ServiceUnavailable();
        }

        try
        {
            request.HttpContext.Response.ContentLength = download.ContentLength;
            var result = new FileStreamResult(download.Content, CsvContentType)
            {
                FileDownloadName = $"report-{reportId:N}.csv",
                EnableRangeProcessing = false
            };

            logger.LogInformation(
                ReportLog.Events.ReportDownloadAccepted,
                "Report download accepted for {ReportJobId}. Storage operation {StorageOperation}, report status {ReportStatus}, content length {ContentLength}.",
                reportId,
                "BlobDownload",
                ReportStatus.Completed,
                download.ContentLength);
            return result;
        }
        catch
        {
            await download.Content.DisposeAsync();
            throw;
        }
    }

    private static UnauthorizedObjectResult AuthenticationRequired() => new(new { error = "Authentication is required." });

    private static ObjectResult ServiceUnavailable() => new(new { error = "Report download is temporarily unavailable." })
    {
        StatusCode = StatusCodes.Status503ServiceUnavailable
    };
}
