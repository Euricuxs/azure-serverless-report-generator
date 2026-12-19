using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Azure.Data.Tables;
using Azure.Storage.Blobs;
using Azure.Storage.Blobs.Models;
using Azure.Storage.Queues;
using Azure.Storage.Queues.Models;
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
public sealed class ReportEndToEndIntegrationTests
{
    [SetUp]
    public async Task RequireAzuriteAsync()
    {
        if (!await IsolatedAzuriteProcess.IsDockerAvailableAsync())
        {
            Assert.Ignore(
                "Docker is required before running the isolated end-to-end integration test.");
        }

        if (!await IsolatedAzuriteProcess.IsFunctionsCoreToolsAvailableAsync())
        {
            Assert.Ignore(
                "Azure Functions Core Tools is required before running the isolated end-to-end integration test.");
        }
    }

    [Test]
    public async Task FunctionsHost_CompletesAuthenticatedReportLifecycleAndReconcilesWithoutMutation()
    {
        var port = GetAvailablePort();
        var containerName = $"phase210-e2e-{Guid.NewGuid():N}";
        var tableName = $"reportstatuses{Guid.NewGuid():N}";
        FunctionsHostProcess? host = null;
        IsolatedAzuriteProcess? isolatedAzurite = null;
        string? storageConnectionString = null;
        Guid? reportId = null;
        Exception? testException = null;
        Exception? hostDisposeException = null;

        try
        {
            isolatedAzurite = await IsolatedAzuriteProcess.StartAsync();
            storageConnectionString = isolatedAzurite.ConnectionString;
            host = await FunctionsHostProcess.StartAsync(
                port,
                containerName,
                tableName,
                storageConnectionString);

            using var client = new HttpClient();
            using var submit = new HttpRequestMessage(HttpMethod.Post, $"http://127.0.0.1:{port}/api/reports")
            {
                Content = new StringContent("{\"reportType\":\"Sales\"}", Encoding.UTF8, "application/json")
            };
            submit.Headers.Authorization = new AuthenticationHeaderValue(
                "Bearer",
                AuthenticationTestSupport.CreateToken("user-a"));

            using var submissionResponse = await client.SendAsync(submit);
            var submissionBody = await submissionResponse.Content.ReadAsStringAsync();
            using var submissionJson = JsonDocument.Parse(submissionBody);
            reportId = submissionJson.RootElement.GetProperty("id").GetGuid();
            var statusRepository = CreateRepository(storageConnectionString!, tableName);

            await AzuriteTestSupport.WaitUntilAsync(
                async () => (await statusRepository.GetAsync(reportId.Value)) is not null,
                TimeSpan.FromSeconds(15),
                TimeSpan.FromMilliseconds(250),
                $"the initial status record for report {reportId}");

            var initial = await statusRepository.GetAsync(reportId.Value);
            var expectedJob = new ReportJob
            {
                Id = reportId.Value,
                ReportType = "Sales",
                Status = ReportJobStatus.Pending,
                CreatedAt = initial?.CreatedAt ?? DateTimeOffset.UtcNow
            };
            var expectedReport = await new ReportCsvGenerator(
                [new SalesReportDataProvider()],
                new CsvSerializer()).GenerateAsync(expectedJob);

            await AzuriteTestSupport.WaitUntilAsync(
                async () => (await statusRepository.GetAsync(reportId.Value))?.Status == ReportStatus.Completed,
                TimeSpan.FromSeconds(45),
                TimeSpan.FromMilliseconds(250),
                $"report {reportId} to reach Completed");

            var completed = await statusRepository.GetAsync(reportId.Value);
            Assert.That(completed, Is.Not.Null);
            var blob = CreateBlobContainerClient(storageConnectionString!, containerName)
                .GetBlobClient(ReportBlobName.For(reportId.Value));
            var blobPropertiesBeforeUnauthorizedRequests = await blob.GetPropertiesAsync();
            var blobContentBeforeUnauthorizedRequests = (await blob.DownloadContentAsync()).Value.Content.ToArray();
            var blobMetadataBeforeUnauthorizedRequests = new Dictionary<string, string>(
                blobPropertiesBeforeUnauthorizedRequests.Value.Metadata,
                StringComparer.Ordinal);

            using var ownerStatusRequest = new HttpRequestMessage(
                HttpMethod.Get,
                $"http://127.0.0.1:{port}/api/reports/{reportId.Value:N}");
            ownerStatusRequest.Headers.Authorization = new AuthenticationHeaderValue(
                "Bearer",
                AuthenticationTestSupport.CreateToken("user-a"));
            using var ownerStatusResponse = await client.SendAsync(ownerStatusRequest);

            using var ownerDownloadRequest = new HttpRequestMessage(
                HttpMethod.Get,
                $"http://127.0.0.1:{port}/api/reports/{reportId.Value:N}/download");
            ownerDownloadRequest.Headers.Authorization = new AuthenticationHeaderValue(
                "Bearer",
                AuthenticationTestSupport.CreateToken("user-a"));
            using var ownerDownloadResponse = await client.SendAsync(ownerDownloadRequest);
            var downloadedBytes = await ownerDownloadResponse.Content.ReadAsByteArrayAsync();

            using var otherStatusRequest = new HttpRequestMessage(
                HttpMethod.Get,
                $"http://127.0.0.1:{port}/api/reports/{reportId.Value:N}");
            otherStatusRequest.Headers.Authorization = new AuthenticationHeaderValue(
                "Bearer",
                AuthenticationTestSupport.CreateToken("user-b"));
            using var otherStatusResponse = await client.SendAsync(otherStatusRequest);

            using var otherDownloadRequest = new HttpRequestMessage(
                HttpMethod.Get,
                $"http://127.0.0.1:{port}/api/reports/{reportId.Value:N}/download");
            otherDownloadRequest.Headers.Authorization = new AuthenticationHeaderValue(
                "Bearer",
                AuthenticationTestSupport.CreateToken("user-b"));
            using var otherDownloadResponse = await client.SendAsync(otherDownloadRequest);

            var statusAfterUnauthorizedRequests = await statusRepository.GetAsync(reportId.Value);
            var blobPropertiesAfterUnauthorizedRequests = await blob.GetPropertiesAsync();
            var blobContentAfterUnauthorizedRequests = (await blob.DownloadContentAsync()).Value.Content.ToArray();
            var blobMetadataAfterUnauthorizedRequests = new Dictionary<string, string>(
                blobPropertiesAfterUnauthorizedRequests.Value.Metadata,
                StringComparer.Ordinal);

            var reconciliation = await ReconcileAsync(storageConnectionString!, tableName, containerName);
            var queue = CreateQueueClient(storageConnectionString!, AzureQueueReportJobQueue.QueueName);
            await AzuriteTestSupport.WaitUntilAsync(
                async () => !await QueueContainsReportAsync(queue, reportId.Value),
                TimeSpan.FromSeconds(30),
                TimeSpan.FromMilliseconds(250),
                $"report {reportId} to be removed from the report queue");

            var completedReportFindings = reconciliation.Findings
                .Where(item => item.ReportJobId == reportId.Value)
                .Where(item => item.Kind is
                    ReconciliationFindingKind.CompletedBlobMissing or
                    ReconciliationFindingKind.CompletedBlobReferenceInvalid or
                    ReconciliationFindingKind.CompletedBlobContentTypeMismatch or
                    ReconciliationFindingKind.CompletedBlobLengthMismatch)
                .ToArray();

            Assert.Multiple(() =>
            {
                Assert.That(submissionResponse.StatusCode, Is.EqualTo(HttpStatusCode.Accepted));
                Assert.That(initial!.Status, Is.EqualTo(ReportStatus.Pending).Or.EqualTo(ReportStatus.Processing).Or.EqualTo(ReportStatus.Completed));
                Assert.That(completed!.OwnerId, Is.EqualTo("user-a"));
                Assert.That(completed.Status, Is.EqualTo(ReportStatus.Completed));
                Assert.That(completed.BlobName, Is.EqualTo(ReportBlobName.For(reportId.Value)));
                Assert.That(completed.ContainerName, Is.EqualTo(containerName));
                Assert.That(completed.ContentType, Is.EqualTo(expectedReport.ContentType));
                Assert.That(completed.ContentLength, Is.EqualTo(expectedReport.Content.LongLength));
                Assert.That(ownerStatusResponse.StatusCode, Is.EqualTo(HttpStatusCode.OK));
                Assert.That(ownerDownloadResponse.StatusCode, Is.EqualTo(HttpStatusCode.OK));
                Assert.That(ownerDownloadResponse.Content.Headers.ContentType?.ToString(), Is.EqualTo(expectedReport.ContentType));
                Assert.That(downloadedBytes, Is.EqualTo(expectedReport.Content));
                Assert.That(otherStatusResponse.StatusCode, Is.EqualTo(HttpStatusCode.NotFound));
                Assert.That(otherDownloadResponse.StatusCode, Is.EqualTo(HttpStatusCode.NotFound));
                Assert.That(statusAfterUnauthorizedRequests!.Status, Is.EqualTo(ReportStatus.Completed));
                Assert.That(statusAfterUnauthorizedRequests.ETag, Is.EqualTo(completed.ETag));
                Assert.That(blobPropertiesAfterUnauthorizedRequests.Value.ContentType, Is.EqualTo(blobPropertiesBeforeUnauthorizedRequests.Value.ContentType));
                Assert.That(blobPropertiesAfterUnauthorizedRequests.Value.ContentLength, Is.EqualTo(blobPropertiesBeforeUnauthorizedRequests.Value.ContentLength));
                Assert.That(blobPropertiesAfterUnauthorizedRequests.Value.ETag, Is.EqualTo(blobPropertiesBeforeUnauthorizedRequests.Value.ETag));
                Assert.That(blobMetadataAfterUnauthorizedRequests, Is.EqualTo(blobMetadataBeforeUnauthorizedRequests));
                Assert.That(blobContentAfterUnauthorizedRequests, Is.EqualTo(blobContentBeforeUnauthorizedRequests));
                Assert.That(reconciliation.IsComplete, Is.True);
                Assert.That(completedReportFindings, Is.Empty);
            });
        }
        catch (Exception exception)
        {
            testException = exception;
            if (host is not null)
            {
                TestContext.Error.WriteLine(
                    $"Functions Host output after end-to-end failure:{Environment.NewLine}{host.Output}");
            }

            throw;
        }
        finally
        {
            if (host is not null)
            {
                try
                {
                    await host.DisposeAsync();
                }
                catch (Exception exception)
                {
                    hostDisposeException = exception;
                    TestContext.Error.WriteLine($"Functions Host disposal failed: {exception}");
                }
            }

            try
            {
                await AssertCleanupAsync(
                    storageConnectionString!,
                    containerName,
                    tableName,
                    reportId,
                    testException ?? hostDisposeException);
            }
            finally
            {
                if (isolatedAzurite is not null)
                {
                    try
                    {
                        await isolatedAzurite.DisposeAsync();
                    }
                    catch (Exception exception)
                    {
                        TestContext.Error.WriteLine($"Isolated Azurite disposal failed: {exception}");
                        if (testException is null && hostDisposeException is null)
                        {
                            hostDisposeException = exception;
                        }
                    }
                }
            }

            if (hostDisposeException is not null && testException is null)
            {
                throw hostDisposeException;
            }
        }
    }
    private static async Task<ReconciliationReport> ReconcileAsync(string connectionString, string tableName, string containerName)
    {
        var scanner = new AzureTableReportStatusScanner(
            CreateTableClient(connectionString, tableName),
            Options.Create(new ReportStatusStorageOptions
            {
                ConnectionString = connectionString,
                TableName = tableName
            }));
        var inspector = new AzureBlobReportInspector(
            new BlobServiceClient(connectionString),
            Options.Create(new ReportStorageOptions
            {
                ConnectionString = connectionString,
                ContainerName = containerName
            }));
        var service = new ReportReconciliationService(
            scanner,
            inspector,
            TimeProvider.System,
            NullLogger<ReportReconciliationService>.Instance);

        return await service.ReconcileAsync(new ReconciliationOptions
        {
            ExpectedContainerName = containerName,
            PendingAgeThreshold = TimeSpan.FromMinutes(15)
        });
    }

