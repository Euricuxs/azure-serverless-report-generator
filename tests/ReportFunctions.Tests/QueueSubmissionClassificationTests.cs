using Azure;
using Azure.Storage.Queues;
using Azure.Storage.Queues.Models;
using NUnit.Framework;
using ReportFunctions.Models;
using ReportFunctions.Services;

namespace ReportFunctions.Tests;

[TestFixture]
public sealed class QueueSubmissionClassificationTests
{
    private static readonly int[] HttpStatuses = [400, 401, 403, 404, 408, 409, 429, 500, 503];

    [TestCaseSource(nameof(HttpStatuses))]
    public void SendMessageFailure_IsAlwaysAmbiguousRegardlessOfHttpStatus(int status)
    {
        var exception = QueueSubmissionException.FromStatus(status, QueueSubmissionStage.SendMessage);

        Assert.Multiple(() =>
        {
            Assert.That(exception.OutcomeIsAmbiguous, Is.True);
            Assert.That(exception.Stage, Is.EqualTo(QueueSubmissionStage.SendMessage));
        });
    }

    [TestCaseSource(nameof(HttpStatuses))]
    public void QueueCreationFailure_IsConfirmedBeforeMessageSend(int status)
    {
        var exception = QueueSubmissionException.FromStatus(status, QueueSubmissionStage.EnsureQueue);

        Assert.Multiple(() =>
        {
            Assert.That(exception.OutcomeIsAmbiguous, Is.False);
            Assert.That(exception.Stage, Is.EqualTo(QueueSubmissionStage.EnsureQueue));
        });
    }

    [Test]
    public void TimeoutAndNetworkFailures_AreAmbiguousDuringSendMessage()
    {
        var timeout = QueueSubmissionException.From(new TimeoutException(), QueueSubmissionStage.SendMessage);
        var network = QueueSubmissionException.From(new HttpRequestException(), QueueSubmissionStage.SendMessage);

        Assert.Multiple(() =>
        {
            Assert.That(timeout.OutcomeIsAmbiguous, Is.True);
            Assert.That(network.OutcomeIsAmbiguous, Is.True);
        });
    }

    [Test]
    public void ExceptionsWithoutHttpStatus_UseOperationStagePolicy()
    {
        var send = QueueSubmissionException.From(new InvalidOperationException(), QueueSubmissionStage.SendMessage);
        var create = QueueSubmissionException.From(new InvalidOperationException(), QueueSubmissionStage.EnsureQueue);

        Assert.Multiple(() =>
        {
            Assert.That(send.OutcomeIsAmbiguous, Is.True);
            Assert.That(create.OutcomeIsAmbiguous, Is.False);
        });
    }

    [Test]
    public async Task EnqueueAsync_WhenQueueCreationFails_ClassifiesEnsureQueueAndDoesNotSend()
    {
        var expected = new InvalidOperationException("create failed");
        var queueClient = new StubQueueClient { CreateException = expected };
        var queue = new AzureQueueReportJobQueue(queueClient);

        var exception = Assert.ThrowsAsync<QueueSubmissionException>(() => queue.EnqueueAsync(CreateJob()));

        Assert.Multiple(() =>
        {
            Assert.That(exception!.Stage, Is.EqualTo(QueueSubmissionStage.EnsureQueue));
            Assert.That(exception.OutcomeIsAmbiguous, Is.False);
            Assert.That(exception.InnerException, Is.SameAs(expected));
            Assert.That(queueClient.CreateCallCount, Is.EqualTo(1));
            Assert.That(queueClient.SendCallCount, Is.EqualTo(0));
        });
    }

    [Test]
    public async Task EnqueueAsync_WhenSendFails_ClassifiesSendMessageAndPreservesOriginalException()
    {
        var expected = new InvalidOperationException("send failed");
        var queueClient = new StubQueueClient { SendException = expected };
        var queue = new AzureQueueReportJobQueue(queueClient);

        var exception = Assert.ThrowsAsync<QueueSubmissionException>(() => queue.EnqueueAsync(CreateJob()));

        Assert.Multiple(() =>
        {
            Assert.That(exception!.Stage, Is.EqualTo(QueueSubmissionStage.SendMessage));
            Assert.That(exception.OutcomeIsAmbiguous, Is.True);
            Assert.That(exception.InnerException, Is.SameAs(expected));
            Assert.That(queueClient.CreateCallCount, Is.EqualTo(1));
            Assert.That(queueClient.SendCallCount, Is.EqualTo(1));
        });
    }

    [Test]
    public void EnqueueAsync_WhenQueueCreationIsCancelled_PropagatesCancellation()
    {
        using var source = new CancellationTokenSource();
        source.Cancel();
        var queueClient = new StubQueueClient { CreateCancellationToken = source.Token };
        var queue = new AzureQueueReportJobQueue(queueClient);

        var exception = Assert.ThrowsAsync<OperationCanceledException>(() => queue.EnqueueAsync(CreateJob(), source.Token));

        Assert.That(exception!.CancellationToken, Is.EqualTo(source.Token));
        Assert.That(queueClient.SendCallCount, Is.EqualTo(0));
    }

    [Test]
    public void EnqueueAsync_WhenMessageSendIsCancelled_PropagatesCancellation()
    {
        using var source = new CancellationTokenSource();
        source.Cancel();
        var queueClient = new StubQueueClient { SendCancellationToken = source.Token };
        var queue = new AzureQueueReportJobQueue(queueClient);

        var exception = Assert.ThrowsAsync<OperationCanceledException>(() => queue.EnqueueAsync(CreateJob(), source.Token));

        Assert.That(exception!.CancellationToken, Is.EqualTo(source.Token));
        Assert.That(queueClient.CreateCallCount, Is.EqualTo(1));
        Assert.That(queueClient.SendCallCount, Is.EqualTo(1));
    }

    private static ReportJob CreateJob() => new()
    {
        Id = Guid.NewGuid(),
        ReportType = "Sales",
        Status = ReportJobStatus.Pending,
        CreatedAt = DateTimeOffset.UtcNow
    };

    private sealed class StubQueueClient : QueueClient
    {
        public StubQueueClient()
            : base("UseDevelopmentStorage=true", "queue-test")
        {
        }

        public Exception? CreateException { get; init; }

        public Exception? SendException { get; init; }

        public CancellationToken CreateCancellationToken { get; init; }

        public CancellationToken SendCancellationToken { get; init; }

        public int CreateCallCount { get; private set; }

        public int SendCallCount { get; private set; }

        public override Task<Response> CreateIfNotExistsAsync(
            IDictionary<string, string>? metadata = null,
            CancellationToken cancellationToken = default)
        {
            CreateCallCount++;
            if (CreateCancellationToken.IsCancellationRequested)
            {
                throw new OperationCanceledException(CreateCancellationToken);
            }

            if (CreateException is not null)
            {
                throw CreateException;
            }

            return Task.FromResult<Response>(null!);
        }

        public override Task<Response<SendReceipt>> SendMessageAsync(
            string messageText,
            CancellationToken cancellationToken = default)
        {
            SendCallCount++;
            if (SendCancellationToken.IsCancellationRequested)
            {
                throw new OperationCanceledException(SendCancellationToken);
            }

            if (SendException is not null)
            {
                throw SendException;
            }

            return Task.FromResult<Response<SendReceipt>>(null!);
        }
    }
}