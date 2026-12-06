using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Azure.Storage.Queues;
using NUnit.Framework;
using ReportFunctions.Models;
using ReportFunctions.Services;

namespace ReportFunctions.Tests;

[TestFixture]
[Category("Integration")]
public sealed class AzureQueueReportJobQueueIntegrationTests
{
    private static readonly JsonSerializerOptions SerializerOptions = new(JsonSerializerDefaults.Web)
    {
        Converters = { new JsonStringEnumConverter() }
    };

    [Test]
    public async Task EnqueueAsync_UsesBase64AndPersistsCompleteReportJob()
    {
        var connectionString = "UseDevelopmentStorage=true";
        var queueName = $"phase1-test-{Guid.NewGuid():N}";
        var rawQueueClient = new QueueClient(
            connectionString,
            queueName,
            new QueueClientOptions
            {
                MessageEncoding = QueueMessageEncoding.None
            });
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
            var queue = new AzureQueueReportJobQueue(connectionString, queueName);

            await queue.EnqueueAsync(reportJob);

            var receivedMessages = await rawQueueClient.ReceiveMessagesAsync(maxMessages: 1);
            Assert.That(receivedMessages.Value, Has.Length.EqualTo(1));

            var encodedMessage = receivedMessages.Value.Single().MessageText;
            var json = Encoding.UTF8.GetString(Convert.FromBase64String(encodedMessage));
            var receivedJob = JsonSerializer.Deserialize<ReportJob>(json, SerializerOptions);

            Assert.That(receivedJob, Is.Not.Null);
            Assert.Multiple(() =>
            {
                Assert.That(receivedJob!.Id, Is.EqualTo(reportJob.Id));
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
