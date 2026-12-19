using System.Runtime.CompilerServices;
using Azure.Data.Tables;
using Azure.Storage.Blobs;
using Azure.Storage.Blobs.Models;
using Azure.Storage.Queues;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NUnit.Framework;
using ReportFunctions.Configuration;
using ReportFunctions.Models;
using ReportFunctions.Services;

namespace ReportFunctions.Tests;

[TestFixture]
[Category("Integration")]
[NonParallelizable]
public sealed class ReportReconciliationScannerIntegrationTests
{
    [SetUp]
    public async Task RequireAzuriteAsync()
    {
        if (!await AzuriteTestSupport.IsQueueServiceAvailableAsync() ||
            !await AzuriteTestSupport.IsBlobServiceAvailableAsync() ||
            !await AzuriteTestSupport.IsTableServiceAvailableAsync())
        {
            Assert.Ignore("Azurite Queue, Blob, and Table services are required for reconciliation scanner integration tests.");
        }
    }

    [Test]
    public async Task ConcreteScanners_FollowTableAndBlobContinuationPages()
    {
        var tableName = $"scan{Guid.NewGuid():N}";
        var containerName = $"scan-{Guid.NewGuid():N}";
        var table = AzuriteTestSupport.CreateTableClient(tableName);
        var container = AzuriteTestSupport.CreateBlobContainerClient(containerName);

        try
        {
            var repository = CreateRepository(table, tableName);
            await container.CreateIfNotExistsAsync();
            for (var index = 0; index < 5; index++)
            {
                var id = Guid.NewGuid();
                await repository.CreatePendingAsync(new ReportStatusRecord
                {
                    Id = id,
                    ReportType = "Sales",
                    Status = ReportStatus.Pending,
                    CreatedAt = DateTimeOffset.UtcNow,
                    LastUpdatedAt = DateTimeOffset.UtcNow
                });
                await container.GetBlobClient(ReportBlobName.For(id)).UploadAsync(
                    BinaryData.FromString($"blob-{index}"));
            }

            var scanner = new AzureTableReportStatusScanner(
                table,
                Options.Create(new ReportStatusStorageOptions
                {
                    ConnectionString = AzuriteTestSupport.ConnectionString,
                    TableName = tableName
                }),
                pageSizeHint: 2,
                entitySource: null);
            var inspector = new AzureBlobReportInspector(
                AzuriteTestSupport.CreateBlobServiceClient(),
                Options.Create(new ReportStorageOptions
                {
                    ConnectionString = AzuriteTestSupport.ConnectionString,
                    ContainerName = containerName
                }),
                pageSizeHint: 2,
                blobSource: null);

            var statusScan = await scanner.EnumerateAsync();
            var blobScan = await inspector.EnumerateAsync();

            Assert.Multiple(() =>
            {
                Assert.That(statusScan.IsComplete, Is.True);
                Assert.That(statusScan.Records, Has.Count.EqualTo(5));
                Assert.That(statusScan.Findings, Is.Empty);
                Assert.That(blobScan.IsComplete, Is.True);
                Assert.That(blobScan.Blobs, Has.Count.EqualTo(5));
                Assert.That(blobScan.Failure, Is.Null);
            });
        }
        finally
        {
            await CleanupAsync(table, container);
        }
    }

    [Test]
    public async Task ConcreteTableScanner_MalformedEntityMakesScanIncompleteButPreservesValidRecords()
    {
        var tableName = $"scan{Guid.NewGuid():N}";
        var table = AzuriteTestSupport.CreateTableClient(tableName);

        try
        {
            await table.CreateIfNotExistsAsync();
            var validId = Guid.NewGuid();
            await table.AddEntityAsync(CreateEntity(validId, ReportStatus.Pending));
            await table.AddEntityAsync(new TableEntity(
                AzureTableReportStatusRepository.PartitionKeyValue,
                Guid.NewGuid().ToString("N"))
            {
                ["ReportType"] = "Sales",
                ["CreatedAt"] = DateTimeOffset.UtcNow,
                ["LastUpdatedAt"] = DateTimeOffset.UtcNow
            });

            var scanner = new AzureTableReportStatusScanner(
                table,
                Options.Create(new ReportStatusStorageOptions
                {
                    ConnectionString = AzuriteTestSupport.ConnectionString,
                    TableName = tableName
                }),
                pageSizeHint: 1,
                entitySource: null);

            var result = await scanner.EnumerateAsync();

            Assert.Multiple(() =>
            {
                Assert.That(result.IsComplete, Is.False);
                Assert.That(result.Records.Select(item => item.Id), Does.Contain(validId));
                Assert.That(result.Findings.Count(item => item.Kind == ReconciliationFindingKind.StatusRecordUnreadable), Is.EqualTo(1));
                Assert.That(result.Failure, Is.Null);
            });
        }
        finally
        {
            try
            {
                await table.DeleteAsync();
            }
            catch (Exception exception)
            {
                TestContext.Error.WriteLine($"Malformed-entity cleanup failed: {exception}");
            }
        }
    }

