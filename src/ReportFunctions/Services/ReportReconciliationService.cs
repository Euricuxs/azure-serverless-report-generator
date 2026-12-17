using Microsoft.Extensions.Logging;
using ReportFunctions.Configuration;
using ReportFunctions.Logging;
using ReportFunctions.Models;

namespace ReportFunctions.Services;

public sealed class ReportReconciliationService : IReportReconciliationService
{
    private readonly IReportStatusScanner statusScanner;
    private readonly IReportBlobInspector blobInspector;
    private readonly TimeProvider timeProvider;
    private readonly ILogger<ReportReconciliationService> logger;

    public ReportReconciliationService(
        IReportStatusScanner statusScanner,
        IReportBlobInspector blobInspector,
        TimeProvider timeProvider,
        ILogger<ReportReconciliationService> logger)
    {
        ArgumentNullException.ThrowIfNull(statusScanner);
        ArgumentNullException.ThrowIfNull(blobInspector);
        ArgumentNullException.ThrowIfNull(timeProvider);
        ArgumentNullException.ThrowIfNull(logger);
        this.statusScanner = statusScanner;
        this.blobInspector = blobInspector;
        this.timeProvider = timeProvider;
        this.logger = logger;
    }

    public async Task<ReconciliationReport> ReconcileAsync(
        ReconciliationOptions options,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(options);
        if (options.PendingAgeThreshold <= TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(options.PendingAgeThreshold));
        }
        if (string.IsNullOrWhiteSpace(options.ExpectedContainerName))
        {
            throw new ArgumentException("The expected Blob container name is required.", nameof(options));
        }

        var startedAt = timeProvider.GetUtcNow();
        logger.LogInformation(
            ReportLog.Events.ReconciliationStarted,
            "Reconciliation scan started with pending age threshold {PendingAgeThresholdSeconds} seconds and expected container {ContainerName}.",
            options.PendingAgeThreshold.TotalSeconds,
            options.ExpectedContainerName);

