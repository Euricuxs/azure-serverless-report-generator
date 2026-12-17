using Azure.Storage.Blobs.Models;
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
public sealed class ReportReconciliationIntegrationTests
{
    [SetUp]
    public async Task RequireAzuriteAsync()
    {
        if (!await AzuriteTestSupport.IsBlobServiceAvailableAsync() ||
            !await AzuriteTestSupport.IsTableServiceAvailableAsync())
        {
            Assert.Ignore("Azurite Blob and Table services are required before running reconciliation integration tests.");
        }
    }

    [Test]
    public async Task ReconcileAsync_ReadsAzuriteStateWithoutMutatingStorage()
    {
        var tableName = $"recon{Guid.NewGuid():N}";
        var containerName = $"recon-{Guid.NewGuid():N}";
        var tableClient = AzuriteTestSupport.CreateTableClient(tableName);
        var container = AzuriteTestSupport.CreateBlobContainerClient(containerName);
        var repository = CreateRepository(tableClient, tableName);
        var blobService = new AzureBlobReportStorage(
            AzuriteTestSupport.CreateBlobServiceClient(),
            Options.Create(new ReportStorageOptions
            {
                ConnectionString = AzuriteTestSupport.ConnectionString,
                ContainerName = containerName
            }));
        var scanner = new AzureTableReportStatusScanner(
            tableClient,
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
        var service = new ReportReconciliationService(
            scanner,
            inspector,
            TimeProvider.System,
            NullLogger<ReportReconciliationService>.Instance);

        var oldPendingId = Guid.NewGuid();
        var completedId = Guid.NewGuid();
        var failedId = Guid.NewGuid();
        var orphanId = Guid.NewGuid();
        var now = DateTimeOffset.UtcNow;
        var completedBlobName = ReportBlobName.For(completedId);
        var failedBlobName = ReportBlobName.For(failedId);

        try
        {
            await repository.CreatePendingAsync(new ReportStatusRecord
            {
                Id = oldPendingId,
                ReportType = "Sales",
                Status = ReportStatus.Pending,
                CreatedAt = now.AddMinutes(-20),
                LastUpdatedAt = now.AddMinutes(-20)
            });
            await repository.CreatePendingAsync(new ReportStatusRecord
            {
                Id = completedId,
                ReportType = "Sales",
                Status = ReportStatus.Completed,
                CreatedAt = now.AddMinutes(-20),
                CompletedAt = now.AddMinutes(-19),
                LastUpdatedAt = now.AddMinutes(-19),
                ContainerName = containerName,
                BlobName = completedBlobName,
                ContentType = "text/csv; charset=utf-8",
                ContentLength = 10
            });
            await repository.CreatePendingAsync(new ReportStatusRecord
            {
                Id = failedId,
                ReportType = "Sales",
                Status = ReportStatus.Failed,
                CreatedAt = now.AddMinutes(-20),
                LastUpdatedAt = now.AddMinutes(-19)
            });

            await container.CreateIfNotExistsAsync();
            await container.GetBlobClient(completedBlobName).UploadAsync(
                BinaryData.FromString("0123456789"),
                new BlobUploadOptions
                {
                    HttpHeaders = new BlobHttpHeaders { ContentType = "text/csv; charset=utf-8" }
                });
            await container.GetBlobClient(failedBlobName).UploadAsync(BinaryData.FromString("failed"));
            await container.GetBlobClient(ReportBlobName.For(orphanId)).UploadAsync(BinaryData.FromString("orphan"));
            await container.GetBlobClient("other/readme.txt").UploadAsync(BinaryData.FromString("unknown"));

            var beforeStatus = await repository.GetAsync(completedId);
            var beforeContent = (await container.GetBlobClient(completedBlobName).DownloadContentAsync()).Value.Content.ToString();
            var report = await service.ReconcileAsync(new ReconciliationOptions
            {
                ExpectedContainerName = containerName,
                PendingAgeThreshold = TimeSpan.FromMinutes(15)
            });
            var concurrentReports = await Task.WhenAll(
                service.ReconcileAsync(new ReconciliationOptions { ExpectedContainerName = containerName }),
                service.ReconcileAsync(new ReconciliationOptions { ExpectedContainerName = containerName }));
            var afterStatus = await repository.GetAsync(completedId);
            var afterContent = (await container.GetBlobClient(completedBlobName).DownloadContentAsync()).Value.Content.ToString();

            Assert.Multiple(() =>
            {
                Assert.That(report.IsComplete, Is.True);
                Assert.That(report.Findings.Any(item => item.Kind == ReconciliationFindingKind.PendingMayBeStuck && item.ReportJobId == oldPendingId), Is.True);
                Assert.That(report.Findings.Any(item => item.Kind == ReconciliationFindingKind.NonCompletedReportHasBlob && item.ReportJobId == failedId), Is.True);
                Assert.That(report.Findings.Any(item => item.Kind == ReconciliationFindingKind.OrphanBlobCandidate && item.ReportJobId == orphanId), Is.True);
                Assert.That(report.Findings.Any(item => item.Kind == ReconciliationFindingKind.UnknownBlobName), Is.True);
                Assert.That(concurrentReports.All(item => item.IsComplete), Is.True);
                Assert.That(afterStatus!.Status, Is.EqualTo(beforeStatus!.Status));
                Assert.That(afterStatus.ETag, Is.EqualTo(beforeStatus.ETag));
                Assert.That(afterContent, Is.EqualTo(beforeContent));
            });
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
                TestContext.Error.WriteLine($"Reconciliation integration cleanup failed: {exception.GetType().Name}");
            }
        }
    }

