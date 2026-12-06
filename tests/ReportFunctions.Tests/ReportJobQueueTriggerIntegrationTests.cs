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
        if (!await AzuriteTestSupport.IsQueueServiceAvailableAsync())
        {
            Assert.Ignore(
                "Azurite Queue service is unavailable at 127.0.0.1:10001. Start it with " +
                "docker compose -f infrastructure/docker-compose.yml up -d before running Integration tests.");
        }
    }

    [Test]
    public async Task FunctionsHost_ConsumesValidBase64ReportJobAndRemovesMessage()
    {
        var port = GetAvailablePort();
        await using var host = await FunctionsHostProcess.StartAsync(port);

        var reportJob = new ReportJob
        {
            Id = Guid.NewGuid(),
            ReportType = "Integration-Sales",
            Status = ReportJobStatus.Pending,
            CreatedAt = DateTimeOffset.UtcNow,
            CompletedAt = null
        };
        var json = ReportJobJsonSerializer.Serialize(reportJob);
        var encodedMessage = EncodeBase64(json);

        var producer = new AzureQueueReportJobQueue(AzuriteTestSupport.ConnectionString);
        await producer.EnqueueAsync(reportJob);

        await AzuriteTestSupport.WaitUntilAsync(
            () => Task.FromResult(host.Output.Contains(reportJob.Id.ToString(), StringComparison.Ordinal)),
            TimeSpan.FromSeconds(45),
            TimeSpan.FromMilliseconds(500),
            $"the Queue Trigger to log valid job {reportJob.Id}");

        Assert.That(host.Output, Does.Contain("ProcessReportJob"));
        Assert.That(host.Output, Does.Contain("Succeeded"));

        var rawQueue = AzuriteTestSupport.CreateQueueClient(
            AzureQueueReportJobQueue.QueueName,
            QueueMessageEncoding.None);

        await AzuriteTestSupport.WaitUntilAsync(
            async () => !await AzuriteTestSupport.QueueContainsMessageAsync(rawQueue, encodedMessage),
            TimeSpan.FromSeconds(30),
            TimeSpan.FromMilliseconds(500),
            $"valid job {reportJob.Id} to be removed from {AzureQueueReportJobQueue.QueueName}");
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

    private static int GetAvailablePort()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        return ((IPEndPoint)listener.LocalEndpoint).Port;
    }

    private static string EncodeBase64(string message) =>
        Convert.ToBase64String(Encoding.UTF8.GetBytes(message));
}