    [Test]
    public async Task ConcreteScanners_PreservePartialResultsAndMarkEnumerationIncomplete()
    {
        var tableName = $"scan{Guid.NewGuid():N}";
        var containerName = $"scan-{Guid.NewGuid():N}";
        var table = AzuriteTestSupport.CreateTableClient(tableName);
        var container = AzuriteTestSupport.CreateBlobContainerClient(containerName);
        var validId = Guid.NewGuid();
        var validBlobName = ReportBlobName.For(validId);

        try
        {
            await table.CreateIfNotExistsAsync();
            await container.CreateIfNotExistsAsync();
            await container.GetBlobClient(validBlobName).UploadAsync(
                BinaryData.FromString("partial-blob"),
                overwrite: true);
            var tableEntity = CreateEntity(validId, ReportStatus.Completed);
            var scanner = new AzureTableReportStatusScanner(
                table,
                Options.Create(new ReportStatusStorageOptions
                {
                    ConnectionString = AzuriteTestSupport.ConnectionString,
                    TableName = tableName
                }),
                pageSizeHint: null,
                entitySource: _ => EnumerateTableThenFailAsync(tableEntity));
            var inspector = new AzureBlobReportInspector(
                AzuriteTestSupport.CreateBlobServiceClient(),
                Options.Create(new ReportStorageOptions
                {
                    ConnectionString = AzuriteTestSupport.ConnectionString,
                    ContainerName = containerName
                }),
                pageSizeHint: null,
                blobSource: _ => EnumerateBlobThenFailAsync(container, validBlobName));

            var statusScan = await scanner.EnumerateAsync();
            var blobScan = await inspector.EnumerateAsync();

            Assert.Multiple(() =>
            {
                Assert.That(statusScan.IsComplete, Is.False);
                Assert.That(statusScan.Records.Select(item => item.Id), Does.Contain(validId));
                Assert.That(statusScan.Failure, Is.Not.Null);
                Assert.That(blobScan.IsComplete, Is.False);
                Assert.That(blobScan.Blobs.Select(item => item.BlobName), Does.Contain(validBlobName));
                Assert.That(blobScan.Failure, Is.Not.Null);
            });

            var service = new ReportReconciliationService(
                new FixedStatusScanner(statusScan),
                new FixedBlobInspector(blobScan),
                TimeProvider.System,
                NullLogger<ReportReconciliationService>.Instance);
            var report = await service.ReconcileAsync(new ReconciliationOptions
            {
                ExpectedContainerName = containerName,
                PendingAgeThreshold = TimeSpan.FromMinutes(15)
            });

            Assert.Multiple(() =>
            {
                Assert.That(report.IsComplete, Is.False);
                Assert.That(report.Findings.Any(item => item.Kind == ReconciliationFindingKind.InspectionIncomplete), Is.True);
                Assert.That(report.Findings.Any(item => item.Kind == ReconciliationFindingKind.CompletedBlobMissing), Is.False);
                Assert.That(report.Findings.Any(item => item.Kind == ReconciliationFindingKind.OrphanBlobCandidate), Is.False);
            });
        }
        finally
        {
            await CleanupAsync(table, container);
        }
    }

    [Test]
    public async Task ConcreteScanners_PropagateCancellation()
    {
        var tableName = $"scan{Guid.NewGuid():N}";
        var containerName = $"scan-{Guid.NewGuid():N}";
        var table = AzuriteTestSupport.CreateTableClient(tableName);
        var container = AzuriteTestSupport.CreateBlobContainerClient(containerName);
        await table.CreateIfNotExistsAsync();
        await container.CreateIfNotExistsAsync();

        try
        {
            var scanner = new AzureTableReportStatusScanner(
                table,
                Options.Create(new ReportStatusStorageOptions
                {
                    ConnectionString = AzuriteTestSupport.ConnectionString,
                    TableName = tableName
                }),
                pageSizeHint: null,
                entitySource: CancellationSourceAsync);
            var inspector = new AzureBlobReportInspector(
                AzuriteTestSupport.CreateBlobServiceClient(),
                Options.Create(new ReportStorageOptions
                {
                    ConnectionString = AzuriteTestSupport.ConnectionString,
                    ContainerName = containerName
                }),
                pageSizeHint: null,
                blobSource: CancellationBlobSourceAsync);
            var source = new CancellationTokenSource();
            source.Cancel();

            Assert.Multiple(() =>
            {
                Assert.That(
                    Assert.ThrowsAsync<OperationCanceledException>(() => scanner.EnumerateAsync(source.Token)),
                    Is.Not.Null);
                Assert.That(
                    Assert.ThrowsAsync<OperationCanceledException>(() => inspector.EnumerateAsync(source.Token)),
                    Is.Not.Null);
            });
        }
        finally
        {
            await CleanupAsync(table, container);
        }
    }

