using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using NUnit.Framework;
using ReportFunctions.Functions;
using ReportFunctions.Models;
using ReportFunctions.Services;

namespace ReportFunctions.Tests;

[TestFixture]
public sealed class ReportJobPoisonQueueTriggerFunctionTests
{
    [Test]
    public async Task Run_WithKnownJob_MarksItFailed()
    {
        var repository = new Mock<IReportStatusRepository>();
        var function = new ReportJobPoisonQueueTriggerFunction(repository.Object, NullLogger<ReportJobPoisonQueueTriggerFunction>.Instance);
        var job = new ReportJob { Id = Guid.NewGuid(), ReportType = "Sales", Status = ReportJobStatus.Pending, CreatedAt = DateTimeOffset.UtcNow };

        await function.Run(ReportJobJsonSerializer.Serialize(job), CancellationToken.None);

        repository.Verify(item => item.MarkFailedAsync(
            job.Id,
            "ProcessingFailed",
            It.Is<string>(message => message.Contains("retry", StringComparison.OrdinalIgnoreCase)),
            It.IsAny<CancellationToken>()), Times.Once);
    }

    [Test]
    public async Task Run_WithMalformedMessage_DoesNotWriteStatus()
    {
        var repository = new Mock<IReportStatusRepository>();
        var function = new ReportJobPoisonQueueTriggerFunction(repository.Object, NullLogger<ReportJobPoisonQueueTriggerFunction>.Instance);

        await function.Run("not-json", CancellationToken.None);

        repository.Verify(item => item.MarkFailedAsync(It.IsAny<Guid>(), It.IsAny<string>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Test]
    public async Task Run_WhenTableStorageFails_PropagatesExceptionForHostRetry()
    {
        var repository = new Mock<IReportStatusRepository>();
        var expectedException = new InvalidOperationException("Table Storage unavailable.");
        var job = CreateValidJob();
        repository
            .Setup(item => item.MarkFailedAsync(job.Id, It.IsAny<string>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(expectedException);
        var function = CreateFunction(repository.Object);

        var actualException = Assert.ThrowsAsync<InvalidOperationException>(() =>
            function.Run(ReportJobJsonSerializer.Serialize(job), CancellationToken.None));

        Assert.That(actualException, Is.SameAs(expectedException));
        repository.Verify(item => item.MarkFailedAsync(
            job.Id,
            "ProcessingFailed",
            It.IsAny<string?>(),
            It.IsAny<CancellationToken>()), Times.Once);
    }

    [Test]
    public async Task Run_WhenStatusRecordIsMissing_LogsAndAcknowledgesWithoutCreatingRecord()
    {
        var repository = new Mock<IReportStatusRepository>();
        var job = CreateValidJob();
        repository
            .Setup(item => item.MarkFailedAsync(job.Id, It.IsAny<string>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new ReportStatusNotFoundException(job.Id));
        var logger = new Moq.Mock<Microsoft.Extensions.Logging.ILogger<ReportJobPoisonQueueTriggerFunction>>();
        var function = new ReportJobPoisonQueueTriggerFunction(repository.Object, logger.Object);

        Assert.DoesNotThrowAsync(() => function.Run(ReportJobJsonSerializer.Serialize(job), CancellationToken.None));

        repository.Verify(item => item.MarkFailedAsync(
            job.Id,
            It.IsAny<string>(),
            It.IsAny<string?>(),
            It.IsAny<CancellationToken>()), Times.Once);
        logger.Verify(item => item.Log(
            Microsoft.Extensions.Logging.LogLevel.Warning,
            It.IsAny<Microsoft.Extensions.Logging.EventId>(),
            It.Is<It.IsAnyType>((state, _) => state.ToString()!.Contains("no status record", StringComparison.Ordinal)),
            It.IsAny<ReportStatusNotFoundException>(),
            It.IsAny<Func<It.IsAnyType, Exception?, string>>()), Times.Once);
    }

    [Test]
    public async Task Run_WithMissingReportId_DoesNotWriteStatus()
    {
        var repository = new Mock<IReportStatusRepository>();
        var function = CreateFunction(repository.Object);
        var job = new ReportJob
        {
            Id = Guid.Empty,
            ReportType = "Sales",
            Status = ReportJobStatus.Pending,
            CreatedAt = DateTimeOffset.UtcNow
        };

        await function.Run(ReportJobJsonSerializer.Serialize(job), CancellationToken.None);

        repository.Verify(item => item.MarkFailedAsync(
            It.IsAny<Guid>(),
            It.IsAny<string>(),
            It.IsAny<string?>(),
            It.IsAny<CancellationToken>()), Times.Never);
    }


    [TestCase(ReportStatus.Processing, ReportStatus.Failed)]
    [TestCase(ReportStatus.Completed, ReportStatus.Completed)]
    [TestCase(ReportStatus.Failed, ReportStatus.Failed)]
    [TestCase(ReportStatus.SubmissionFailed, ReportStatus.SubmissionFailed)]
    public async Task Run_PreservesTerminalStatusTransitions(ReportStatus initial, ReportStatus expected)
    {
        var job = CreateValidJob();
        var repository = new StatefulStatusRepository(job.Id, initial);
        var function = CreateFunction(repository);

        await function.Run(ReportJobJsonSerializer.Serialize(job), CancellationToken.None);

        Assert.That(repository.GetStatus(job.Id), Is.EqualTo(expected));
    }

    [Test]
    public void Run_WhenTableUpdateFails_PropagatesException()
    {
        var job = CreateValidJob();
        var expected = new InvalidOperationException("Table update failed.");
        var repository = new StatefulStatusRepository(job.Id, ReportStatus.Processing)
        {
            Failure = expected
        };
        var function = CreateFunction(repository);

        var actual = Assert.ThrowsAsync<InvalidOperationException>(() =>
            function.Run(ReportJobJsonSerializer.Serialize(job), CancellationToken.None));

        Assert.That(actual, Is.SameAs(expected));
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
        Assert.That(repository.MarkFailedCallCount, Is.EqualTo(2));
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

        public Exception? Failure { get; init; }

        public int MarkFailedCallCount { get; private set; }

        public ReportStatus GetStatus(Guid id)
        {
            Assert.That(id, Is.EqualTo(reportId));
            return status;
        }

        public Task CreatePendingAsync(ReportStatusRecord record, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task<ReportStatusRecord?> GetOwnedAsync(Guid id, string ownerId, CancellationToken cancellationToken = default) =>
        Task.FromResult<ReportStatusRecord?>(null);

    public Task<ReportStatusRecord?> GetAsync(Guid id, CancellationToken cancellationToken = default) =>
            Task.FromResult<ReportStatusRecord?>(new ReportStatusRecord { Id = reportId, Status = status });

        public Task<ReportStatusClaimResult> TryClaimProcessingAsync(Guid id, string leaseId, DateTimeOffset now, TimeSpan leaseDuration, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task MarkSubmissionFailedAsync(Guid id, string failureCode, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task MarkCompletedAsync(Guid id, string leaseId, ReportStorageReference storageReference, DateTimeOffset completedAt, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task MarkFailedAsync(Guid id, string failureCode, string? failureMessage = null, CancellationToken cancellationToken = default)
        {
            MarkFailedCallCount++;
            if (Failure is not null)
            {
                throw Failure;
            }

            if (status is not (ReportStatus.Completed or ReportStatus.Failed or ReportStatus.SubmissionFailed))
            {
                status = ReportStatus.Failed;
            }

            return Task.CompletedTask;
        }
    }
}
