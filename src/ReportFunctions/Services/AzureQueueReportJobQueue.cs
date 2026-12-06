using System.Text.Json;
using System.Text.Json.Serialization;
using Azure.Storage.Queues;
using ReportFunctions.Models;

namespace ReportFunctions.Services;

public sealed class AzureQueueReportJobQueue : IReportJobQueue
{
    public const string QueueName = "report-jobs";

    private static readonly JsonSerializerOptions SerializerOptions = new(JsonSerializerDefaults.Web)
    {
        Converters = { new JsonStringEnumConverter() }
    };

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

        var message = JsonSerializer.Serialize(reportJob, SerializerOptions);
        await queueClient.SendMessageAsync(message, cancellationToken: cancellationToken);
    }
}
