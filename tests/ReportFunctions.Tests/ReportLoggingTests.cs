using System.Text;
using Azure;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Moq;
using NUnit.Framework;
using ReportFunctions.Configuration;
using ReportFunctions.Functions;
using ReportFunctions.Logging;
using ReportFunctions.Models;
using ReportFunctions.Security;
using ReportFunctions.Services;

namespace ReportFunctions.Tests;

[TestFixture]
public sealed class ReportLoggingTests
{
    [Test]
    public void EventCatalog_UsesStableIdsAndNames()
    {
        Assert.Multiple(() =>
        {
            Assert.That(ReportLog.Events.ReportSubmissionAccepted.Id, Is.EqualTo(2800));
            Assert.That(ReportLog.Events.ReportSubmissionAccepted.Name, Is.EqualTo("ReportSubmissionAccepted"));
            Assert.That(ReportLog.Events.ReportQueueSubmissionFailed.Id, Is.EqualTo(2801));
            Assert.That(ReportLog.Events.ReportProcessingStarted.Id, Is.EqualTo(2802));
            Assert.That(ReportLog.Events.ReportProcessingCompleted.Id, Is.EqualTo(2808));
            Assert.That(ReportLog.Events.AuthenticationValidationFailed.Id, Is.EqualTo(2820));
        });
    }

