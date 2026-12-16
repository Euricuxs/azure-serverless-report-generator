using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NUnit.Framework;
using ReportFunctions.Configuration;
using ReportFunctions.Functions;
using ReportFunctions.Models;
using ReportFunctions.Services;

namespace ReportFunctions.Tests;

[TestFixture]
[Category("Integration")]
[NonParallelizable]
public sealed class ReportReliabilityIntegrationTests
{
    [SetUp]
    public async Task RequireAzuriteAsync()
    {
        if (!await AzuriteTestSupport.IsQueueServiceAvailableAsync() ||
            !await AzuriteTestSupport.IsBlobServiceAvailableAsync() ||
            !await AzuriteTestSupport.IsTableServiceAvailableAsync())
        {
            Assert.Ignore("Azurite Queue, Blob, and Table services are required before running Integration tests.");
        }
    }

    [Test]
    public async Task QueueTrigger_RetriesAfterBlobSuccessAndCompletionFailure_UsingSameBlob()
    {
        var tableName = $"reliability{Guid.NewGuid():N}";
        var containerName = $"reliability-{Guid.NewGuid():N}";
        var tableClient = AzuriteTestSupport.CreateTableClient(tableName);
        var statusRepository = new AzureTableReportStatusRepository(
            tableClient,
            Options.Create(new ReportStatusStorageOptions
            {
                ConnectionString = AzuriteTestSupport.ConnectionString,
                TableName = tableName
            }));
        var storage = new AzureBlobReportStorage(
            AzuriteTestSupport.CreateBlobServiceClient(),
            Options.Create(new ReportStorageOptions
            {
                ConnectionString = AzuriteTestSupport.ConnectionString,
                ContainerName = containerName
            }));
        var repository = new FailOnceCompletionRepository(statusRepository);
        var function = new ReportJobQueueTriggerFunction(
            new ReportCsvGenerator([new SalesReportDataProvider()], new CsvSerializer()),
            storage,
            repository,
            NullLogger<ReportJobQueueTriggerFunction>.Instance);
        var reportJob = CreateJob();

        try
        {
            await statusRepository.CreatePendingAsync(new ReportStatusRecord
            {
                Id = reportJob.Id,
                ReportType = reportJob.ReportType,
                Status = ReportStatus.Pending,
                CreatedAt = reportJob.CreatedAt,
                LastUpdatedAt = reportJob.CreatedAt
            });

            Assert.ThrowsAsync<InvalidOperationException>(() =>
                function.Run(ReportJobJsonSerializer.Serialize(reportJob), CancellationToken.None));

            var blob = AzuriteTestSupport.CreateBlobContainerClient(containerName).GetBlobClient(ReportBlobName.For(reportJob));
            Assert.That((await blob.ExistsAsync()).Value, Is.True);
            Assert.That((await statusRepository.GetAsync(reportJob.Id))!.Status, Is.EqualTo(ReportStatus.Processing));

            await function.Run(ReportJobJsonSerializer.Serialize(reportJob), CancellationToken.None);

            var final = await statusRepository.GetAsync(reportJob.Id);
            Assert.Multiple(() =>
            {
                Assert.That(repository.CompletionFailureCount, Is.EqualTo(1));
                Assert.That(final!.Status, Is.EqualTo(ReportStatus.Completed));
                Assert.That(final.BlobName, Is.EqualTo(ReportBlobName.For(reportJob)));
            });
            Assert.That((await blob.ExistsAsync()).Value, Is.True);
        }
        finally
        {
            try
            {
                await AzuriteTestSupport.TryDeleteBlobContainerAsync(containerName);
                await tableClient.DeleteAsync();
            }
            catch (Exception exception)
            {
                TestContext.Error.WriteLine($"Reliability test cleanup failed: {exception}");
            }
        }
    }

    [Test]
    public async Task PoisonAfterCompletionFailure_MarksFailedAndLeavesBlobInaccessibleThroughStatus()
    {
        var tableName = $"reliability{Guid.NewGuid():N}";
        var containerName = $"reliability-{Guid.NewGuid():N}";
        var tableClient = AzuriteTestSupport.CreateTableClient(tableName);
        var statusRepository = new AzureTableReportStatusRepository(
            tableClient,
            Options.Create(new ReportStatusStorageOptions
            {
                ConnectionString = AzuriteTestSupport.ConnectionString,
                TableName = tableName
            }));
        var storage = new AzureBlobReportStorage(
            AzuriteTestSupport.CreateBlobServiceClient(),
            Options.Create(new ReportStorageOptions
            {
                ConnectionString = AzuriteTestSupport.ConnectionString,
                ContainerName = containerName
            }));
        var repository = new AlwaysFailCompletionRepository(statusRepository);
        var function = new ReportJobQueueTriggerFunction(
            new ReportCsvGenerator([new SalesReportDataProvider()], new CsvSerializer()),
            storage,
            repository,
            NullLogger<ReportJobQueueTriggerFunction>.Instance);
        var reportJob = CreateJob();

        try
        {
            await statusRepository.CreatePendingAsync(new ReportStatusRecord
            {
                Id = reportJob.Id,
                ReportType = reportJob.ReportType,
                Status = ReportStatus.Pending,
                CreatedAt = reportJob.CreatedAt,
                LastUpdatedAt = reportJob.CreatedAt
            });

            Assert.ThrowsAsync<InvalidOperationException>(() =>
                function.Run(ReportJobJsonSerializer.Serialize(reportJob), CancellationToken.None));

            var blob = AzuriteTestSupport.CreateBlobContainerClient(containerName).GetBlobClient(ReportBlobName.For(reportJob));
            Assert.That((await blob.ExistsAsync()).Value, Is.True);

            var poison = await statusRepository.TryMarkPoisonFailedAsync(
                reportJob.Id,
                "ProcessingFailed",
                "The report exceeded the configured queue retry limit.",
                DateTimeOffset.UtcNow.AddMinutes(1));
            var final = await statusRepository.GetAsync(reportJob.Id);

            Assert.Multiple(() =>
            {
                Assert.That(poison.Outcome, Is.EqualTo(ReportPoisonTransitionOutcome.MarkedFailed));
                Assert.That(final!.Status, Is.EqualTo(ReportStatus.Failed));
                Assert.That(final.BlobName, Is.Null);
            });
            Assert.That((await blob.ExistsAsync()).Value, Is.True);
        }
        finally
        {
            try
            {
                await AzuriteTestSupport.TryDeleteBlobContainerAsync(containerName);
                await tableClient.DeleteAsync();
            }
            catch (Exception exception)
            {
                TestContext.Error.WriteLine($"Reliability test cleanup failed: {exception}");
            }
        }
    }

