using NUnit.Framework;
using ReportFunctions.Configuration;
using ReportFunctions.Logging;
using ReportFunctions.Models;
using ReportFunctions.Services;

namespace ReportFunctions.Tests;

[TestFixture]
public sealed class ReportReconciliationLoggingTests
{
    [Test]
    public async Task ReconcileAsync_UsesReconciliationEventsWithoutSensitiveProperties()
    {
        var id = Guid.NewGuid();
        var now = new DateTimeOffset(2026, 12, 17, 12, 0, 0, TimeSpan.Zero);
        var logger = new RecordingLogger<ReportReconciliationService>();
        var service = new ReportReconciliationService(
            new StatusScanner(new ReportStatusScanResult(
                [new ReportStatusRecord
                {
                    Id = id,
                    ReportType = "Sales",
                    OwnerId = "must-not-be-logged",
                    Status = ReportStatus.Pending,
                    CreatedAt = now.AddMinutes(-20),
                    LastUpdatedAt = now.AddMinutes(-20)
                }],
                [],
                true,
                null)),
            new BlobInspector(new ReportBlobScanResult([], [], true, null)),
            new FixedTimeProvider(now),
            logger);

        var report = await service.ReconcileAsync(new ReconciliationOptions
        {
            ExpectedContainerName = "reports",
            PendingAgeThreshold = TimeSpan.FromMinutes(15)
        });

        Assert.Multiple(() =>
        {
            Assert.That(report.Findings.Any(item => item.Kind == ReconciliationFindingKind.PendingMayBeStuck), Is.True);
            Assert.That(logger.Entries.Any(item => item.EventId == ReportLog.Events.ReconciliationStarted), Is.True);
            Assert.That(logger.Entries.Any(item => item.EventId == ReportLog.Events.ReconciliationCompleted), Is.True);
            Assert.That(logger.Entries.Any(item => item.EventId == ReportLog.Events.ReconciliationFindingDetected), Is.True);
            Assert.That(logger.Entries.SelectMany(item => item.Properties.Keys), Does.Not.Contain("OwnerId"));
            Assert.That(logger.Entries.All(item => item.Exception is null), Is.True);
        });
    }

    private sealed class StatusScanner(ReportStatusScanResult result) : IReportStatusScanner
    {
        public Task<ReportStatusScanResult> EnumerateAsync(CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return Task.FromResult(result);
        }
    }

    private sealed class BlobInspector(ReportBlobScanResult result) : IReportBlobInspector
    {
        public Task<ReportBlobScanResult> EnumerateAsync(CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return Task.FromResult(result);
        }

        public Task<ReportBlobInspectionResult> InspectAsync(string blobName, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return Task.FromResult(new ReportBlobInspectionResult(false, null, null));
        }
    }

    private sealed class FixedTimeProvider(DateTimeOffset utcNow) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => utcNow;
    }
}

