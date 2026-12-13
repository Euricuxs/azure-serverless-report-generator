using System.Net;
using System.Net.Http.Headers;
using System.Text;
using Azure.Storage.Blobs.Models;
using Microsoft.Extensions.Options;
using NUnit.Framework;
using ReportFunctions.Configuration;
using ReportFunctions.Models;
using ReportFunctions.Services;

namespace ReportFunctions.Tests;

[TestFixture]
[Category("Integration")]
[NonParallelizable]
public sealed class ReportDownloadIntegrationTests
{
    [SetUp]
    public async Task RequireAzuriteAsync()
    {
        if (!await AzuriteTestSupport.IsBlobServiceAvailableAsync() ||
            !await AzuriteTestSupport.IsTableServiceAvailableAsync())
        {
            Assert.Ignore(
                "Azurite Blob and Table services are required at 127.0.0.1:10000 and 127.0.0.1:10002. Start them with " +
                "docker compose -f infrastructure/docker-compose.yml up -d before running Integration tests.");
        }
    }

    [Test]
    public async Task FunctionsHost_DownloadsCompletedCsvWithExpectedHeadersAndContent()
    {
        var port = GetAvailablePort();
        var containerName = $"phase25-download-{Guid.NewGuid():N}";
        await using var host = await FunctionsHostProcess.StartAsync(port, containerName);
        Exception? testException = null;
        var reportId = Guid.NewGuid();
        var csv = Encoding.UTF8.GetBytes("OrderId,Customer\r\nSO-1,Café\r\n");

        try
        {
            var blobName = $"reports/{reportId:N}.csv";
            var container = AzuriteTestSupport.CreateBlobContainerClient(containerName);
            await container.CreateIfNotExistsAsync();
            var blob = container.GetBlobClient(blobName);
            await using (var content = new MemoryStream(csv))
            {
                await blob.UploadAsync(
                    content,
                    new BlobUploadOptions
                    {
                        HttpHeaders = new BlobHttpHeaders
                        {
                            ContentType = ReportCsvGenerator.CsvContentType
                        }
                    });
            }

            var repository = CreateRepository(host.StatusTableName);
            var now = DateTimeOffset.UtcNow;
            await repository.CreatePendingAsync(new ReportStatusRecord
            {
                Id = reportId,
                ReportType = "Sales",
                Status = ReportStatus.Completed,
                CreatedAt = now.AddMinutes(-1),
                LastUpdatedAt = now,
                CompletedAt = now,
                ContainerName = containerName,
                BlobName = blobName,
                FileName = $"report-{reportId:N}.csv",
                ContentType = ReportCsvGenerator.CsvContentType,
                ContentLength = csv.LongLength,
                OwnerId = "user-a"
            });

            using var client = new HttpClient();
            using var request = new HttpRequestMessage(HttpMethod.Get,
                $"http://127.0.0.1:{port}/api/reports/{reportId:N}/download");
            request.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", AuthenticationTestSupport.CreateToken("user-a"));
            using var response = await client.SendAsync(request);
            var responseBytes = await response.Content.ReadAsByteArrayAsync();
            var finalStatus = await repository.GetAsync(reportId);

            Assert.Multiple(() =>
            {
                Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.OK));
                Assert.That(response.Content.Headers.ContentType?.ToString(), Is.EqualTo(ReportCsvGenerator.CsvContentType));
                Assert.That(response.Content.Headers.ContentLength, Is.EqualTo(csv.LongLength));
                Assert.That(response.Content.Headers.ContentDisposition, Is.Not.Null);
                Assert.That(response.Content.Headers.ContentDisposition!.DispositionType, Is.EqualTo("attachment"));
                Assert.That(response.Content.Headers.ContentDisposition.FileName, Is.EqualTo($"report-{reportId:N}.csv"));
                Assert.That(responseBytes, Is.EqualTo(csv));
                Assert.That(finalStatus!.Status, Is.EqualTo(ReportStatus.Completed));
                Assert.That(finalStatus.CompletedAt, Is.EqualTo(now).Within(TimeSpan.FromMilliseconds(1)));
                Assert.That(finalStatus.AttemptCount, Is.EqualTo(0));
            });
        }
        catch (Exception exception)
        {
            testException = exception;
            throw;
        }
        finally
        {
            await AssertCleanupAsync(containerName, host.StatusTableName, testException);
        }
    }

    [Test]
    public async Task FunctionsHost_ReturnsExpectedSafeErrorsForUnknownNonCompletedAndMissingReports()
    {
        var port = GetAvailablePort();
        var containerName = $"phase25-errors-{Guid.NewGuid():N}";
        await using var host = await FunctionsHostProcess.StartAsync(port, containerName);
        Exception? testException = null;

        try
        {
            var repository = CreateRepository(host.StatusTableName);
            var pendingId = Guid.NewGuid();
            var failedId = Guid.NewGuid();
            var missingBlobId = Guid.NewGuid();
            var now = DateTimeOffset.UtcNow;
            await repository.CreatePendingAsync(new ReportStatusRecord
            {
                Id = pendingId,
                ReportType = "Sales",
                Status = ReportStatus.Pending,
                CreatedAt = now,
                OwnerId = "user-a",
                LastUpdatedAt = now
            });
            await repository.CreatePendingAsync(new ReportStatusRecord
            {
                Id = failedId,
                ReportType = "Sales",
                Status = ReportStatus.Failed,
                CreatedAt = now,
                LastUpdatedAt = now,
                FailureCode = "ProcessingFailed",
                OwnerId = "user-a"
            });
            await repository.CreatePendingAsync(new ReportStatusRecord
            {
                Id = missingBlobId,
                ReportType = "Sales",
                Status = ReportStatus.Completed,
                CreatedAt = now,
                LastUpdatedAt = now,
                CompletedAt = now,
                ContainerName = containerName,
                BlobName = $"reports/{missingBlobId:N}.csv",
                OwnerId = "user-a"
            });

            using var client = new HttpClient();
            client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", AuthenticationTestSupport.CreateToken("user-a"));
            using var unknown = await client.GetAsync($"http://127.0.0.1:{port}/api/reports/{Guid.NewGuid():N}/download");
            using var pending = await client.GetAsync($"http://127.0.0.1:{port}/api/reports/{pendingId:N}/download");
            using var failed = await client.GetAsync($"http://127.0.0.1:{port}/api/reports/{failedId:N}/download");
            using var missingBlob = await client.GetAsync($"http://127.0.0.1:{port}/api/reports/{missingBlobId:N}/download");

            var unknownBody = await unknown.Content.ReadAsStringAsync();
            var pendingBody = await pending.Content.ReadAsStringAsync();
            var failedBody = await failed.Content.ReadAsStringAsync();
            var missingBlobBody = await missingBlob.Content.ReadAsStringAsync();

            Assert.Multiple(() =>
            {
                Assert.That(unknown.StatusCode, Is.EqualTo(HttpStatusCode.NotFound));
                Assert.That(unknownBody, Does.Contain("Report was not found."));
                Assert.That(pending.StatusCode, Is.EqualTo(HttpStatusCode.Conflict));
                Assert.That(pendingBody, Does.Contain("Report is not ready."));
                Assert.That(failed.StatusCode, Is.EqualTo(HttpStatusCode.Conflict));
                Assert.That(failedBody, Does.Contain("Report is not available."));
                Assert.That(missingBlob.StatusCode, Is.EqualTo(HttpStatusCode.NotFound));
                Assert.That(missingBlobBody, Does.Contain("Report file was not found."));
                Assert.That(string.Concat(unknownBody, pendingBody, failedBody, missingBlobBody), Does.Not.Contain("ProcessingFailed"));
            });
        }
        catch (Exception exception)
        {
            testException = exception;
            throw;
        }
        finally
        {
            await AssertCleanupAsync(containerName, host.StatusTableName, testException);
        }
    }

    private static AzureTableReportStatusRepository CreateRepository(string tableName) =>
        new(
            AzuriteTestSupport.CreateTableClient(tableName),
            Options.Create(new ReportStatusStorageOptions
            {
                ConnectionString = AzuriteTestSupport.ConnectionString,
                TableName = tableName
            }));

    private static async Task AssertCleanupAsync(
        string containerName,
        string tableName,
        Exception? testException)
    {
        var cleanupErrors = new List<Exception>();
        var blobCleanup = await AzuriteTestSupport.TryDeleteBlobContainerAsync(containerName);
        if (blobCleanup is not null)
        {
            cleanupErrors.Add(blobCleanup);
        }

        try
        {
            await AzuriteTestSupport.CreateTableClient(tableName).DeleteAsync();
        }
        catch (Exception exception)
        {
            cleanupErrors.Add(exception);
        }

        if (cleanupErrors.Count > 0 && testException is null)
        {
            Assert.Fail(string.Join(Environment.NewLine, cleanupErrors.Select(error => error.Message)));
        }

        foreach (var cleanupError in cleanupErrors)
        {
            TestContext.Error.WriteLine($"Failed to clean up Phase 2.5 test storage: {cleanupError}");
        }
    }

    private static int GetAvailablePort()
    {
        using var listener = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0);
        listener.Start();
        return ((System.Net.IPEndPoint)listener.LocalEndpoint).Port;
    }
}
