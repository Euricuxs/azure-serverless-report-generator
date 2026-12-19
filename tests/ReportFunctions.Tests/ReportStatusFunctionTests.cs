using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using NUnit.Framework;
using ReportFunctions.Functions;
using ReportFunctions.Models;
using ReportFunctions.Services;

namespace ReportFunctions.Tests;

[TestFixture]
public sealed class ReportStatusFunctionTests
{
    [Test]
    public async Task Run_WithInvalidId_ReturnsBadRequest()
    {
        var repository = new Mock<IReportStatusRepository>();
        var function = new ReportStatusFunction(repository.Object, NullLogger<ReportStatusFunction>.Instance);

        var result = await function.Run(CreateRequest(), AuthenticationTestSupport.Authenticated("user-a"), "not-a-guid", CancellationToken.None);

        Assert.That(result, Is.TypeOf<BadRequestObjectResult>());
        repository.Verify(item => item.GetOwnedAsync(It.IsAny<Guid>(), It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Test]
    public async Task Run_WithMissingRecord_ReturnsNotFound()
    {
        var repository = new Mock<IReportStatusRepository>();
        repository.Setup(item => item.GetOwnedAsync(It.IsAny<Guid>(), It.IsAny<string>(), It.IsAny<CancellationToken>())).ReturnsAsync((ReportStatusRecord?)null);
        var function = new ReportStatusFunction(repository.Object, NullLogger<ReportStatusFunction>.Instance);
        var id = Guid.NewGuid();

        var result = await function.Run(CreateRequest(), AuthenticationTestSupport.Authenticated("user-a"), id.ToString(), CancellationToken.None);

        Assert.That(result, Is.TypeOf<NotFoundObjectResult>());
    }

    [Test]
    public async Task Run_WithDifferentOwner_ReturnsNotFound()
    {
        var repository = new Mock<IReportStatusRepository>();
        repository.Setup(item => item.GetOwnedAsync(It.IsAny<Guid>(), "user-a", It.IsAny<CancellationToken>())).ReturnsAsync((ReportStatusRecord?)null);
        var function = new ReportStatusFunction(repository.Object, NullLogger<ReportStatusFunction>.Instance);

        var result = await function.Run(CreateRequest(), AuthenticationTestSupport.Authenticated("user-a"), Guid.NewGuid().ToString(), CancellationToken.None);

        Assert.That(result, Is.TypeOf<NotFoundObjectResult>());
    }

    [Test]
    public async Task Run_WithCompletedRecord_ReturnsPublicMetadataWithoutLeaseOrUri()
    {
        var id = Guid.NewGuid();
        var repository = new Mock<IReportStatusRepository>();
        repository.Setup(item => item.GetOwnedAsync(id, It.IsAny<string>(), It.IsAny<CancellationToken>())).ReturnsAsync(new ReportStatusRecord
        {
            Id = id,
            ReportType = "Sales",
            Status = ReportStatus.Completed,
            CreatedAt = DateTimeOffset.UtcNow.AddMinutes(-1),
            StartedAt = DateTimeOffset.UtcNow.AddSeconds(-30),
            CompletedAt = DateTimeOffset.UtcNow,
            LastUpdatedAt = DateTimeOffset.UtcNow,
            ProcessingLeaseId = "internal-lease",
            BlobUri = "http://127.0.0.1/report.csv?sig=secret",
            FileName = $"report-{id:N}.csv",
            ContentType = "text/csv; charset=utf-8",
            ContentLength = 10
        });
        var function = new ReportStatusFunction(repository.Object, NullLogger<ReportStatusFunction>.Instance);

        var result = await function.Run(CreateRequest(), AuthenticationTestSupport.Authenticated("user-a"), id.ToString(), CancellationToken.None);

        var response = result as OkObjectResult;
        Assert.That(response, Is.Not.Null);
        var payload = (ReportStatusResponse)response!.Value!;
        Assert.Multiple(() =>
        {
            Assert.That(payload.Status, Is.EqualTo(ReportStatus.Completed));
            Assert.That(payload.FileName, Is.EqualTo($"report-{id:N}.csv"));
            Assert.That(payload.ContentLength, Is.EqualTo(10));
            Assert.That(payload.FailureCode, Is.Null);
            Assert.That(response.Value!.ToString(), Does.Not.Contain("sig="));
            Assert.That(response.Value!.ToString(), Does.Not.Contain("internal-lease"));
            var serialized = JsonSerializer.Serialize(payload, new JsonSerializerOptions(JsonSerializerDefaults.Web));
            Assert.That(serialized, Does.Contain("\"status\":\"Completed\""));
        });
    }

    [TestCase(ReportStatus.Pending)]
    [TestCase(ReportStatus.Processing)]
    [TestCase(ReportStatus.Completed)]
    [TestCase(ReportStatus.Failed)]
    [TestCase(ReportStatus.SubmissionFailed)]
    public async Task Run_WithKnownStatus_ReturnsPublicStatusContract(ReportStatus status)
    {
        var id = Guid.NewGuid();
        var repository = new Mock<IReportStatusRepository>();
        repository.Setup(item => item.GetOwnedAsync(id, It.IsAny<string>(), It.IsAny<CancellationToken>())).ReturnsAsync(new ReportStatusRecord
        {
            Id = id,
            ReportType = "Sales",
            Status = status,
            CreatedAt = DateTimeOffset.UtcNow.AddMinutes(-1),
            StartedAt = status is ReportStatus.Processing or ReportStatus.Completed ? DateTimeOffset.UtcNow.AddSeconds(-30) : null,
            CompletedAt = status == ReportStatus.Completed ? DateTimeOffset.UtcNow : null,
            LastUpdatedAt = DateTimeOffset.UtcNow,
            ProcessingLeaseId = "private-lease",
            ETag = "private-etag",
            FileName = status == ReportStatus.Completed ? $"report-{id:N}.csv" : null,
            ContentType = status == ReportStatus.Completed ? "text/csv; charset=utf-8" : null,
            ContentLength = status == ReportStatus.Completed ? 10 : null,
            BlobUri = "https://storage.example/report.csv?sig=secret",
            FailureCode = status is ReportStatus.Failed or ReportStatus.SubmissionFailed ? "FailureCode" : null,
            FailureMessage = "private failure details"
        });
        var function = new ReportStatusFunction(repository.Object, NullLogger<ReportStatusFunction>.Instance);

        var result = await function.Run(CreateRequest(), AuthenticationTestSupport.Authenticated("user-a"), id.ToString(), CancellationToken.None);

        var response = result as OkObjectResult;
        Assert.That(response, Is.Not.Null);
        var payload = (ReportStatusResponse)response!.Value!;
        var serialized = JsonSerializer.Serialize(payload, new JsonSerializerOptions(JsonSerializerDefaults.Web));

        Assert.Multiple(() =>
        {
            Assert.That(response.StatusCode, Is.EqualTo(StatusCodes.Status200OK));
            Assert.That(payload.Status, Is.EqualTo(status));
            Assert.That(serialized, Does.Contain($"\"status\":\"{status}\""));
            Assert.That(serialized, Does.Not.Contain("private-lease"));
            Assert.That(serialized, Does.Not.Contain("private-etag"));
            Assert.That(serialized, Does.Not.Contain("storage.example"));
            Assert.That(serialized, Does.Not.Contain("sig="));
            Assert.That(serialized, Does.Not.Contain("private failure details"));
        });

        if (status == ReportStatus.Completed)
        {
            Assert.Multiple(() =>
            {
                Assert.That(payload.FileName, Is.EqualTo($"report-{id:N}.csv"));
                Assert.That(payload.ContentType, Is.EqualTo("text/csv; charset=utf-8"));
                Assert.That(payload.ContentLength, Is.EqualTo(10));
                Assert.That(payload.CompletedAt, Is.Not.Null);
            });
        }
        else
        {
            Assert.Multiple(() =>
            {
                Assert.That(payload.FileName, Is.Null);
                Assert.That(payload.ContentType, Is.Null);
                Assert.That(payload.ContentLength, Is.Null);
                Assert.That(payload.CompletedAt, Is.Null);
            });
        }

        if (status is ReportStatus.Failed or ReportStatus.SubmissionFailed)
        {
            Assert.That(payload.FailureCode, Is.EqualTo("FailureCode"));
        }
        else
        {
            Assert.That(payload.FailureCode, Is.Null);
        }
    }
    [Test]
    public async Task Run_WhenRepositoryFails_ReturnsServiceUnavailable()
    {
        var repository = new Mock<IReportStatusRepository>();
        repository.Setup(item => item.GetOwnedAsync(It.IsAny<Guid>(), It.IsAny<string>(), It.IsAny<CancellationToken>())).ThrowsAsync(new InvalidOperationException("secret"));
        var function = new ReportStatusFunction(repository.Object, NullLogger<ReportStatusFunction>.Instance);

        var result = await function.Run(CreateRequest(), AuthenticationTestSupport.Authenticated("user-a"), Guid.NewGuid().ToString(), CancellationToken.None);

        var error = result as ObjectResult;
        Assert.That(error!.StatusCode, Is.EqualTo(StatusCodes.Status503ServiceUnavailable));
        Assert.That(error.Value!.ToString(), Does.Not.Contain("secret"));
    }

    private static HttpRequest CreateRequest()
    {
        var context = new DefaultHttpContext();
        return context.Request;
    }
}
