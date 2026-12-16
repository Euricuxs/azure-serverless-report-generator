using System.Diagnostics;
using System.Text;
using System.Net;
using System.Net.Sockets;
using Azure.Storage.Queues;
using NUnit.Framework;
using ReportFunctions.Models;
using ReportFunctions.Services;

namespace ReportFunctions.Tests;

[TestFixture]
[Category("Integration")]
[NonParallelizable]
public sealed class ReportJobQueueTriggerIntegrationTests
{
    [SetUp]
    public async Task RequireAzuriteAsync()
    {
        if (!await AzuriteTestSupport.IsQueueServiceAvailableAsync() ||
            !await AzuriteTestSupport.IsBlobServiceAvailableAsync() ||
            !await AzuriteTestSupport.IsTableServiceAvailableAsync())
        {
            Assert.Ignore(
                "Azurite Queue, Blob, and Table services are required at 127.0.0.1:10001, 127.0.0.1:10000, and 127.0.0.1:10002. Start them with " +
                "docker compose -f infrastructure/docker-compose.yml up -d before running Integration tests.");
        }
    }

    [Test]
    public async Task FunctionsHost_ConsumesValidBase64ReportJobUploadsBlobAndRemovesMessage()
    {
        var port = GetAvailablePort();
        var containerName = $"phase23-host-{Guid.NewGuid():N}";
        await using var host = await FunctionsHostProcess.StartAsync(port, containerName);
        Exception? testException = null;

        var reportJob = new ReportJob
        {
            Id = Guid.NewGuid(),
            ReportType = "Sales",
            Status = ReportJobStatus.Pending,
            CreatedAt = DateTimeOffset.UtcNow,
            CompletedAt = null
        };
        var expectedReport = await new ReportCsvGenerator(
            [new SalesReportDataProvider()],
            new CsvSerializer()).GenerateAsync(reportJob);
        var json = ReportJobJsonSerializer.Serialize(reportJob);
        var encodedMessage = EncodeBase64(json);

        try
        {
            var statusRepository = new AzureTableReportStatusRepository(
                AzuriteTestSupport.CreateTableClient(host.StatusTableName),
                Microsoft.Extensions.Options.Options.Create(new ReportFunctions.Configuration.ReportStatusStorageOptions
                {
                    ConnectionString = AzuriteTestSupport.ConnectionString,
                    TableName = host.StatusTableName
                }));
            await statusRepository.CreatePendingAsync(new ReportStatusRecord
            {
                Id = reportJob.Id,
                ReportType = reportJob.ReportType,
                Status = ReportStatus.Pending,
                CreatedAt = reportJob.CreatedAt,
                LastUpdatedAt = reportJob.CreatedAt
            });

            var producer = new AzureQueueReportJobQueue(AzuriteTestSupport.ConnectionString);
            var processingStopwatch = Stopwatch.StartNew();
            await producer.EnqueueAsync(reportJob);

            await AzuriteTestSupport.WaitUntilAsync(
                () => Task.FromResult(host.Output.Contains(reportJob.Id.ToString(), StringComparison.Ordinal)),
                TimeSpan.FromSeconds(45),
                TimeSpan.FromMilliseconds(500),
                $"the Queue Trigger to log valid job {reportJob.Id}");

            var blobName = ReportBlobName.For(reportJob);
            var container = AzuriteTestSupport.CreateBlobContainerClient(containerName);
            var blob = container.GetBlobClient(blobName);

            await AzuriteTestSupport.WaitUntilAsync(
                async () => (await blob.ExistsAsync()).Value,
                TimeSpan.FromSeconds(30),
                TimeSpan.FromMilliseconds(500),
                $"Blob {blobName} to be created");

            var properties = await blob.GetPropertiesAsync();
            var download = await blob.DownloadContentAsync();

            var finalStatus = await statusRepository.GetAsync(reportJob.Id);
            processingStopwatch.Stop();
            TestContext.Progress.WriteLine($"Local Azurite report processing duration for {reportJob.Id}: {processingStopwatch.Elapsed}.");

            Assert.Multiple(() =>
            {
                Assert.That(processingStopwatch.Elapsed, Is.LessThan(TimeSpan.FromSeconds(30)));
                Assert.That(finalStatus!.Status, Is.EqualTo(ReportStatus.Completed));
                Assert.That(host.Output, Does.Contain("ProcessReportJob"));
                Assert.That(host.Output, Does.Contain("Succeeded"));
                Assert.That(host.Output, Does.Contain(containerName));
                Assert.That(host.Output, Does.Contain(blobName));
                Assert.That(properties.Value.ContentType, Is.EqualTo(expectedReport.ContentType));
                Assert.That(download.Value.Content.ToArray(), Is.EqualTo(expectedReport.Content));
            });

            var rawQueue = AzuriteTestSupport.CreateQueueClient(
                AzureQueueReportJobQueue.QueueName,
                QueueMessageEncoding.None);

            await AzuriteTestSupport.WaitUntilAsync(
                async () => !await AzuriteTestSupport.QueueContainsMessageAsync(rawQueue, encodedMessage),
                TimeSpan.FromSeconds(30),
                TimeSpan.FromMilliseconds(500),
                $"valid job {reportJob.Id} to be removed from {AzureQueueReportJobQueue.QueueName}");
        }
        catch (Exception exception)
        {
            testException = exception;
            throw;
        }
        finally
        {
            await AssertCleanupAsync(containerName, testException);
        }
    }