    [Test]
    public async Task SubmissionAccepted_ContainsStructuredCorrelationProperties()
    {
        var queue = new Mock<IReportJobQueue>();
        var repository = new Mock<IReportStatusRepository>();
        repository.Setup(item => item.CreatePendingAsync(It.IsAny<ReportStatusRecord>(), It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);
        var logger = new RecordingLogger<ReportSubmissionFunction>();
        var function = new ReportSubmissionFunction(queue.Object, repository.Object, logger);

        var result = await function.Run(
            CreateRequest("{\"reportType\":\"Sales\"}"),
            AuthenticationTestSupport.Authenticated("user-a"),
            CancellationToken.None);

        Assert.That(result, Is.Not.Null);
        var entry = logger.Entries.Single(item => item.EventId == ReportLog.Events.ReportSubmissionAccepted);
        Assert.Multiple(() =>
        {
            Assert.That(entry.Level, Is.EqualTo(LogLevel.Information));
            Assert.That(entry["ReportJobId"], Is.Not.Null);
            Assert.That(entry["ReportType"], Is.EqualTo("Sales"));
            Assert.That(entry["ReportStatus"], Is.EqualTo("Pending"));
            Assert.That(entry.Exception, Is.Null);
        });
    }

    [Test]
    public async Task QueueProcessing_ContainsAttemptCountDurationAndBlobProperties()
    {
        var reportJob = CreateJob();
        var claimRecord = new ReportStatusRecord
        {
            Id = reportJob.Id,
            ReportType = reportJob.ReportType,
            Status = ReportStatus.Processing,
            AttemptCount = 3,
            CreatedAt = reportJob.CreatedAt,
            LastUpdatedAt = DateTimeOffset.UtcNow
        };
        var repository = new Mock<IReportStatusRepository>();
        repository.Setup(item => item.TryClaimProcessingAsync(
                reportJob.Id,
                It.IsAny<string>(),
                It.IsAny<DateTimeOffset>(),
                It.IsAny<TimeSpan>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ReportStatusClaimResult(ReportStatusClaimOutcome.Claimed, claimRecord));
        repository.Setup(item => item.MarkCompletedAsync(
                reportJob.Id,
                It.IsAny<string>(),
                It.IsAny<ReportStorageReference>(),
                It.IsAny<DateTimeOffset>(),
                It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);
        var generator = new Mock<IReportCsvGenerator>();
        generator.Setup(item => item.GenerateAsync(It.IsAny<ReportJob>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new GeneratedReport("report.csv", "text/csv; charset=utf-8", [1, 2, 3]));
        var storage = new Mock<IReportStorage>();
        storage.Setup(item => item.StoreAsync(It.IsAny<ReportJob>(), It.IsAny<GeneratedReport>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ReportStorageReference(
                "reports",
                $"reports/{reportJob.Id:N}.csv",
                new Uri("http://127.0.0.1/reports/file.csv"),
                "text/csv; charset=utf-8",
                3));
        var logger = new RecordingLogger<ReportJobQueueTriggerFunction>();
        var function = new ReportJobQueueTriggerFunction(generator.Object, storage.Object, repository.Object, logger);

        await function.Run(ReportJobJsonSerializer.Serialize(reportJob), CancellationToken.None);

        var start = logger.Entries.Single(item => item.EventId == ReportLog.Events.ReportProcessingStarted);
        var upload = logger.Entries.Single(item => item.EventId == ReportLog.Events.BlobUploadSucceeded);
        var completed = logger.Entries.Single(item => item.EventId == ReportLog.Events.ReportProcessingCompleted);
        Assert.Multiple(() =>
        {
            Assert.That(start.Level, Is.EqualTo(LogLevel.Information));
            Assert.That(start["ReportJobId"], Is.EqualTo(reportJob.Id));
            Assert.That(start["AttemptCount"], Is.EqualTo(3));
            Assert.That(upload["ReportJobId"], Is.EqualTo(reportJob.Id));
            Assert.That(upload["ContentLength"], Is.EqualTo(3L));
            Assert.That(completed["ReportJobId"], Is.EqualTo(reportJob.Id));
            Assert.That(completed["ReportStatus"], Is.EqualTo("Completed"));
            Assert.That(completed["AttemptCount"], Is.EqualTo(3));
            Assert.That(completed["ProcessingDurationMs"], Is.TypeOf<long>());
        });
    }

    [Test]
    public void QueueProcessingFailure_LogsSafeMetadataAndPreservesExceptionPropagation()
    {
        var reportJob = CreateJob();
        var expected = new RequestFailedException(503, "connection-string-secret sas=secret", "StorageFailure", null);
        var repository = CreateClaimingRepository(reportJob);
        var generator = new Mock<IReportCsvGenerator>();
        generator.Setup(item => item.GenerateAsync(It.IsAny<ReportJob>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(expected);
        var logger = new RecordingLogger<ReportJobQueueTriggerFunction>();
        var function = new ReportJobQueueTriggerFunction(
            generator.Object,
            Mock.Of<IReportStorage>(),
            repository.Object,
            logger);

        var actual = Assert.ThrowsAsync<RequestFailedException>(() =>
            function.Run(ReportJobJsonSerializer.Serialize(reportJob), CancellationToken.None));

        var entry = logger.Entries.Single(item => item.EventId == ReportLog.Events.ReportGenerationFailed);
        var serialized = string.Join(" ", entry.Properties.Select(item => $"{item.Key}={item.Value}"));
        Assert.Multiple(() =>
        {
            Assert.That(actual, Is.SameAs(expected));
            Assert.That(entry.Level, Is.EqualTo(LogLevel.Error));
            Assert.That(entry.Exception, Is.Null);
            Assert.That(entry["ExceptionType"], Is.EqualTo(nameof(RequestFailedException)));
            Assert.That(entry["StatusCode"], Is.EqualTo(503));
            Assert.That(entry["ErrorCode"], Is.EqualTo("StorageFailure"));
            Assert.That(serialized, Does.Not.Contain("connection-string-secret"));
            Assert.That(serialized, Does.Not.Contain("sas=secret"));
            Assert.That(serialized, Does.Not.Contain("StackTrace"));
        });
    }

    [Test]
    public async Task DownloadMissingBlob_UsesWarningWithoutExceptionDetails()
    {
        var id = Guid.NewGuid();
        var repository = new Mock<IReportStatusRepository>();
        repository.Setup(item => item.GetOwnedAsync(id, "user-a", It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ReportStatusRecord
            {
                Id = id,
                ReportType = "Sales",
                OwnerId = "user-a",
                Status = ReportStatus.Completed,
                CreatedAt = DateTimeOffset.UtcNow,
                LastUpdatedAt = DateTimeOffset.UtcNow,
                ContainerName = "reports",
                BlobName = $"reports/{id:N}.csv"
            });
        var storage = new Mock<IReportStorage>();
        storage.Setup(item => item.DownloadAsync(It.IsAny<ReportStorageLocation>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new ReportBlobNotFoundException());
        var logger = new RecordingLogger<ReportDownloadFunction>();
        var function = new ReportDownloadFunction(repository.Object, storage.Object, logger);

        var result = await function.Run(
            new DefaultHttpContext().Request,
            AuthenticationTestSupport.Authenticated("user-a"),
            id.ToString(),
            CancellationToken.None);

        var entry = logger.Entries.Single(item => item.EventId == ReportLog.Events.ReportDownloadBlobMissing);
        Assert.Multiple(() =>
        {
            Assert.That(result, Is.TypeOf<Microsoft.AspNetCore.Mvc.NotFoundObjectResult>());
            Assert.That(entry.Level, Is.EqualTo(LogLevel.Warning));
            Assert.That(entry["ReportJobId"], Is.EqualTo(id));
            Assert.That(entry.Exception, Is.Null);
        });
    }

    [Test]
    public async Task JwtValidationFailure_LogsOnlyExceptionTypeAndNeverToken()
    {
        var logger = new RecordingLogger<JwtAuthenticationMiddleware>();
        var middleware = new JwtAuthenticationMiddleware(
            Options.Create(new AuthenticationOptions
            {
                Issuer = AuthenticationTestSupport.Issuer,
                Audience = AuthenticationTestSupport.Audience,
                SigningKey = AuthenticationTestSupport.SigningKey
            }),
            logger);
        var validToken = AuthenticationTestSupport.CreateToken("token-subject-secret");
        var segments = validToken.Split('.');
        var malformedHeader = Convert.ToBase64String(Encoding.UTF8.GetBytes("not-json"))
            .TrimEnd('=')
            .Replace('+', '-')
            .Replace('/', '_');
        var token = $"{malformedHeader}.{segments[1]}.{segments[2]}";

        _ = await middleware.ValidateTokenAsync(token);

        Assert.That(logger.Entries, Is.Not.Empty);
        var entry = logger.Entries.Single(item => item.EventId == ReportLog.Events.AuthenticationValidationFailed);
        var serialized = string.Join(" ", entry.Properties.Select(item => $"{item.Key}={item.Value}"));
        Assert.Multiple(() =>
        {
            Assert.That(entry.Level, Is.EqualTo(LogLevel.Debug));
            Assert.That(entry.Exception, Is.Null);
            Assert.That(serialized, Does.Not.Contain(token));
            Assert.That(serialized, Does.Not.Contain("token-subject-secret"));
            Assert.That(serialized, Does.Not.Contain("Authorization"));
        });
    }

    [Test]
    public async Task ConcurrencyConflict_UsesConcurrencyFailureCategory()
    {
        var reportJob = CreateJob();
        var repository = new Mock<IReportStatusRepository>();
        repository.Setup(item => item.TryClaimProcessingAsync(reportJob.Id, It.IsAny<string>(), It.IsAny<DateTimeOffset>(), It.IsAny<TimeSpan>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ReportStatusClaimResult(ReportStatusClaimOutcome.ConcurrencyConflict));
        var logger = new RecordingLogger<ReportJobQueueTriggerFunction>();
        var function = new ReportJobQueueTriggerFunction(Mock.Of<IReportCsvGenerator>(), Mock.Of<IReportStorage>(), repository.Object, logger);

        Assert.ThrowsAsync<InvalidOperationException>(() => function.Run(ReportJobJsonSerializer.Serialize(reportJob), CancellationToken.None));

        var entry = logger.Entries.Single(item => item.EventId == ReportLog.Events.ReportProcessingLeaseRejected);
        Assert.Multiple(() =>
        {
            Assert.That(entry.Level, Is.EqualTo(LogLevel.Warning));
            Assert.That(entry.EventId.Name, Is.EqualTo("ReportProcessingLeaseRejected"));
            Assert.That(entry["ReportJobId"], Is.EqualTo(reportJob.Id));
            Assert.That(entry["FailureCategory"], Is.EqualTo("ConcurrencyConflict"));
            Assert.That(entry.Exception, Is.Null);
        });
    }

    [Test]
    public void StatusClaimDependencyFailure_UsesErrorEventAndPreservesException()
    {
        var reportJob = CreateJob();
        var expected = new RequestFailedException(503, "connection-string-secret sas=secret", "TableUnavailable", null);
        var repository = new Mock<IReportStatusRepository>();
        repository.Setup(item => item.TryClaimProcessingAsync(reportJob.Id, It.IsAny<string>(), It.IsAny<DateTimeOffset>(), It.IsAny<TimeSpan>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(expected);
        var logger = new RecordingLogger<ReportJobQueueTriggerFunction>();
        var function = new ReportJobQueueTriggerFunction(Mock.Of<IReportCsvGenerator>(), Mock.Of<IReportStorage>(), repository.Object, logger);

        var actual = Assert.ThrowsAsync<RequestFailedException>(() => function.Run(ReportJobJsonSerializer.Serialize(reportJob), CancellationToken.None));
        var entry = logger.Entries.Single(item => item.EventId == ReportLog.Events.ReportStatusClaimFailed);
        var state = string.Join(" ", entry.Properties.Select(item => $"{item.Key}={item.Value}"));
        Assert.Multiple(() =>
        {
            Assert.That(actual, Is.SameAs(expected));
            Assert.That(entry.Level, Is.EqualTo(LogLevel.Error));
            Assert.That(entry.EventId.Name, Is.EqualTo("ReportStatusClaimFailed"));
            Assert.That(entry["ReportJobId"], Is.EqualTo(reportJob.Id));
            Assert.That(entry["FailureCategory"], Is.EqualTo("StatusClaim"));
            Assert.That(entry["ExceptionType"], Is.EqualTo(nameof(RequestFailedException)));
            Assert.That(entry["StatusCode"], Is.EqualTo(503));
            Assert.That(entry["ErrorCode"], Is.EqualTo("TableUnavailable"));
            Assert.That(entry.Exception, Is.Null);
            Assert.That(state, Does.Not.Contain("connection-string-secret"));
            Assert.That(state, Does.Not.Contain("sas=secret"));
        });
    }

    [Test]
    public async Task ProcessingSkipped_UsesDebugLevel()
    {
        var reportJob = CreateJob();
        var repository = new Mock<IReportStatusRepository>();
        repository.Setup(item => item.TryClaimProcessingAsync(reportJob.Id, It.IsAny<string>(), It.IsAny<DateTimeOffset>(), It.IsAny<TimeSpan>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ReportStatusClaimResult(ReportStatusClaimOutcome.AlreadyCompleted));
        var logger = new RecordingLogger<ReportJobQueueTriggerFunction>();
        var function = new ReportJobQueueTriggerFunction(Mock.Of<IReportCsvGenerator>(), Mock.Of<IReportStorage>(), repository.Object, logger);

        await function.Run(ReportJobJsonSerializer.Serialize(reportJob), CancellationToken.None);

        var entry = logger.Entries.Single(item => item.EventId == ReportLog.Events.ReportProcessingSkipped);
        Assert.Multiple(() =>
        {
            Assert.That(entry.Level, Is.EqualTo(LogLevel.Debug));
            Assert.That(entry.EventId.Name, Is.EqualTo("ReportProcessingSkipped"));
            Assert.That(entry["ReportJobId"], Is.EqualTo(reportJob.Id));
        });
    }

    [Test]
    public async Task LeaseReclaimed_EmitsReclaimedEvent()
    {
        var reportJob = CreateJob();
        var repository = CreateClaimingRepository(reportJob);
        repository.Setup(item => item.TryClaimProcessingAsync(reportJob.Id, It.IsAny<string>(), It.IsAny<DateTimeOffset>(), It.IsAny<TimeSpan>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ReportStatusClaimResult(ReportStatusClaimOutcome.LeaseReclaimed, new ReportStatusRecord
            {
                Id = reportJob.Id,
                ReportType = reportJob.ReportType,
                Status = ReportStatus.Processing,
                AttemptCount = 2,
                CreatedAt = reportJob.CreatedAt,
                LastUpdatedAt = DateTimeOffset.UtcNow
            }));
        var generator = new Mock<IReportCsvGenerator>();
        generator.Setup(item => item.GenerateAsync(It.IsAny<ReportJob>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new GeneratedReport("report.csv", "text/csv; charset=utf-8", [1]));
        var storage = new Mock<IReportStorage>();
        storage.Setup(item => item.StoreAsync(It.IsAny<ReportJob>(), It.IsAny<GeneratedReport>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ReportStorageReference("reports", $"reports/{reportJob.Id:N}.csv", new Uri("http://127.0.0.1/report.csv"), "text/csv; charset=utf-8", 1));
        var logger = new RecordingLogger<ReportJobQueueTriggerFunction>();
        var function = new ReportJobQueueTriggerFunction(generator.Object, storage.Object, repository.Object, logger);

        await function.Run(ReportJobJsonSerializer.Serialize(reportJob), CancellationToken.None);

        var entry = logger.Entries.Single(item => item.EventId == ReportLog.Events.ReportProcessingLeaseReclaimed);
        Assert.Multiple(() =>
        {
            Assert.That(entry.Level, Is.EqualTo(LogLevel.Warning));
            Assert.That(entry.EventId.Name, Is.EqualTo("ReportProcessingLeaseReclaimed"));
            Assert.That(entry["ReportJobId"], Is.EqualTo(reportJob.Id));
            Assert.That(entry["AttemptCount"], Is.EqualTo(2));
        });
    }

    [Test]
    public async Task SubmissionStatusPersistenceFailure_UsesDedicatedErrorEvent()
    {
        var queue = new Mock<IReportJobQueue>();
        queue.Setup(item => item.EnqueueAsync(It.IsAny<ReportJob>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new QueueSubmissionException("rejected", QueueSubmissionStage.EnsureQueue));
        var repository = new Mock<IReportStatusRepository>();
        repository.Setup(item => item.CreatePendingAsync(It.IsAny<ReportStatusRecord>(), It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);
        repository.Setup(item => item.MarkSubmissionFailedAsync(It.IsAny<Guid>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new RequestFailedException(503, "connection-string-secret", "TableUnavailable", null));
        var logger = new RecordingLogger<ReportSubmissionFunction>();
        var function = new ReportSubmissionFunction(queue.Object, repository.Object, logger);

        var result = await function.Run(CreateRequest("{\"reportType\":\"Sales\"}"), AuthenticationTestSupport.Authenticated("user-a"), CancellationToken.None);
        var error = result as Microsoft.AspNetCore.Mvc.ObjectResult;
        var entry = logger.Entries.Single(item => item.EventId == ReportLog.Events.ReportSubmissionStatusPersistenceFailed);
        Assert.Multiple(() =>
        {
            Assert.That(error?.StatusCode, Is.EqualTo(StatusCodes.Status503ServiceUnavailable));
            Assert.That(entry.Level, Is.EqualTo(LogLevel.Error));
            Assert.That(entry.EventId.Name, Is.EqualTo("ReportSubmissionStatusPersistenceFailed"));
            Assert.That(entry["ReportJobId"], Is.Not.Null);
            Assert.That(entry["FailureCategory"], Is.EqualTo("SubmissionStatusPersistence"));
            Assert.That(entry.Exception, Is.Null);
            Assert.That(string.Join(" ", entry.Properties.Select(item => $"{item.Key}={item.Value}")), Does.Not.Contain("connection-string-secret"));
        });
    }
    private static Mock<IReportStatusRepository> CreateClaimingRepository(ReportJob reportJob)
    {
        var repository = new Mock<IReportStatusRepository>();
        repository.Setup(item => item.TryClaimProcessingAsync(
                reportJob.Id,
                It.IsAny<string>(),
                It.IsAny<DateTimeOffset>(),
                It.IsAny<TimeSpan>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ReportStatusClaimResult(
                ReportStatusClaimOutcome.Claimed,
                new ReportStatusRecord
                {
                    Id = reportJob.Id,
                    ReportType = reportJob.ReportType,
                    Status = ReportStatus.Processing,
                    AttemptCount = 1,
                    CreatedAt = reportJob.CreatedAt,
                    LastUpdatedAt = DateTimeOffset.UtcNow
                }));
        return repository;
    }

    private static ReportJob CreateJob() => new()
    {
        Id = Guid.NewGuid(),
        ReportType = "Sales",
        Status = ReportJobStatus.Pending,
        CreatedAt = DateTimeOffset.UtcNow
    };

    private static HttpRequest CreateRequest(string body)
    {
        var context = new DefaultHttpContext();
        context.Request.ContentType = "application/json";
        context.Request.Body = new MemoryStream(Encoding.UTF8.GetBytes(body));
        return context.Request;
    }
}