    private static AzureTableReportStatusRepository CreateRepository(string connectionString, string tableName) =>
        new(
            CreateTableClient(connectionString, tableName),
            Options.Create(new ReportStatusStorageOptions
            {
                ConnectionString = connectionString,
                TableName = tableName
            }));

    private static async Task<bool> QueueContainsReportAsync(QueueClient queue, Guid reportId)
    {
        var messages = await queue.PeekMessagesAsync(maxMessages: 32);
        return messages.Value.Any(message => IsReportMessage(message.MessageText, reportId));
    }

    private static async Task AssertCleanupAsync(
        string connectionString,
        string containerName,
        string tableName,
        Guid? reportId,
        Exception? testException)
    {
        var cleanupErrors = new List<Exception>();

        try
        {
            await CreateQueueClient(connectionString, AzureQueueReportJobQueue.QueueName).DeleteIfExistsAsync();
        }
        catch (Exception exception)
        {
            cleanupErrors.Add(exception);
        }

        try
        {
            await CreateBlobContainerClient(connectionString, containerName).DeleteIfExistsAsync();
        }
        catch (Exception exception)
        {
            cleanupErrors.Add(exception);
        }

        try
        {
            await CreateTableClient(connectionString, tableName).DeleteAsync();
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
            TestContext.Error.WriteLine($"End-to-end integration cleanup failed: {cleanupError}");
        }
    }