    [Test]
    public async Task ReconcileAsync_ReportsCompletedBlobMissingWithoutChangingStatus()
    {
        var tableName = $"recon{Guid.NewGuid():N}";
        var containerName = $"recon-{Guid.NewGuid():N}";
        var tableClient = AzuriteTestSupport.CreateTableClient(tableName);
        var repository = CreateRepository(tableClient, tableName);
        var scanner = new AzureTableReportStatusScanner(
            tableClient,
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
        var service = new ReportReconciliationService(
            scanner,
            inspector,
            TimeProvider.System,
            NullLogger<ReportReconciliationService>.Instance);
        var id = Guid.NewGuid();
        var now = DateTimeOffset.UtcNow;

        try
        {
            await AzuriteTestSupport.CreateBlobContainerClient(containerName).CreateIfNotExistsAsync();
            await repository.CreatePendingAsync(new ReportStatusRecord
            {
                Id = id,
                ReportType = "Sales",
                Status = ReportStatus.Completed,
                CreatedAt = now.AddMinutes(-20),
                CompletedAt = now.AddMinutes(-19),
                LastUpdatedAt = now.AddMinutes(-19),
                ContainerName = containerName,
                BlobName = ReportBlobName.For(id),
                ContentType = "text/csv; charset=utf-8",
                ContentLength = 1
            });

            var report = await service.ReconcileAsync(new ReconciliationOptions
            {
                ExpectedContainerName = containerName,
                PendingAgeThreshold = TimeSpan.FromMinutes(15)
            });
            var status = await repository.GetAsync(id);

            Assert.Multiple(() =>
            {
                Assert.That(report.Findings.Any(item => item.Kind == ReconciliationFindingKind.CompletedBlobMissing && item.ReportJobId == id), Is.True);
                Assert.That(status!.Status, Is.EqualTo(ReportStatus.Completed));
            });
        }
        finally
        {
            try
            {
                await tableClient.DeleteAsync();
            }
            catch (Exception exception)
            {
                TestContext.Error.WriteLine($"Reconciliation integration cleanup failed: {exception.GetType().Name}");
            }
        }
    }

    private static AzureTableReportStatusRepository CreateRepository(
        Azure.Data.Tables.TableClient tableClient,
        string tableName) => new(
            tableClient,
            Options.Create(new ReportStatusStorageOptions
            {
                ConnectionString = AzuriteTestSupport.ConnectionString,
                TableName = tableName
            }));
}


