using Azure.Storage.Queues;
using ReportFunctions.Models;

namespace ReportFunctions.Services;

public sealed class AzureQueueReportJobQueue : IReportJobQueue
{
    public const string QueueName = "report-jobs";

    private readonly QueueClient queueClient;

    public AzureQueueReportJobQueue(string connectionString, string queueName = QueueName)
        : this(new QueueClient(connectionString, queueName, CreateQueueClientOptions()))
    {
    }

    internal AzureQueueReportJobQueue(QueueClient queueClient)
    {
        ArgumentNullException.ThrowIfNull(queueClient);
        this.queueClient = queueClient;
    }

    private static QueueClientOptions CreateQueueClientOptions() => new()
    {
        MessageEncoding = QueueMessageEncoding.Base64
    };

    public async Task EnqueueAsync(ReportJob reportJob, CancellationToken cancellationToken = default)
    {
        try
        {
            await queueClient.CreateIfNotExistsAsync(cancellationToken: cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception exception)
        {
            throw QueueSubmissionException.From(exception, QueueSubmissionStage.EnsureQueue);
        }

        var message = ReportJobJsonSerializer.Serialize(reportJob);

        try
        {
            await queueClient.SendMessageAsync(message, cancellationToken: cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception exception)
        {
            throw QueueSubmissionException.From(exception, QueueSubmissionStage.SendMessage);
        }
    }
}