    private static TableClient CreateTableClient(string connectionString, string tableName) =>
        new TableServiceClient(connectionString).GetTableClient(tableName);

    private static BlobContainerClient CreateBlobContainerClient(string connectionString, string containerName) =>
        new BlobServiceClient(connectionString).GetBlobContainerClient(containerName);

    private static QueueClient CreateQueueClient(string connectionString, string queueName) =>
        new QueueClient(
            connectionString,
            queueName,
            new QueueClientOptions { MessageEncoding = QueueMessageEncoding.Base64 });

    private static bool IsReportMessage(string messageText, Guid reportId)
    {
        try
        {
            using var document = JsonDocument.Parse(messageText);
            var root = document.RootElement;
            var property = root.TryGetProperty("Id", out var upperId)
                ? upperId
                : root.GetProperty("id");
            return property.GetGuid() == reportId;
        }
        catch (JsonException)
        {
            return false;
        }
        catch (KeyNotFoundException)
        {
            return false;
        }
        catch (InvalidOperationException)
        {
            return false;
        }
        catch (FormatException)
        {
            return false;
        }
    }

    private static int GetAvailablePort()
    {
        using var listener = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0);
        listener.Start();
        return ((System.Net.IPEndPoint)listener.LocalEndpoint).Port;
    }
}

















