using System.Text;
using NUnit.Framework;
using ReportFunctions.Configuration;
using ReportFunctions.Models;
using ReportFunctions.Services;
using Microsoft.Extensions.Options;

namespace ReportFunctions.Tests;

[TestFixture]
[Category("Integration")]
[NonParallelizable]
public sealed class AzureBlobReportStorageIntegrationTests
{
    private string containerName = string.Empty;

    [SetUp]
    public async Task RequireAzuriteAsync()
    {
        if (!await AzuriteTestSupport.IsBlobServiceAvailableAsync())
        {
            Assert.Ignore(
                "Azurite Blob service is unavailable at 127.0.0.1:10000. Start it with " +
                "docker compose -f infrastructure/docker-compose.yml up -d before running Integration tests.");
        }

        containerName = $"phase23-{Guid.NewGuid():N}";
    }

    [Test]
    public async Task StoreAsync_CreatesContainerUploadsExactBytesAndSetsContentType()
    {
        var storage = CreateStorage();
        var report = CreateSalesReport();
        Exception? testException = null;

        try
        {
            var job = CreateJob();
            var reference = await storage.StoreAsync(job, report);
            var blob = AzuriteTestSupport.CreateBlobContainerClient(containerName).GetBlobClient(reference.BlobName);
            var properties = await blob.GetPropertiesAsync();
            var download = await blob.DownloadContentAsync();

            Assert.Multiple(() =>
            {
                Assert.That(reference.ContainerName, Is.EqualTo(containerName));
                Assert.That(reference.BlobName, Is.EqualTo($"reports/{job.Id:N}.csv"));
                Assert.That(reference.ContentType, Is.EqualTo(report.ContentType));
                Assert.That(reference.ContentLength, Is.EqualTo(report.Content.LongLength));
                Assert.That(reference.BlobUri.Query, Is.EqualTo(string.Empty));
                Assert.That(reference.BlobUri.Fragment, Is.EqualTo(string.Empty));
                Assert.That(properties.Value.ContentType, Is.EqualTo(report.ContentType));
                Assert.That(download.Value.Content.ToArray(), Is.EqualTo(report.Content));
                Assert.That(download.Value.Content.ToArray().Take(3), Is.Not.EqualTo(new byte[] { 0xEF, 0xBB, 0xBF }));
            });
        }
        catch (Exception exception)
        {
            testException = exception;
            throw;
        }
        finally
        {
            await AssertCleanupAsync(testException);
        }
    }

    [Test]
    public async Task StoreAsync_ReuploadForSameJobOverwritesExistingBlobWithoutCreatingAnotherBlob()
    {
        var storage = CreateStorage();
        var job = CreateJob();
        var first = new GeneratedReport("report.csv", ReportCsvGenerator.CsvContentType, Encoding.UTF8.GetBytes("first\r\n"));
        var second = new GeneratedReport("report.csv", ReportCsvGenerator.CsvContentType, Encoding.UTF8.GetBytes("second\r\n"));
        Exception? testException = null;

        try
        {
            var firstReference = await storage.StoreAsync(job, first);
            var secondReference = await storage.StoreAsync(job, second);
            var container = AzuriteTestSupport.CreateBlobContainerClient(containerName);
            var blob = container.GetBlobClient(secondReference.BlobName);
            var download = await blob.DownloadContentAsync();
            var blobs = new List<string>();
            await foreach (var item in container.GetBlobsAsync())
            {
                blobs.Add(item.Name);
            }

            Assert.Multiple(() =>
            {
                Assert.That(secondReference.BlobName, Is.EqualTo(firstReference.BlobName));
                Assert.That(download.Value.Content.ToArray(), Is.EqualTo(second.Content));
                Assert.That(blobs, Is.EqualTo(new[] { firstReference.BlobName }));
            });
        }
        catch (Exception exception)
        {
            testException = exception;
            throw;
        }
        finally
        {
            await AssertCleanupAsync(testException);
        }
    }

    [Test]
    public async Task DownloadAsync_StreamsExactBytesAndPreservesBlobMetadata()
    {
        var storage = CreateStorage();
        var job = CreateJob();
        var report = CreateSalesReport();
        Exception? testException = null;

        try
        {
            var reference = await storage.StoreAsync(job, report);
            var download = await storage.DownloadAsync(
                new ReportStorageLocation(reference.ContainerName, reference.BlobName));

            await using (download.Content)
            using (var reader = new MemoryStream())
            {
                await download.Content.CopyToAsync(reader);

                Assert.Multiple(() =>
                {
                    Assert.That(reader.ToArray(), Is.EqualTo(report.Content));
                    Assert.That(download.ContentType, Is.EqualTo(report.ContentType));
                    Assert.That(download.ContentLength, Is.EqualTo(report.Content.LongLength));
                });
            }
        }
        catch (Exception exception)
        {
            testException = exception;
            throw;
        }
        finally
        {
            await AssertCleanupAsync(testException);
        }
    }

    [Test]
    public async Task DownloadAsync_MissingBlobThrowsWithoutCreatingContainer()
    {
        var storage = CreateStorage();
        Exception? testException = null;

        try
        {
            Assert.ThrowsAsync<ReportBlobNotFoundException>(() => storage.DownloadAsync(
                new ReportStorageLocation(containerName, "reports/missing.csv")));
            Assert.That((await AzuriteTestSupport.CreateBlobContainerClient(containerName).ExistsAsync()).Value, Is.False);
        }
        catch (Exception exception)
        {
            testException = exception;
            throw;
        }
        finally
        {
            await AssertCleanupAsync(testException);
        }
    }
    private AzureBlobReportStorage CreateStorage() => new(
        AzuriteTestSupport.CreateBlobServiceClient(),
        Options.Create(new ReportStorageOptions
        {
            ConnectionString = AzuriteTestSupport.ConnectionString,
            ContainerName = containerName
        }));

    private async Task AssertCleanupAsync(Exception? testException)
    {
        var cleanupException = await AzuriteTestSupport.TryDeleteBlobContainerAsync(containerName);

        if (cleanupException is not null && testException is null)
        {
            Assert.Fail($"Failed to clean up Blob container '{containerName}': {cleanupException.Message}");
        }

        if (cleanupException is not null)
        {
            TestContext.Error.WriteLine($"Failed to clean up Blob container '{containerName}' after test failure: {cleanupException}");
        }
    }

    private static ReportJob CreateJob() => new()
    {
        Id = Guid.Parse("11111111-1111-1111-1111-111111111111"),
        ReportType = "Sales",
        Status = ReportJobStatus.Pending,
        CreatedAt = DateTimeOffset.UtcNow
    };

    private static GeneratedReport CreateSalesReport() => new(
        "report.csv",
        ReportCsvGenerator.CsvContentType,
        Encoding.UTF8.GetBytes("OrderId,Customer\r\nSO-1,Café\r\n"));
}
