using Microsoft.Extensions.Logging.Abstractions;
using NUnit.Framework;
using ReportFunctions.Configuration;
using ReportFunctions.Models;
using ReportFunctions.Services;

namespace ReportFunctions.Tests;

[TestFixture]
public sealed class ReportReconciliationServiceTests
{
    private static readonly DateTimeOffset ScanTime = new(2026, 12, 17, 12, 0, 0, TimeSpan.Zero);

    [Test]
    public async Task ReconcileAsync_ReportsOldPendingWithoutClaimingQueueAbsence()
    {
        var id = Guid.NewGuid();
        var report = await ReconcileAsync(
            [CreateRecord(id, ReportStatus.Pending, ScanTime.AddMinutes(-16))],
            [],
            TimeSpan.FromMinutes(15));

        var finding = report.Findings.Single(item => item.Kind == ReconciliationFindingKind.PendingMayBeStuck);
        Assert.Multiple(() =>
        {
            Assert.That(report.IsComplete, Is.True);
            Assert.That(finding.ReportJobId, Is.EqualTo(id));
            Assert.That(finding.Description, Does.Contain("cannot be proven absent"));
        });
    }

    [Test]
    public async Task ReconcileAsync_DoesNotReportRecentPending()
    {
        var report = await ReconcileAsync(
            [CreateRecord(Guid.NewGuid(), ReportStatus.Pending, ScanTime.AddMinutes(-1))],
            [],
            TimeSpan.FromMinutes(15));

        Assert.That(report.Findings, Is.Empty);
    }

    [Test]
    public async Task ReconcileAsync_ReportsOnlyExpiredProcessingLease()
    {
        var expired = CreateRecord(Guid.NewGuid(), ReportStatus.Processing, ScanTime.AddMinutes(-2));
        expired.ProcessingLeaseExpiresAt = ScanTime.AddSeconds(-1);
        expired.ProcessingLeaseId = "expired";
        var active = CreateRecord(Guid.NewGuid(), ReportStatus.Processing, ScanTime.AddMinutes(-2));
        active.ProcessingLeaseExpiresAt = ScanTime.AddMinutes(1);
        active.ProcessingLeaseId = "active";

        var report = await ReconcileAsync([expired, active], [], TimeSpan.FromMinutes(15));

        Assert.Multiple(() =>
        {
            Assert.That(report.Findings.Count(item => item.Kind == ReconciliationFindingKind.ExpiredProcessingLease), Is.EqualTo(1));
            Assert.That(report.Findings.Any(item => item.ReportJobId == active.Id && item.Kind == ReconciliationFindingKind.ExpiredProcessingLease), Is.False);
        });
    }

    [Test]
    public async Task ReconcileAsync_ReportsCompletedBlobMissingOnlyAfterCompleteBlobScan()
    {
        var id = Guid.NewGuid();
        var completed = CreateRecord(id, ReportStatus.Completed, ScanTime.AddMinutes(-20));
        completed.ContainerName = "reports";
        completed.BlobName = ReportBlobName.For(id);
        completed.ContentType = "text/csv; charset=utf-8";
        completed.ContentLength = 10;

        var report = await ReconcileAsync([completed], [], TimeSpan.FromMinutes(15));

        Assert.That(report.Findings.Single(item => item.Kind == ReconciliationFindingKind.CompletedBlobMissing).ReportJobId, Is.EqualTo(id));
    }

    [Test]
    public async Task ReconcileAsync_SuppressesMissingBlobWhenBlobScanIsIncomplete()
    {
        var id = Guid.NewGuid();
        var completed = CreateRecord(id, ReportStatus.Completed, ScanTime.AddMinutes(-20));
        completed.ContainerName = "reports";
        completed.BlobName = ReportBlobName.For(id);

        var report = await ReconcileAsync(
            [completed],
            [],
            TimeSpan.FromMinutes(15),
            blobComplete: false,
            blobFailure: new ReconciliationScanFailure("BlobEnumeration", "StorageInspection", "RequestFailedException", 503, "ServerBusy"));

        Assert.Multiple(() =>
        {
            Assert.That(report.IsComplete, Is.False);
            Assert.That(report.Findings.Any(item => item.Kind == ReconciliationFindingKind.CompletedBlobMissing), Is.False);
            Assert.That(report.Findings.Any(item => item.Kind == ReconciliationFindingKind.InspectionIncomplete), Is.True);
        });
    }

