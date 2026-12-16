using Azure;
using Azure.Data.Tables;
using Azure.Data.Tables.Models;
using Azure.Core;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using NUnit.Framework;
using ReportFunctions.Functions;
using ReportFunctions.Models;
using ReportFunctions.Services;
using Microsoft.Extensions.Options;

namespace ReportFunctions.Tests;

[TestFixture]
public sealed class ReportJobPoisonQueueTriggerFunctionTests
{
    [Test]
    public async Task Run_WithKnownJob_MarksItFailed()
    {
        var repository = new Mock<IReportStatusRepository>();
        var job = CreateValidJob();
        repository
            .Setup(item => item.TryMarkPoisonFailedAsync(job.Id, It.IsAny<string>(), It.IsAny<string?>(), It.IsAny<DateTimeOffset>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ReportPoisonTransitionResult(ReportPoisonTransitionOutcome.MarkedFailed));
        var function = CreateFunction(repository.Object);

        await function.Run(ReportJobJsonSerializer.Serialize(job), CancellationToken.None);

        repository.Verify(item => item.TryMarkPoisonFailedAsync(
            job.Id,
            "ProcessingFailed",
            It.Is<string>(message => message.Contains("retry", StringComparison.OrdinalIgnoreCase)),
            It.IsAny<DateTimeOffset>(),
            It.IsAny<CancellationToken>()), Times.Once);
    }

    [Test]
    public async Task Run_WithMalformedMessage_DoesNotWriteStatus()
    {
        var repository = new Mock<IReportStatusRepository>();
        var function = CreateFunction(repository.Object);

        await function.Run("not-json", CancellationToken.None);

        repository.Verify(item => item.TryMarkPoisonFailedAsync(It.IsAny<Guid>(), It.IsAny<string>(), It.IsAny<string?>(), It.IsAny<DateTimeOffset>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Test]
    public async Task Run_WithMissingRecord_AcknowledgesWithoutCreatingRecord()
    {
        var repository = new Mock<IReportStatusRepository>();
        var job = CreateValidJob();
        repository
            .Setup(item => item.TryMarkPoisonFailedAsync(job.Id, It.IsAny<string>(), It.IsAny<string?>(), It.IsAny<DateTimeOffset>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ReportPoisonTransitionResult(ReportPoisonTransitionOutcome.Missing));
        var function = CreateFunction(repository.Object);

        Assert.DoesNotThrowAsync(() => function.Run(ReportJobJsonSerializer.Serialize(job), CancellationToken.None));
    }

    [TestCase(ReportPoisonTransitionOutcome.AlreadyCompleted)]
    [TestCase(ReportPoisonTransitionOutcome.AlreadyFailed)]
    [TestCase(ReportPoisonTransitionOutcome.SubmissionFailed)]
    [TestCase(ReportPoisonTransitionOutcome.ActiveLease)]
    public async Task Run_WithPreservingOutcome_AcknowledgesWithoutChangingStatus(ReportPoisonTransitionOutcome outcome)
    {
        var repository = new Mock<IReportStatusRepository>();
        var job = CreateValidJob();
        repository
            .Setup(item => item.TryMarkPoisonFailedAsync(job.Id, It.IsAny<string>(), It.IsAny<string?>(), It.IsAny<DateTimeOffset>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ReportPoisonTransitionResult(outcome));
        var function = CreateFunction(repository.Object);

        Assert.DoesNotThrowAsync(() => function.Run(ReportJobJsonSerializer.Serialize(job), CancellationToken.None));
        repository.Verify(item => item.TryMarkPoisonFailedAsync(job.Id, It.IsAny<string>(), It.IsAny<string?>(), It.IsAny<DateTimeOffset>(), It.IsAny<CancellationToken>()), Times.Once);
    }

    [Test]
    public void Run_WhenTableStorageFails_PropagatesExceptionForHostRetry()
    {
        var repository = new Mock<IReportStatusRepository>();
        var expectedException = new InvalidOperationException("Table Storage unavailable.");
        var job = CreateValidJob();
        repository
            .Setup(item => item.TryMarkPoisonFailedAsync(job.Id, It.IsAny<string>(), It.IsAny<string?>(), It.IsAny<DateTimeOffset>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(expectedException);
        var function = CreateFunction(repository.Object);

        var actualException = Assert.ThrowsAsync<InvalidOperationException>(() =>
            function.Run(ReportJobJsonSerializer.Serialize(job), CancellationToken.None));

        Assert.That(actualException, Is.SameAs(expectedException));
    }

    [Test]
    public async Task Run_RepeatedHandling_IsIdempotent()
    {
        var job = CreateValidJob();
        var repository = new StatefulStatusRepository(job.Id, ReportStatus.Processing);
        var function = CreateFunction(repository);
        var message = ReportJobJsonSerializer.Serialize(job);

        await function.Run(message, CancellationToken.None);
        await function.Run(message, CancellationToken.None);

        Assert.That(repository.GetStatus(job.Id), Is.EqualTo(ReportStatus.Failed));
        Assert.That(repository.PoisonTransitionCallCount, Is.EqualTo(2));
    }

    [Test]
    public async Task TryMarkPoisonFailedAsync_ReturnsConcurrencyConflictAfterThreeAttempts()
    {
        var tableClient = new AlwaysConflictTableClient();
        var repository = new AzureTableReportStatusRepository(
            tableClient,
            Options.Create(new ReportFunctions.Configuration.ReportStatusStorageOptions
            {
                ConnectionString = "UseDevelopmentStorage=true",
                TableName = "status"
            }));

        var result = await repository.TryMarkPoisonFailedAsync(
            Guid.NewGuid(),
            "ProcessingFailed",
            "retry exhausted",
            DateTimeOffset.UtcNow);

        Assert.Multiple(() =>
        {
            Assert.That(result.Outcome, Is.EqualTo(ReportPoisonTransitionOutcome.ConcurrencyConflict));
            Assert.That(tableClient.GetEntityCallCount, Is.EqualTo(3));
            Assert.That(tableClient.UpdateEntityCallCount, Is.EqualTo(3));
        });
    }
    [Test]
    public void Run_WhenPoisonTransitionHasPersistentConcurrencyConflict_PropagatesRetryableException()
    {
        var tableClient = new AlwaysConflictTableClient();
        var repository = new AzureTableReportStatusRepository(
            tableClient,
            Options.Create(new ReportFunctions.Configuration.ReportStatusStorageOptions
            {
                ConnectionString = "UseDevelopmentStorage=true",
                TableName = "status"
            }));
        var function = CreateFunction(repository);
        var job = CreateValidJob();

        var exception = Assert.ThrowsAsync<ReportStatusConcurrencyException>(() =>
            function.Run(ReportJobJsonSerializer.Serialize(job), CancellationToken.None));

        Assert.That(exception!.Message, Does.Contain("Poison failure transition conflicted"));
        Assert.That(tableClient.GetEntityCallCount, Is.EqualTo(3));
        Assert.That(tableClient.UpdateEntityCallCount, Is.EqualTo(3));
    }
    private static ReportJobPoisonQueueTriggerFunction CreateFunction(IReportStatusRepository repository) =>
        new(repository, NullLogger<ReportJobPoisonQueueTriggerFunction>.Instance);

    private static ReportJob CreateValidJob() => new()
    {
        Id = Guid.NewGuid(),
        ReportType = "Sales",
        Status = ReportJobStatus.Pending,
        CreatedAt = DateTimeOffset.UtcNow
    };

    private sealed class StatefulStatusRepository : IReportStatusRepository
    {
        private readonly Guid reportId;
        private ReportStatus status;

        public StatefulStatusRepository(Guid reportId, ReportStatus status)
        {
            this.reportId = reportId;
            this.status = status;
        }

        public int PoisonTransitionCallCount { get; private set; }

        public ReportStatus GetStatus(Guid id)
        {
            Assert.That(id, Is.EqualTo(reportId));
            return status;
        }

        public Task CreatePendingAsync(ReportStatusRecord record, CancellationToken cancellationToken = default) => throw new NotSupportedException();

        public Task<ReportStatusRecord?> GetAsync(Guid id, CancellationToken cancellationToken = default) => Task.FromResult<ReportStatusRecord?>(null);

        public Task<ReportStatusRecord?> GetOwnedAsync(Guid id, string ownerId, CancellationToken cancellationToken = default) => Task.FromResult<ReportStatusRecord?>(null);

        public Task<ReportStatusClaimResult> TryClaimProcessingAsync(Guid id, string leaseId, DateTimeOffset now, TimeSpan leaseDuration, CancellationToken cancellationToken = default) => throw new NotSupportedException();

        public Task MarkSubmissionFailedAsync(Guid id, string failureCode, CancellationToken cancellationToken = default) => throw new NotSupportedException();

        public Task MarkCompletedAsync(Guid id, string leaseId, ReportStorageReference storageReference, DateTimeOffset completedAt, CancellationToken cancellationToken = default) => throw new NotSupportedException();

        public Task<ReportPoisonTransitionResult> TryMarkPoisonFailedAsync(Guid id, string failureCode, string? failureMessage, DateTimeOffset now, CancellationToken cancellationToken = default)
        {
            PoisonTransitionCallCount++;
            if (status == ReportStatus.Completed)
            {
                return Task.FromResult(new ReportPoisonTransitionResult(ReportPoisonTransitionOutcome.AlreadyCompleted));
            }

            if (status == ReportStatus.Failed)
            {
                return Task.FromResult(new ReportPoisonTransitionResult(ReportPoisonTransitionOutcome.AlreadyFailed));
            }

            if (status == ReportStatus.SubmissionFailed)
            {
                return Task.FromResult(new ReportPoisonTransitionResult(ReportPoisonTransitionOutcome.SubmissionFailed));
            }

            status = ReportStatus.Failed;
            return Task.FromResult(new ReportPoisonTransitionResult(ReportPoisonTransitionOutcome.MarkedFailed));
        }

        public Task MarkFailedAsync(Guid id, string failureCode, string? failureMessage = null, CancellationToken cancellationToken = default) => throw new NotSupportedException();
    }

    private sealed class AlwaysConflictTableClient : TableClient
    {
        public AlwaysConflictTableClient()
            : base("UseDevelopmentStorage=true", "status")
        {
        }

        public int GetEntityCallCount { get; private set; }

        public int UpdateEntityCallCount { get; private set; }

        public override Task<Response<TableItem>> CreateIfNotExistsAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult<Response<TableItem>>(null!);

        public override Task<Response<T>> GetEntityAsync<T>(
            string partitionKey,
            string rowKey,
            IEnumerable<string>? select = null,
            CancellationToken cancellationToken = default)
        {
            GetEntityCallCount++;
            var entity = new TableEntity(partitionKey, rowKey)
            {
                ETag = new ETag("\"etag-1\""),
                ["ReportType"] = "Sales",
                ["Status"] = ReportStatus.Processing.ToString(),
                ["CreatedAt"] = DateTimeOffset.UtcNow,
                ["LastUpdatedAt"] = DateTimeOffset.UtcNow,
                ["AttemptCount"] = 1,
                ["ProcessingLeaseId"] = "newer-lease",
                ["ProcessingLeaseExpiresAt"] = DateTimeOffset.UtcNow.AddMinutes(-5)
            };
            return Task.FromResult<Response<T>>(new StubResponse<T>((T)(object)entity));
        }

        public override Task<Response> UpdateEntityAsync<T>(
            T entity,
            ETag ifMatch,
            TableUpdateMode mode,
            CancellationToken cancellationToken = default)
        {
            UpdateEntityCallCount++;
            throw new RequestFailedException(412, "Injected ETag conflict.");
        }
    }

    private sealed class StubResponse<T> : Response<T>
    {
        private readonly T value;

        public StubResponse(T value) => this.value = value;

        public override T Value => value;

        public override Response GetRawResponse() => new StubRawResponse();
    }

    private sealed class StubRawResponse : Response
    {
        public override int Status => 200;
        public override string ReasonPhrase => "OK";
        public override Stream? ContentStream { get; set; }
        public override string ClientRequestId { get; set; } = string.Empty;
        public override void Dispose() { }
        protected override bool ContainsHeader(string name) => false;
        protected override IEnumerable<HttpHeader> EnumerateHeaders() => [];
        protected override bool TryGetHeader(string name, out string value)
        {
            value = string.Empty;
            return false;
        }
        protected override bool TryGetHeaderValues(string name, out IEnumerable<string> values)
        {
            values = [];
            return false;
        }
    }
}