    [Test]
    public async Task FunctionsHost_ActiveLeasePoisonMessageIsAcknowledgedAndMainMessageRecovers()
    {
        var port = GetAvailablePort();
        var containerName = $"phase27-active-poison-{Guid.NewGuid():N}";
        await using var host = await FunctionsHostProcess.StartAsync(port, containerName);
        var reportJob = new ReportJob
        {
            Id = Guid.NewGuid(),
            ReportType = "Sales",
            Status = ReportJobStatus.Pending,
            CreatedAt = DateTimeOffset.UtcNow,
            CompletedAt = null
        };
        var statusRepository = new AzureTableReportStatusRepository(
            AzuriteTestSupport.CreateTableClient(host.StatusTableName),
            Microsoft.Extensions.Options.Options.Create(new ReportFunctions.Configuration.ReportStatusStorageOptions
            {
                ConnectionString = AzuriteTestSupport.ConnectionString,
                TableName = host.StatusTableName
            }));

        await statusRepository.CreatePendingAsync(new ReportStatusRecord
        {
            Id = reportJob.Id,
            ReportType = reportJob.ReportType,
            Status = ReportStatus.Pending,
            CreatedAt = reportJob.CreatedAt,
            LastUpdatedAt = reportJob.CreatedAt
        });
        await statusRepository.TryClaimProcessingAsync(reportJob.Id, "test-active-lease", DateTimeOffset.UtcNow, TimeSpan.FromSeconds(45));

        var producer = new AzureQueueReportJobQueue(AzuriteTestSupport.ConnectionString);
        await producer.EnqueueAsync(reportJob);
        var poisonQueue = AzuriteTestSupport.CreateQueueClient($"{AzureQueueReportJobQueue.QueueName}-poison", QueueMessageEncoding.Base64);
        await poisonQueue.CreateIfNotExistsAsync();
        await poisonQueue.SendMessageAsync(ReportJobJsonSerializer.Serialize(reportJob));

        await AzuriteTestSupport.WaitUntilAsync(
            () => Task.FromResult(host.Output.Contains("active newer processing lease", StringComparison.Ordinal)),
            TimeSpan.FromSeconds(30),
            TimeSpan.FromMilliseconds(250),
            "the poison trigger to acknowledge the active-lease message");

        await AzuriteTestSupport.WaitUntilAsync(
            async () => (await statusRepository.GetAsync(reportJob.Id))?.Status == ReportStatus.Completed,
            TimeSpan.FromMinutes(2),
            TimeSpan.FromMilliseconds(500),
            $"the main queue message for {reportJob.Id} to recover after lease expiry");

        var final = await statusRepository.GetAsync(reportJob.Id);
        Assert.That(final!.Status, Is.EqualTo(ReportStatus.Completed));
        Assert.That(final.FailureCode, Is.Null);
        await AzuriteTestSupport.TryDeleteBlobContainerAsync(containerName);
    }
    [Test]
    public async Task FunctionsHost_DuplicateMessagesForSameReportDoNotCreateConflictingStatus()
    {
        var port = GetAvailablePort();
        var containerName = $"phase27-duplicate-{Guid.NewGuid():N}";
        await using var host = await FunctionsHostProcess.StartAsync(port, containerName);
        Exception? testException = null;

        var reportJob = new ReportJob
        {
            Id = Guid.NewGuid(),
            ReportType = "Sales",
            Status = ReportJobStatus.Pending,
            CreatedAt = DateTimeOffset.UtcNow,
            CompletedAt = null
        };

        try
        {
            var statusRepository = new AzureTableReportStatusRepository(
                AzuriteTestSupport.CreateTableClient(host.StatusTableName),
                Microsoft.Extensions.Options.Options.Create(new ReportFunctions.Configuration.ReportStatusStorageOptions
                {
                    ConnectionString = AzuriteTestSupport.ConnectionString,
                    TableName = host.StatusTableName
                }));
            await statusRepository.CreatePendingAsync(new ReportStatusRecord
            {
                Id = reportJob.Id,
                ReportType = reportJob.ReportType,
                Status = ReportStatus.Pending,
                CreatedAt = reportJob.CreatedAt,
                LastUpdatedAt = reportJob.CreatedAt
            });

            var producer = new AzureQueueReportJobQueue(AzuriteTestSupport.ConnectionString);
            await producer.EnqueueAsync(reportJob);
            await producer.EnqueueAsync(reportJob);

            await AzuriteTestSupport.WaitUntilAsync(
                async () => (await statusRepository.GetAsync(reportJob.Id))?.Status == ReportStatus.Completed,
                TimeSpan.FromMinutes(2),
                TimeSpan.FromMilliseconds(250),
                $"duplicate report job {reportJob.Id} to complete");

            var finalStatus = await statusRepository.GetAsync(reportJob.Id);
            var blob = AzuriteTestSupport.CreateBlobContainerClient(containerName).GetBlobClient(ReportBlobName.For(reportJob));

            Assert.Multiple(() =>
            {
                Assert.That(finalStatus!.Status, Is.EqualTo(ReportStatus.Completed));
                Assert.That(finalStatus.ProcessingLeaseId, Is.Null);
                Assert.That(finalStatus.BlobName, Is.EqualTo(ReportBlobName.For(reportJob)));
            });
            Assert.That((await blob.ExistsAsync()).Value, Is.True);
        }
        catch (Exception exception)
        {
            testException = exception;
            throw;
        }
        finally
        {
            await AssertCleanupAsync(containerName, testException);
        }
    }
    [Test]
    public async Task FunctionsHost_RetriesInvalidMessagesAndMovesThemToPoisonQueue()
    {
        var port = GetAvailablePort();
        await using var host = await FunctionsHostProcess.StartAsync(port);

        var invalidJson = $"{{\"id\":\"{Guid.NewGuid()}\",\"reportType\":\"Sales\"";
        var invalidJob = new ReportJob
        {
            Id = Guid.Empty,
            ReportType = "Sales",
            Status = ReportJobStatus.Pending,
            CreatedAt = default,
            CompletedAt = null
        };
        var invalidJobJson = ReportJobJsonSerializer.Serialize(invalidJob);

        var queue = AzuriteTestSupport.CreateQueueClient(
            AzureQueueReportJobQueue.QueueName,
            QueueMessageEncoding.Base64);
        await queue.CreateIfNotExistsAsync();
        await queue.SendMessageAsync(invalidJson);
        await queue.SendMessageAsync(invalidJobJson);

        await AzuriteTestSupport.WaitUntilAsync(
            () => Task.FromResult(
                host.Output.Contains("could not be deserialized", StringComparison.Ordinal) &&
                host.Output.Contains("failed validation", StringComparison.Ordinal) &&
                host.Output.Contains("could not be associated with a report ID", StringComparison.Ordinal) &&
                host.Output.Contains("contained no usable report ID", StringComparison.Ordinal)),
            TimeSpan.FromMinutes(6),
            TimeSpan.FromSeconds(1),
            "the invalid messages to reach the main and poison queue triggers");

        Assert.Multiple(() =>
        {
            Assert.That(host.Output, Does.Contain("could not be deserialized"));
            Assert.That(host.Output, Does.Contain("failed validation"));
            Assert.That(host.Output, Does.Contain("could not be associated with a report ID"));
            Assert.That(host.Output, Does.Contain("contained no usable report ID"));
            Assert.That(host.Output, Does.Contain("MaxDequeueCount"));
        });
    }
    private static async Task AssertCleanupAsync(string containerName, Exception? testException)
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

    private static int GetAvailablePort()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        return ((IPEndPoint)listener.LocalEndpoint).Port;
    }


    private static string EncodeBase64(string message) =>
        Convert.ToBase64String(Encoding.UTF8.GetBytes(message));
}