    [Test]
    public async Task ReconcileAsync_SuppressesOrphanCandidateWhenTableScanIsIncomplete()
    {
        var id = Guid.NewGuid();
        var report = await ReconcileAsync(
            [],
            [Blob(id)],
            TimeSpan.FromMinutes(15),
            tableComplete: false,
            tableFailure: new ReconciliationScanFailure("TableStatusEnumeration", "StorageInspection", "RequestFailedException", 503, "ServerBusy"));

        Assert.Multiple(() =>
        {
            Assert.That(report.IsComplete, Is.False);
            Assert.That(report.Findings.Any(item => item.Kind == ReconciliationFindingKind.OrphanBlobCandidate), Is.False);
            Assert.That(report.Findings.Any(item => item.Kind == ReconciliationFindingKind.InspectionIncomplete), Is.True);
        });
    }

    [Test]
    public async Task ReconcileAsync_ClassifiesCompletedReferenceAndPropertyMismatches()
    {
        var invalidId = Guid.NewGuid();
        var invalid = CreateRecord(invalidId, ReportStatus.Completed, ScanTime.AddMinutes(-20));
        invalid.ContainerName = "reports";
        invalid.BlobName = "reports/not-the-id.csv";

        var mismatchId = Guid.NewGuid();
        var mismatch = CreateRecord(mismatchId, ReportStatus.Completed, ScanTime.AddMinutes(-20));
        mismatch.ContainerName = "reports";
        mismatch.BlobName = ReportBlobName.For(mismatchId);
        mismatch.ContentType = "text/csv; charset=utf-8";
        mismatch.ContentLength = 10;

        var report = await ReconcileAsync(
            [invalid, mismatch],
            [new ReportBlobDescriptor("reports", ReportBlobName.For(mismatchId), "text/plain", 11, ScanTime)],
            TimeSpan.FromMinutes(15));

        Assert.Multiple(() =>
        {
            Assert.That(report.Findings.Any(item => item.Kind == ReconciliationFindingKind.CompletedBlobReferenceInvalid && item.ReportJobId == invalidId), Is.True);
            Assert.That(report.Findings.Any(item => item.Kind == ReconciliationFindingKind.CompletedBlobContentTypeMismatch && item.ReportJobId == mismatchId), Is.True);
            Assert.That(report.Findings.Any(item => item.Kind == ReconciliationFindingKind.CompletedBlobLengthMismatch && item.ReportJobId == mismatchId), Is.True);
        });
    }

    [Test]
    public async Task ReconcileAsync_DistinguishesActiveProcessingBlobFromOtherNonCompletedBlob()
    {
        var active = CreateRecord(Guid.NewGuid(), ReportStatus.Processing, ScanTime.AddMinutes(-1));
        active.ProcessingLeaseExpiresAt = ScanTime.AddMinutes(1);
        var failed = CreateRecord(Guid.NewGuid(), ReportStatus.Failed, ScanTime.AddMinutes(-1));

        var report = await ReconcileAsync(
            [active, failed],
            [Blob(active.Id), Blob(failed.Id)],
            TimeSpan.FromMinutes(15));

        Assert.Multiple(() =>
        {
            Assert.That(report.Findings.Single(item => item.ReportJobId == active.Id).Severity, Is.EqualTo(ReconciliationFindingSeverity.Information));
            Assert.That(report.Findings.Single(item => item.ReportJobId == failed.Id).Severity, Is.EqualTo(ReconciliationFindingSeverity.Warning));
        });
    }