    [Test]
    public async Task Reconciliation_DoesNotMutateAnAzuriteQueueMessage()
    {
        var queueName = $"recon{Guid.NewGuid():N}";
        var tableName = $"scan{Guid.NewGuid():N}";
        var containerName = $"scan-{Guid.NewGuid():N}";
        var queue = AzuriteTestSupport.CreateQueueClient(queueName, QueueMessageEncoding.Base64);
        var table = AzuriteTestSupport.CreateTableClient(tableName);
        var container = AzuriteTestSupport.CreateBlobContainerClient(containerName);
        const string sentinel = "reconciliation-must-not-mutate-this-message";

        try
        {
            await queue.CreateIfNotExistsAsync();
            await queue.SendMessageAsync(sentinel);
            await table.CreateIfNotExistsAsync();
            await container.CreateIfNotExistsAsync();

            var before = (await queue.PeekMessagesAsync(maxMessages: 32)).Value
                .Single(message => message.MessageText == sentinel);
            var report = await CreateService(tableName, containerName).ReconcileAsync(new ReconciliationOptions
            {
                ExpectedContainerName = containerName,
                PendingAgeThreshold = TimeSpan.FromMinutes(15)
            });
            var after = (await queue.PeekMessagesAsync(maxMessages: 32)).Value
                .Single(message => message.MessageText == sentinel);

            Assert.Multiple(() =>
            {
                Assert.That(report.IsComplete, Is.True);
                Assert.That(after.MessageText, Is.EqualTo(before.MessageText));
                Assert.That(after.MessageId, Is.EqualTo(before.MessageId));
                Assert.That(after.DequeueCount, Is.EqualTo(before.DequeueCount));
            });
        }
        finally
        {
            try
            {
                await queue.DeleteIfExistsAsync();
                await table.DeleteAsync();
                await container.DeleteIfExistsAsync();
            }
            catch (Exception exception)
            {
                TestContext.Error.WriteLine($"Queue immutability cleanup failed: {exception}");
            }
        }
    }

    private static ReportReconciliationService CreateService(string tableName, string containerName)
    {
        var scanner = new AzureTableReportStatusScanner(
            AzuriteTestSupport.CreateTableClient(tableName),
            Options.Create(new ReportStatusStorageOptions
            {
                ConnectionString = AzuriteTestSupport.ConnectionString,
                TableName = tableName
            }));
        var inspector = new AzureBlobReportInspector(
            AzuriteTestSupport.CreateBlobServiceClient(),
            Options.Create(new ReportStorageOptions
            {
                ConnectionString = AzuriteTestSupport.ConnectionString,
                ContainerName = containerName
            }));
        return new ReportReconciliationService(
            scanner,
            inspector,
            TimeProvider.System,
            NullLogger<ReportReconciliationService>.Instance);
    }

    private static AzureTableReportStatusRepository CreateRepository(TableClient table, string tableName) =>
        new(
            table,
            Options.Create(new ReportStatusStorageOptions
            {
                ConnectionString = AzuriteTestSupport.ConnectionString,
                TableName = tableName
            }));

    private static TableEntity CreateEntity(Guid id, ReportStatus status) => new(
        AzureTableReportStatusRepository.PartitionKeyValue,
        id.ToString("N"))
    {
        ["ReportType"] = "Sales",
        ["Status"] = status.ToString(),
        ["CreatedAt"] = DateTimeOffset.UtcNow,
        ["LastUpdatedAt"] = DateTimeOffset.UtcNow,
        ["AttemptCount"] = 0
    };

    private static async IAsyncEnumerable<TableEntity> EnumerateTableThenFailAsync(
        TableEntity entity,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        yield return entity;
        await Task.Yield();
        throw new InvalidOperationException("Injected table enumeration failure.");
    }

    private static async IAsyncEnumerable<BlobItem> EnumerateBlobThenFailAsync(
        BlobContainerClient container,
        string blobName,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        await foreach (var item in container.GetBlobsAsync(
            prefix: blobName,
            cancellationToken: cancellationToken).WithCancellation(cancellationToken))
        {
            yield return item;
            break;
        }

        await Task.Yield();
        cancellationToken.ThrowIfCancellationRequested();
        throw new InvalidOperationException("Injected Blob enumeration failure.");
    }

    private static async IAsyncEnumerable<BlobItem> CancellationBlobSourceAsync(
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        await Task.Yield();
        yield break;
    }

    private static async IAsyncEnumerable<TableEntity> CancellationSourceAsync(
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        await Task.Yield();
        yield break;
    }

    private static async Task CleanupAsync(TableClient table, Azure.Storage.Blobs.BlobContainerClient container)
    {
        try
        {
            await table.DeleteAsync();
            await container.DeleteIfExistsAsync();
        }
        catch (Exception exception)
        {
            TestContext.Error.WriteLine($"Scanner integration cleanup failed: {exception}");
        }
    }

    private sealed class FixedStatusScanner(ReportStatusScanResult result) : IReportStatusScanner
    {
        public Task<ReportStatusScanResult> EnumerateAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(result);
    }

    private sealed class FixedBlobInspector(ReportBlobScanResult result) : IReportBlobInspector
    {
        public Task<ReportBlobScanResult> EnumerateAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(result);

        public Task<ReportBlobInspectionResult> InspectAsync(string blobName, CancellationToken cancellationToken = default) =>
            Task.FromResult(new ReportBlobInspectionResult(false, null, null));
    }
}