    private static ReportJob CreateJob() => new()
    {
        Id = Guid.NewGuid(),
        ReportType = "Sales",
        Status = ReportJobStatus.Pending,
        CreatedAt = DateTimeOffset.UtcNow
    };

    private sealed class FailOnceCompletionRepository : DelegatingStatusRepository
    {
        private int claimCount;
        private int completionFailureCount;
        public int CompletionFailureCount => completionFailureCount;

        public FailOnceCompletionRepository(IReportStatusRepository inner)
            : base(inner)
        {
        }

        public override Task<ReportStatusClaimResult> TryClaimProcessingAsync(Guid reportId, string leaseId, DateTimeOffset now, TimeSpan leaseDuration, CancellationToken cancellationToken = default)
        {
            var claimNumber = Interlocked.Increment(ref claimCount);
            var claimTime = claimNumber == 1 ? now : now.AddMinutes(1);
            return Inner.TryClaimProcessingAsync(reportId, leaseId, claimTime, leaseDuration, cancellationToken);
        }

        public override async Task MarkCompletedAsync(Guid reportId, string leaseId, ReportStorageReference storageReference, DateTimeOffset completedAt, CancellationToken cancellationToken = default)
        {
            if (Interlocked.CompareExchange(ref completionFailureCount, 1, 0) == 0)
            {
                throw new InvalidOperationException("Injected completion persistence failure.");
            }

            await Inner.MarkCompletedAsync(reportId, leaseId, storageReference, completedAt, cancellationToken);
        }
    }

    private sealed class AlwaysFailCompletionRepository : DelegatingStatusRepository
    {
        public AlwaysFailCompletionRepository(IReportStatusRepository inner)
            : base(inner)
        {
        }

        public override Task MarkCompletedAsync(Guid reportId, string leaseId, ReportStorageReference storageReference, DateTimeOffset completedAt, CancellationToken cancellationToken = default) =>
            throw new InvalidOperationException("Injected completion persistence failure.");
    }

    private abstract class DelegatingStatusRepository : IReportStatusRepository
    {
        protected DelegatingStatusRepository(IReportStatusRepository inner) => Inner = inner;

        protected IReportStatusRepository Inner { get; }

        public Task CreatePendingAsync(ReportStatusRecord record, CancellationToken cancellationToken = default) => Inner.CreatePendingAsync(record, cancellationToken);
        public Task<ReportStatusRecord?> GetAsync(Guid reportId, CancellationToken cancellationToken = default) => Inner.GetAsync(reportId, cancellationToken);
        public Task<ReportStatusRecord?> GetOwnedAsync(Guid reportId, string ownerId, CancellationToken cancellationToken = default) => Inner.GetOwnedAsync(reportId, ownerId, cancellationToken);
        public virtual Task<ReportStatusClaimResult> TryClaimProcessingAsync(Guid reportId, string leaseId, DateTimeOffset now, TimeSpan leaseDuration, CancellationToken cancellationToken = default) => Inner.TryClaimProcessingAsync(reportId, leaseId, now, leaseDuration, cancellationToken);
        public Task MarkSubmissionFailedAsync(Guid reportId, string failureCode, CancellationToken cancellationToken = default) => Inner.MarkSubmissionFailedAsync(reportId, failureCode, cancellationToken);
        public virtual Task MarkCompletedAsync(Guid reportId, string leaseId, ReportStorageReference storageReference, DateTimeOffset completedAt, CancellationToken cancellationToken = default) => Inner.MarkCompletedAsync(reportId, leaseId, storageReference, completedAt, cancellationToken);
        public Task<ReportPoisonTransitionResult> TryMarkPoisonFailedAsync(Guid reportId, string failureCode, string? failureMessage, DateTimeOffset now, CancellationToken cancellationToken = default) => Inner.TryMarkPoisonFailedAsync(reportId, failureCode, failureMessage, now, cancellationToken);
        public Task MarkFailedAsync(Guid reportId, string failureCode, string? failureMessage = null, CancellationToken cancellationToken = default) => Inner.MarkFailedAsync(reportId, failureCode, failureMessage, cancellationToken);
    }
}