internal sealed class IsolatedAzuriteProcess : IAsyncDisposable
{
    private const string AccountName = "devstoreaccount1";
    private const string AccountKey = "AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA";
    private const string Image = "mcr.microsoft.com/azure-storage/azurite";

    private readonly string containerName;
    private readonly int blobPort;
    private readonly int queuePort;
    private readonly int tablePort;

    private IsolatedAzuriteProcess(string containerName, int blobPort, int queuePort, int tablePort)
    {
        this.containerName = containerName;
        this.blobPort = blobPort;
        this.queuePort = queuePort;
        this.tablePort = tablePort;
    }

    public string ConnectionString =>
        $"DefaultEndpointsProtocol=http;AccountName={AccountName};AccountKey={AccountKey};" +
        $"BlobEndpoint=http://127.0.0.1:{blobPort}/{AccountName};" +
        $"QueueEndpoint=http://127.0.0.1:{queuePort}/{AccountName};" +
        $"TableEndpoint=http://127.0.0.1:{tablePort}/{AccountName}";

    public static async Task<bool> IsDockerAvailableAsync()
    {
        try
        {
            var result = await RunDockerAsync(["info", "--format", "{{.ServerVersion}}"]);
            return result.ExitCode == 0;
        }
        catch
        {
            return false;
        }
    }
    public static async Task<bool> IsFunctionsCoreToolsAvailableAsync()
    {
        try
        {
            var startInfo = new ProcessStartInfo
            {
                FileName = "func",
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            };
            startInfo.ArgumentList.Add("--version");
            using var process = Process.Start(startInfo);
            if (process is null)
            {
                return false;
            }

            await process.WaitForExitAsync();
            return process.ExitCode == 0;
        }
        catch
        {
            return false;
        }
    }