        try
        {
            var statusTask = statusScanner.EnumerateAsync(cancellationToken);
            var blobTask = blobInspector.EnumerateAsync(cancellationToken);
            await Task.WhenAll(statusTask, blobTask);

            var statusScan = await statusTask;
            var blobScan = await blobTask;
            var findings = new List<ReconciliationFinding>();
            findings.AddRange(statusScan.Findings);
            findings.AddRange(blobScan.Findings);

            LogScanFailure(statusScan.Failure);
            LogScanFailure(blobScan.Failure);

            var report = Classify(
                startedAt,
                timeProvider.GetUtcNow(),
                options,
                statusScan,
                blobScan,
                findings);

            foreach (var finding in report.Findings)
            {
                LogFinding(finding);
            }

            logger.LogInformation(
                ReportLog.Events.ReconciliationCompleted,
                "Reconciliation scan completed. Table scan complete {TableScanComplete}, Blob scan complete {BlobScanComplete}, findings count {FindingsCount}, scan complete {ScanComplete}.",
                report.TableScanComplete,
                report.BlobScanComplete,
                report.Findings.Count,
                report.IsComplete);

            return report;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            logger.LogInformation(
                ReportLog.Events.ReconciliationCancelled,
                "Reconciliation scan was cancelled.");
            throw;
        }
    }

    private static ReconciliationReport Classify(
        DateTimeOffset startedAt,
        DateTimeOffset completedAt,
        ReconciliationOptions options,
        ReportStatusScanResult statusScan,
        ReportBlobScanResult blobScan,
        List<ReconciliationFinding> findings)
    {
        if (!statusScan.IsComplete)
        {
            findings.Add(new ReconciliationFinding
            {
                Kind = ReconciliationFindingKind.InspectionIncomplete,
                Severity = ReconciliationFindingSeverity.Error,
                Description = "Table Storage inspection did not complete; orphan conclusions were suppressed."
            });
        }

        if (!blobScan.IsComplete)
        {
            findings.Add(new ReconciliationFinding
            {
                Kind = ReconciliationFindingKind.InspectionIncomplete,
                Severity = ReconciliationFindingSeverity.Error,
                Description = "Blob Storage inspection did not complete; missing-Blob and non-completed-Blob conclusions were suppressed."
            });
        }

        var recordsById = statusScan.Records
            .GroupBy(record => record.Id)
            .ToDictionary(group => group.Key, group => group.First());
        var blobsByName = blobScan.Blobs
            .GroupBy(blob => blob.BlobName, StringComparer.Ordinal)
            .ToDictionary(group => group.Key, group => group.First(), StringComparer.Ordinal);

        foreach (var record in statusScan.Records)
        {
            ClassifyStatusRecord(record, options, completedAt, blobScan.IsComplete, blobsByName, findings);
        }

        foreach (var blob in blobScan.Blobs)
        {
            if (!TryGetReportId(blob.BlobName, out var reportId))
            {
                findings.Add(new ReconciliationFinding
                {
                    Kind = ReconciliationFindingKind.UnknownBlobName,
                    Severity = ReconciliationFindingSeverity.Warning,
                    Description = "A Blob in the configured report container does not follow the deterministic report naming contract.",
                    BlobName = blob.BlobName
                });
                continue;
            }

            if (statusScan.IsComplete && blobScan.IsComplete && !recordsById.ContainsKey(reportId))
            {
                findings.Add(new ReconciliationFinding
                {
                    Kind = ReconciliationFindingKind.OrphanBlobCandidate,
                    Severity = ReconciliationFindingSeverity.Warning,
                    Description = "A deterministic report Blob has no matching Table status record in the completed scan.",
                    ReportJobId = reportId,
                    BlobName = blob.BlobName
                });
            }
        }

        return new ReconciliationReport(
            startedAt,
            completedAt,
            statusScan.IsComplete,
            blobScan.IsComplete,
            findings);
    }

    private static void ClassifyStatusRecord(
        ReportStatusRecord record,
        ReconciliationOptions options,
        DateTimeOffset scanAt,
        bool blobScanComplete,
        IReadOnlyDictionary<string, ReportBlobDescriptor> blobsByName,
        ICollection<ReconciliationFinding> findings)
    {
        if (record.Status == ReportStatus.Pending)
        {
            var age = scanAt - record.LastUpdatedAt;
            if (age > options.PendingAgeThreshold)
            {
                findings.Add(new ReconciliationFinding
                {
                    Kind = ReconciliationFindingKind.PendingMayBeStuck,
                    Severity = ReconciliationFindingSeverity.Warning,
                    Description = "The report has remained Pending longer than the configured threshold; queue delivery cannot be proven absent by this scan.",
                    ReportJobId = record.Id,
                    ReportStatus = record.Status,
                    AgeSeconds = Math.Max(0, (long)age.TotalSeconds)
                });
            }
        }

        if (record.Status == ReportStatus.Processing &&
            record.ProcessingLeaseExpiresAt is { } leaseExpiresAt &&
            leaseExpiresAt <= scanAt)
        {
            findings.Add(new ReconciliationFinding
            {
                Kind = ReconciliationFindingKind.ExpiredProcessingLease,
                Severity = ReconciliationFindingSeverity.Warning,
                Description = "The report has a Processing lease that is expired; queue retry and lease reclamation remain responsible for recovery.",
                ReportJobId = record.Id,
                ReportStatus = record.Status
            });
        }

        var expectedBlobName = ReportBlobName.For(record.Id);
        if (record.Status == ReportStatus.Completed)
        {
            if (!string.Equals(record.ContainerName, options.ExpectedContainerName, StringComparison.Ordinal) ||
                !string.Equals(record.BlobName, expectedBlobName, StringComparison.Ordinal))
            {
                findings.Add(new ReconciliationFinding
                {
                    Kind = ReconciliationFindingKind.CompletedBlobReferenceInvalid,
                    Severity = ReconciliationFindingSeverity.Error,
                    Description = "A Completed report does not reference the configured container and deterministic Blob name.",
                    ReportJobId = record.Id,
                    ReportStatus = record.Status,
                    BlobName = record.BlobName,
                    ExpectedBlobName = expectedBlobName
                });
                return;
            }

            if (!blobScanComplete || !blobsByName.TryGetValue(expectedBlobName, out var completedBlob))
            {
                if (blobScanComplete)
                {
                    findings.Add(new ReconciliationFinding
                    {
                        Kind = ReconciliationFindingKind.CompletedBlobMissing,
                        Severity = ReconciliationFindingSeverity.Error,
                        Description = "Table Storage reports Completed, but the expected Blob was absent from the completed Blob scan.",
                        ReportJobId = record.Id,
                        ReportStatus = record.Status,
                        ExpectedBlobName = expectedBlobName
                    });
                }

                return;
            }

            if (record.ContentType is not null &&
                !string.Equals(record.ContentType, completedBlob.ContentType, StringComparison.Ordinal))
            {
                findings.Add(new ReconciliationFinding
                {
                    Kind = ReconciliationFindingKind.CompletedBlobContentTypeMismatch,
                    Severity = ReconciliationFindingSeverity.Error,
                    Description = "The Completed report content type differs from the Blob properties.",
                    ReportJobId = record.Id,
                    ReportStatus = record.Status,
                    BlobName = completedBlob.BlobName,
                    ContentType = completedBlob.ContentType,
                    ExpectedContentType = record.ContentType
                });
            }

            if (record.ContentLength is not null &&
                record.ContentLength != completedBlob.ContentLength)
            {
                findings.Add(new ReconciliationFinding
                {
                    Kind = ReconciliationFindingKind.CompletedBlobLengthMismatch,
                    Severity = ReconciliationFindingSeverity.Error,
                    Description = "The Completed report content length differs from the Blob properties.",
                    ReportJobId = record.Id,
                    ReportStatus = record.Status,
                    BlobName = completedBlob.BlobName,
                    ContentLength = completedBlob.ContentLength,
                    ExpectedContentLength = record.ContentLength
                });
            }

            return;
        }

        if (blobScanComplete && blobsByName.ContainsKey(expectedBlobName))
        {
            var activeLease = record.Status == ReportStatus.Processing &&
                               record.ProcessingLeaseExpiresAt > scanAt;
            findings.Add(new ReconciliationFinding
            {
                Kind = ReconciliationFindingKind.NonCompletedReportHasBlob,
                Severity = activeLease ? ReconciliationFindingSeverity.Information : ReconciliationFindingSeverity.Warning,
                Description = activeLease
                    ? "A non-completed report has its deterministic Blob while an active Processing lease exists; this may be normal during completion."
                    : "A non-completed report has its deterministic Blob; Blob presence alone does not prove that the report is safely Completed.",
                ReportJobId = record.Id,
                ReportStatus = record.Status,
                BlobName = expectedBlobName,
                ExpectedBlobName = expectedBlobName
            });
        }
    }

    private void LogScanFailure(ReconciliationScanFailure? failure)
    {
        if (failure is null)
        {
            return;
        }

        logger.LogError(
            ReportLog.Events.ReconciliationInspectionFailed,
            "Reconciliation storage inspection failed. Storage operation {StorageOperation}, failure category {FailureCategory}, exception type {ExceptionType}, status code {StatusCode}, error code {ErrorCode}, scan complete {ScanComplete}.",
            failure.StorageOperation,
            failure.FailureCategory,
            failure.ExceptionType,
            failure.StatusCode,
            failure.ErrorCode,
            false);
    }

    private void LogFinding(ReconciliationFinding finding)
    {
        var level = finding.Severity switch
        {
            ReconciliationFindingSeverity.Error => LogLevel.Error,
            ReconciliationFindingSeverity.Warning => LogLevel.Warning,
            _ => LogLevel.Information
        };

        logger.Log(
            level,
            ReportLog.Events.ReconciliationFindingDetected,
            "Reconciliation finding {FindingKind} for {ReportJobId}. Report status {ReportStatus}, Blob {BlobName}, expected Blob {ExpectedBlobName}, age seconds {AgeSeconds}, description {Description}.",
            finding.Kind,
            finding.ReportJobId,
            finding.ReportStatus,
            finding.BlobName,
            finding.ExpectedBlobName,
            finding.AgeSeconds,
            finding.Description);
    }

    private static bool TryGetReportId(string blobName, out Guid reportId)
    {
        reportId = Guid.Empty;
        const string prefix = "reports/";
        const string suffix = ".csv";

        if (!blobName.StartsWith(prefix, StringComparison.Ordinal) ||
            !blobName.EndsWith(suffix, StringComparison.Ordinal))
        {
            return false;
        }

        var idText = blobName[prefix.Length..^suffix.Length];
        return idText.Length == 32 && Guid.TryParseExact(idText, "N", out reportId);
    }
}
