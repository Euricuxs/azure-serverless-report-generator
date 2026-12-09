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
            !await AzuriteTestSupport.IsBlobServiceAvailableAsync())
        {
            Assert.Ignore(
                "Azurite Queue and Blob services are required at 127.0.0.1:10001 and 127.0.0.1:10000. Start them with " +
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
            var producer = new AzureQueueReportJobQueue(AzuriteTestSupport.ConnectionString);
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

            Assert.Multiple(() =>
            {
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

        var invalidJsonMessage = EncodeBase64(invalidJson);
        var invalidJobMessage = EncodeBase64(invalidJobJson);
        var poisonQueue = AzuriteTestSupport.CreateQueueClient(
            $"{AzureQueueReportJobQueue.QueueName}-poison",
            QueueMessageEncoding.None);

        await AzuriteTestSupport.WaitUntilAsync(
            async () =>
            {
                var messages = await poisonQueue.PeekMessagesAsync(maxMessages: 32);
                var messageTexts = messages.Value.Select(message => message.MessageText).ToHashSet(StringComparer.Ordinal);
                return messageTexts.Contains(invalidJsonMessage) && messageTexts.Contains(invalidJobMessage);
            },
            TimeSpan.FromMinutes(3),
            TimeSpan.FromSeconds(1),
            "invalid messages to reach report-jobs-poison after retrying");

        Assert.That(host.Output, Does.Contain("could not be deserialized"));
        Assert.That(host.Output, Does.Contain("failed validation"));
        Assert.That(host.Output, Does.Contain("MaxDequeueCount"));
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
