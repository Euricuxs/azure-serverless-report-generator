using System.Text;
using Azure.Storage.Queues;
using NUnit.Framework;
using ReportFunctions.Models;
using ReportFunctions.Services;

namespace ReportFunctions.Tests;

[TestFixture]
[Category("Integration")]
[NonParallelizable]
public sealed class AzureQueueReportJobQueueIntegrationTests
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
    public async Task EnqueueAsync_UsesBase64AndPersistsCompleteReportJob()
    {
        var queueName = $"phase1-test-{Guid.NewGuid():N}";
        var rawQueueClient = AzuriteTestSupport.CreateQueueClient(queueName, QueueMessageEncoding.None);
        var reportJob = new ReportJob
        {
            Id = Guid.NewGuid(),
            ReportType = "Sales",
            Status = ReportJobStatus.Pending,
            CreatedAt = DateTimeOffset.UtcNow,
            CompletedAt = null
        };
        Exception? testException = null;

        try
        {
            var queue = new AzureQueueReportJobQueue(AzuriteTestSupport.ConnectionString, queueName);

            await queue.EnqueueAsync(reportJob);

            var receivedMessages = await rawQueueClient.ReceiveMessagesAsync(maxMessages: 1);
            Assert.That(receivedMessages.Value, Has.Length.EqualTo(1));

            var encodedMessage = receivedMessages.Value.Single().MessageText;
            var json = Encoding.UTF8.GetString(Convert.FromBase64String(encodedMessage));
            var receivedJob = ReportJobJsonSerializer.Deserialize(json);

            Assert.Multiple(() =>
            {
                Assert.That(receivedJob.Id, Is.EqualTo(reportJob.Id));
                Assert.That(receivedJob.ReportType, Is.EqualTo(reportJob.ReportType));
                Assert.That(receivedJob.Status, Is.EqualTo(reportJob.Status));
                Assert.That(receivedJob.CreatedAt, Is.EqualTo(reportJob.CreatedAt));
                Assert.That(receivedJob.CompletedAt, Is.EqualTo(reportJob.CompletedAt));
            });
        }
        catch (Exception exception)
        {
            testException = exception;
            throw;
        }
        finally
        {
            try
            {
                await rawQueueClient.DeleteIfExistsAsync();
            }
            catch (Exception cleanupException)
            {
                TestContext.Error.WriteLine(
                    $"Failed to clean up integration-test queue '{queueName}': {cleanupException}");

                if (testException is null)
                {
                    Assert.Fail($"Integration-test queue cleanup failed: {cleanupException.Message}");
                }
            }
        }
    }
}