    public static async Task<IsolatedAzuriteProcess> StartAsync()
    {
        var instance = new IsolatedAzuriteProcess(
            $"phase210-e2e-azurite-{Guid.NewGuid():N}",
            GetAvailablePort(),
            GetAvailablePort(),
            GetAvailablePort());

        var arguments = new[]
        {
            "run", "--rm", "-d", "--name", instance.containerName,
            "-e", $"AZURITE_ACCOUNTS={AccountName}:{AccountKey}",
            "-p", $"{instance.blobPort}:10000",
            "-p", $"{instance.queuePort}:10001",
            "-p", $"{instance.tablePort}:10002",
            Image,
            "azurite",
            "--blobHost", "0.0.0.0",
            "--queueHost", "0.0.0.0",
            "--tableHost", "0.0.0.0",
            "--location", "/data"
        };

        try
        {
            var result = await RunDockerAsync(arguments);
            if (result.ExitCode != 0)
            {
                throw new InvalidOperationException($"Could not start isolated Azurite: {result.Error}");
            }

            await WaitForPortAsync(instance.blobPort);
            await WaitForPortAsync(instance.queuePort);
            await WaitForPortAsync(instance.tablePort);
            return instance;
        }
        catch
        {
            await instance.DisposeAsync();
            throw;
        }
    }

    public async ValueTask DisposeAsync()
    {
        await RunDockerAsync(["rm", "-f", containerName]);
    }

    private static async Task WaitForPortAsync(int port)
    {
        var deadline = DateTimeOffset.UtcNow.AddSeconds(60);
        while (DateTimeOffset.UtcNow < deadline)
        {
            using var client = new System.Net.Sockets.TcpClient();
            try
            {
                await client.ConnectAsync("127.0.0.1", port);
                return;
            }
            catch (SocketException)
            {
                await Task.Delay(250);
            }
        }

        throw new TimeoutException($"Timed out waiting for isolated Azurite port {port}.");
    }

    private static int GetAvailablePort()
    {
        using var listener = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0);
        listener.Start();
        return ((System.Net.IPEndPoint)listener.LocalEndpoint).Port;
    }

    private static async Task<DockerResult> RunDockerAsync(IReadOnlyList<string> arguments)
    {
        var startInfo = new ProcessStartInfo
        {
            FileName = "docker",
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        foreach (var argument in arguments)
        {
            startInfo.ArgumentList.Add(argument);
        }

        using var process = Process.Start(startInfo)
            ?? throw new InvalidOperationException("Could not start Docker.");
        var output = await process.StandardOutput.ReadToEndAsync();
        var error = await process.StandardError.ReadToEndAsync();
        await process.WaitForExitAsync();
        return new DockerResult(process.ExitCode, output, error);
    }

    private sealed record DockerResult(int ExitCode, string Output, string Error);
}


















