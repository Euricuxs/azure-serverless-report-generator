using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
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
public sealed class AuthenticationIntegrationTests
{
    [SetUp]
    public async Task RequireAzuriteAsync()
    {
        if (!await AzuriteTestSupport.IsQueueServiceAvailableAsync() ||
            !await AzuriteTestSupport.IsBlobServiceAvailableAsync() ||
            !await AzuriteTestSupport.IsTableServiceAvailableAsync())
        {
            Assert.Ignore(
                "Azurite Queue, Blob, and Table services are required at 127.0.0.1:10001, 127.0.0.1:10000, and 127.0.0.1:10002.");
        }
    }

    [Test]
    public async Task FunctionsHost_RejectsMissingAndInvalidTokensButLeavesHealthAnonymous()
    {
        var port = GetAvailablePort();
        var containerName = $"phase26-auth-anon-{Guid.NewGuid():N}";
        await using var host = await FunctionsHostProcess.StartAsync(port, containerName);
        Exception? testException = null;

        try
        {
            using var client = new HttpClient();
            using var missing = await client.PostAsync(
                $"http://127.0.0.1:{port}/api/reports",
                new StringContent("{\"reportType\":\"Sales\"}", Encoding.UTF8, "application/json"));
            using var invalid = new HttpRequestMessage(HttpMethod.Post, $"http://127.0.0.1:{port}/api/reports")
            {
                Content = new StringContent("{\"reportType\":\"Sales\"}", Encoding.UTF8, "application/json")
            };
            invalid.Headers.Authorization = new AuthenticationHeaderValue("Bearer", "not-a-valid-token");
            using var invalidResponse = await client.SendAsync(invalid);
            using var health = await client.GetAsync($"http://127.0.0.1:{port}/api/health");

            Assert.Multiple(() =>
            {
                Assert.That(missing.StatusCode, Is.EqualTo(HttpStatusCode.Unauthorized));
                Assert.That(invalidResponse.StatusCode, Is.EqualTo(HttpStatusCode.Unauthorized));
                Assert.That(health.StatusCode, Is.EqualTo(HttpStatusCode.OK));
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
    public async Task FunctionsHost_PropagatesSubjectToOwnershipAndRejectsAnotherUser()
    {
        var port = GetAvailablePort();
        var containerName = $"phase26-auth-owner-{Guid.NewGuid():N}";
        await using var host = await FunctionsHostProcess.StartAsync(port, containerName);
        Exception? testException = null;

        try
        {
            using var client = new HttpClient();
            var submit = new HttpRequestMessage(HttpMethod.Post, $"http://127.0.0.1:{port}/api/reports")
            {
                Content = new StringContent("{\"reportType\":\"Sales\"}", Encoding.UTF8, "application/json")
            };
            submit.Headers.Authorization = new AuthenticationHeaderValue(
                "Bearer",
                AuthenticationTestSupport.CreateToken("user-a"));

            using var submissionResponse = await client.SendAsync(submit);
            var submissionBody = await submissionResponse.Content.ReadAsStringAsync();
            using var submissionJson = JsonDocument.Parse(submissionBody);
            var reportId = submissionJson.RootElement.GetProperty("id").GetGuid();
            var repository = CreateRepository(host.StatusTableName);

            await AzuriteTestSupport.WaitUntilAsync(
                async () => (await repository.GetAsync(reportId)) is not null,
                TimeSpan.FromSeconds(15),
                TimeSpan.FromMilliseconds(250),
                "the submitted report status record");

            using var ownerRequest = new HttpRequestMessage(
                HttpMethod.Get,
                $"http://127.0.0.1:{port}/api/reports/{reportId:N}");
            ownerRequest.Headers.Authorization = new AuthenticationHeaderValue(
                "Bearer",
                AuthenticationTestSupport.CreateToken("user-a"));
            using var ownerResponse = await client.SendAsync(ownerRequest);

            using var otherUserRequest = new HttpRequestMessage(
                HttpMethod.Get,
                $"http://127.0.0.1:{port}/api/reports/{reportId:N}");
            otherUserRequest.Headers.Authorization = new AuthenticationHeaderValue(
                "Bearer",
                AuthenticationTestSupport.CreateToken("user-b"));
            using var otherUserResponse = await client.SendAsync(otherUserRequest);

            var record = await repository.GetAsync(reportId);
            Assert.Multiple(() =>
            {
                Assert.That(submissionResponse.StatusCode, Is.EqualTo(HttpStatusCode.Accepted));
                Assert.That(ownerResponse.StatusCode, Is.EqualTo(HttpStatusCode.OK));
                Assert.That(otherUserResponse.StatusCode, Is.EqualTo(HttpStatusCode.NotFound));
                Assert.That(record!.OwnerId, Is.EqualTo("user-a"));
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
    public async Task FunctionsHost_RejectsCrossOwnerDownloadAndLeavesExistingBlobUntouched()
    {
        var port = GetAvailablePort();
        var containerName = $"phase26-auth-download-{Guid.NewGuid():N}";
        await using var host = await FunctionsHostProcess.StartAsync(port, containerName);
        var reportId = Guid.NewGuid();
        var blobContent = Encoding.UTF8.GetBytes("OrderId,Customer\r\nSO-1,Café\r\n");
        Exception? testException = null;

        try
        {
            var container = AzuriteTestSupport.CreateBlobContainerClient(containerName);
            await container.CreateIfNotExistsAsync();
            var blob = container.GetBlobClient($"reports/{reportId:N}.csv");
            await using (var content = new MemoryStream(blobContent))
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
                OwnerId = "user-a",
                Status = ReportStatus.Completed,
                CreatedAt = now,
                LastUpdatedAt = now,
                CompletedAt = now,
                ContainerName = containerName,
                BlobName = $"reports/{reportId:N}.csv",
                FileName = $"report-{reportId:N}.csv",
                ContentType = ReportCsvGenerator.CsvContentType,
                ContentLength = blobContent.LongLength
            });

            using var client = new HttpClient();
            using var request = new HttpRequestMessage(
                HttpMethod.Get,
                $"http://127.0.0.1:{port}/api/reports/{reportId:N}/download");
            request.Headers.Authorization = new AuthenticationHeaderValue(
                "Bearer",
                AuthenticationTestSupport.CreateToken("user-b"));
            using var response = await client.SendAsync(request);

            var downloaded = await blob.DownloadContentAsync();
            Assert.Multiple(() =>
            {
                Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.NotFound));
                Assert.That(downloaded.Value.Content.ToArray(), Is.EqualTo(blobContent));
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
    public async Task FunctionsHost_RejectsSignedTokenWithDuplicateSubjectProperties()
    {
        var port = GetAvailablePort();
        var containerName = $"phase26-auth-duplicate-{Guid.NewGuid():N}";
        await using var host = await FunctionsHostProcess.StartAsync(port, containerName);
        Exception? testException = null;

        try
        {            var table = AzuriteTestSupport.CreateTableClient(host.StatusTableName);
            await table.CreateIfNotExistsAsync();
            var entitiesBefore = await CountEntitiesAsync(table);
            var token = AuthenticationTestSupport.CreateRawToken(
                CreateDuplicateSubjectPayload("user-a", "user-b"));
            using var client = new HttpClient();
            using var request = new HttpRequestMessage(
                HttpMethod.Post,
                $"http://127.0.0.1:{port}/api/reports")
            {
                Content = new StringContent("{\"reportType\":\"Sales\"}", Encoding.UTF8, "application/json")
            };
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            using var response = await client.SendAsync(request);            var entitiesAfter = await CountEntitiesAsync(table);
            Assert.Multiple(() =>
            {
                Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.Unauthorized));
                Assert.That(entitiesAfter, Is.EqualTo(entitiesBefore));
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

    private static async Task<int> CountEntitiesAsync(Azure.Data.Tables.TableClient table)
    {
        var count = 0;
        await foreach (var _ in table.QueryAsync<Azure.Data.Tables.TableEntity>())
        {
            count++;
        }
        return count;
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
            TestContext.Error.WriteLine($"Authentication integration cleanup failed: {cleanupError}");
        }
    }

    private static string CreateDuplicateSubjectPayload(string first, string second)
    {
        var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        return $"{{\"iss\":{JsonSerializer.Serialize(AuthenticationTestSupport.Issuer)},\"aud\":{JsonSerializer.Serialize(AuthenticationTestSupport.Audience)},\"sub\":{JsonSerializer.Serialize(first)},\"sub\":{JsonSerializer.Serialize(second)},\"nbf\":{now - 60},\"exp\":{now + 600}}}";
    }

    private static int GetAvailablePort()
    {
        using var listener = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0);
        listener.Start();
        return ((System.Net.IPEndPoint)listener.LocalEndpoint).Port;
    }
}
