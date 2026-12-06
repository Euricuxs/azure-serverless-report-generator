using Azure.Storage.Queues;
using ReportFunctions.Models;

namespace ReportFunctions.Services;

public sealed class AzureQueueReportJobQueue : IReportJobQueue
{
    public const string QueueName = "report-jobs";

    private readonly QueueClient queueClient;

    public AzureQueueReportJobQueue(string connectionString, string queueName = QueueName)
    {
        var queueClientOptions = new QueueClientOptions
        {
            MessageEncoding = QueueMessageEncoding.Base64
        };

        queueClient = new QueueClient(connectionString, queueName, queueClientOptions);
    }

    public async Task EnqueueAsync(ReportJob reportJob, CancellationToken cancellationToken = default)
    {
        await queueClient.CreateIfNotExistsAsync(cancellationToken: cancellationToken);

        var message = ReportJobJsonSerializer.Serialize(reportJob);
        await queueClient.SendMessageAsync(message, cancellationToken: cancellationToken);
    }
}