    [Test]
    public async Task ReconcileAsync_ReportsUnknownAndOrphanBlobs()
    {
        var id = Guid.NewGuid();
        var report = await ReconcileAsync(
            [],
            [Blob(id), new ReportBlobDescriptor("reports", "other/file.txt", "text/plain", 1, ScanTime)],
            TimeSpan.FromMinutes(15));

        Assert.Multiple(() =>
        {
            Assert.That(report.Findings.Any(item => item.Kind == ReconciliationFindingKind.OrphanBlobCandidate && item.ReportJobId == id), Is.True);
            Assert.That(report.Findings.Any(item => item.Kind == ReconciliationFindingKind.UnknownBlobName), Is.True);
        });
    }

    [Test]
    public async Task ReconcileAsync_PropagatesCancellation()
    {
        using var source = new CancellationTokenSource();
        source.Cancel();
        var service = CreateService([], []);

        Assert.ThrowsAsync<OperationCanceledException>(() => service.ReconcileAsync(DefaultOptions(), source.Token));
    }

    private static async Task<ReconciliationReport> ReconcileAsync(
        IReadOnlyList<ReportStatusRecord> records,
        IReadOnlyList<ReportBlobDescriptor> blobs,
        TimeSpan pendingAge,
        bool tableComplete = true,
        bool blobComplete = true,
        ReconciliationScanFailure? tableFailure = null,
        ReconciliationScanFailure? blobFailure = null)
    {
        var service = CreateService(records, blobs, tableComplete, blobComplete, tableFailure, blobFailure);
        var options = DefaultOptions();
        options.PendingAgeThreshold = pendingAge;
        return await service.ReconcileAsync(options);
    }

    private static ReportReconciliationService CreateService(
        IReadOnlyList<ReportStatusRecord> records,
        IReadOnlyList<ReportBlobDescriptor> blobs,
        bool tableComplete = true,
        bool blobComplete = true,
        ReconciliationScanFailure? tableFailure = null,
        ReconciliationScanFailure? blobFailure = null)
    {
        return new ReportReconciliationService(
            new FakeStatusScanner(new ReportStatusScanResult(records, [], tableComplete, tableFailure)),
            new FakeBlobInspector(new ReportBlobScanResult(blobs, [], blobComplete, blobFailure)),
            new FixedTimeProvider(ScanTime),
            NullLogger<ReportReconciliationService>.Instance);
    }

    private static ReconciliationOptions DefaultOptions() => new()
    {
        ExpectedContainerName = "reports",
        PendingAgeThreshold = TimeSpan.FromMinutes(15)
    };

    private static ReportStatusRecord CreateRecord(Guid id, ReportStatus status, DateTimeOffset lastUpdatedAt) => new()
    {
        Id = id,
        ReportType = "Sales",
        Status = status,
        CreatedAt = lastUpdatedAt,
        LastUpdatedAt = lastUpdatedAt
    };

    private static ReportBlobDescriptor Blob(Guid id) =>
        new("reports", ReportBlobName.For(id), "text/csv; charset=utf-8", 10, ScanTime);

    private sealed class FakeStatusScanner(ReportStatusScanResult result) : IReportStatusScanner
    {
        public Task<ReportStatusScanResult> EnumerateAsync(CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return Task.FromResult(result);
        }
    }

    private sealed class FakeBlobInspector(ReportBlobScanResult result) : IReportBlobInspector
    {
        public Task<ReportBlobScanResult> EnumerateAsync(CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return Task.FromResult(result);
        }

        public Task<ReportBlobInspectionResult> InspectAsync(string blobName, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var descriptor = result.Blobs.SingleOrDefault(item => item.BlobName == blobName);
            return Task.FromResult(new ReportBlobInspectionResult(descriptor is not null, descriptor, null));
        }
    }

    private sealed class FixedTimeProvider(DateTimeOffset utcNow) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => utcNow;
    }
}

