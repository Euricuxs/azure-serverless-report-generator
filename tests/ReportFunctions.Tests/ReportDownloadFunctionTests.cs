using System.Text;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Abstractions;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using NUnit.Framework;
using ReportFunctions.Functions;
using ReportFunctions.Models;
using ReportFunctions.Services;

namespace ReportFunctions.Tests;

[TestFixture]
public sealed class ReportDownloadFunctionTests
{
    [TestCase("not-a-guid")]
    [TestCase("00000000-0000-0000-0000-000000000000")]
    public async Task Run_WithInvalidId_ReturnsBadRequestAndDoesNotAccessStorage(string id)
    {
        var repository = new Mock<IReportStatusRepository>();
        var storage = new Mock<IReportStorage>();
        var function = CreateFunction(repository, storage);

        var result = await function.Run(CreateRequest(), AuthenticationTestSupport.Authenticated("user-a"), id, CancellationToken.None);

        Assert.That(result, Is.TypeOf<BadRequestObjectResult>());
        repository.Verify(item => item.GetOwnedAsync(It.IsAny<Guid>(), It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
        storage.Verify(item => item.DownloadAsync(It.IsAny<ReportStorageLocation>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Test]
    public async Task Run_WhenOwnerDoesNotMatch_ReturnsNotFoundWithoutAccessingBlob()
    {
        var repository = new Mock<IReportStatusRepository>();
        repository.Setup(item => item.GetOwnedAsync(It.IsAny<Guid>(), "user-a", It.IsAny<CancellationToken>())).ReturnsAsync((ReportStatusRecord?)null);
        var storage = new Mock<IReportStorage>();
        var function = CreateFunction(repository, storage);

        var result = await function.Run(CreateRequest(), AuthenticationTestSupport.Authenticated("user-a"), Guid.NewGuid().ToString(), CancellationToken.None);

        Assert.That(result, Is.TypeOf<NotFoundObjectResult>());
        storage.Verify(item => item.DownloadAsync(It.IsAny<ReportStorageLocation>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Test]
    public async Task Run_WhenReportDoesNotExist_ReturnsNotFound()
    {
        var repository = new Mock<IReportStatusRepository>();
        repository.Setup(item => item.GetOwnedAsync(It.IsAny<Guid>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((ReportStatusRecord?)null);
        var storage = new Mock<IReportStorage>();
        var function = CreateFunction(repository, storage);

        var result = await function.Run(CreateRequest(), AuthenticationTestSupport.Authenticated("user-a"), Guid.NewGuid().ToString(), CancellationToken.None);

        Assert.That(result, Is.TypeOf<NotFoundObjectResult>());
        storage.Verify(item => item.DownloadAsync(It.IsAny<ReportStorageLocation>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [TestCase(ReportStatus.Pending, "Report is not ready.")]
    [TestCase(ReportStatus.Processing, "Report is not ready.")]
    [TestCase(ReportStatus.Failed, "Report is not available.")]
    [TestCase(ReportStatus.SubmissionFailed, "Report is not available.")]
    public async Task Run_WhenReportIsNotCompleted_ReturnsConflictWithoutAccessingBlob(
        ReportStatus status,
        string expectedError)
    {
        var id = Guid.NewGuid();
        var repository = new Mock<IReportStatusRepository>();
        repository.Setup(item => item.GetOwnedAsync(id, It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(CreateRecord(id, status));
        var storage = new Mock<IReportStorage>();
        var function = CreateFunction(repository, storage);

        var result = await function.Run(CreateRequest(), AuthenticationTestSupport.Authenticated("user-a"), id.ToString(), CancellationToken.None);

        var conflict = result as ConflictObjectResult;
        Assert.That(conflict, Is.Not.Null);
        Assert.That(conflict!.StatusCode, Is.EqualTo(StatusCodes.Status409Conflict));
        Assert.That(conflict.Value!.ToString(), Does.Contain(expectedError));
        storage.Verify(item => item.DownloadAsync(It.IsAny<ReportStorageLocation>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Test]
    public async Task Run_WithCompletedReport_ReturnsStreamingAttachmentWithSafeMetadata()
    {
        var id = Guid.NewGuid();
        var stream = new MemoryStream(Encoding.UTF8.GetBytes("a,b\r\n1,2\r\n"));
        var repository = new Mock<IReportStatusRepository>();
        repository.Setup(item => item.GetOwnedAsync(id, It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(CreateRecord(id, ReportStatus.Completed));
        var storage = new Mock<IReportStorage>();
        storage.Setup(item => item.DownloadAsync(
                It.Is<ReportStorageLocation>(location =>
                    location.ContainerName == "reports" &&
                    location.BlobName == $"reports/{id:N}.csv"),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ReportStorageDownload(stream, "application/octet-stream", stream.Length));
        var request = CreateRequest();
        var function = CreateFunction(repository, storage);

        var result = await function.Run(request, AuthenticationTestSupport.Authenticated("user-a"), id.ToString(), CancellationToken.None);

        var file = result as FileStreamResult;
        Assert.That(file, Is.Not.Null);
        Assert.Multiple(() =>
        {
            Assert.That(file!.FileStream, Is.SameAs(stream));
            Assert.That(file.ContentType, Is.EqualTo("text/csv; charset=utf-8"));
            Assert.That(file.FileDownloadName, Is.EqualTo($"report-{id:N}.csv"));
            Assert.That(file.EnableRangeProcessing, Is.False);
            Assert.That(request.HttpContext.Response.ContentLength, Is.EqualTo(stream.Length));
            Assert.That(stream.CanRead, Is.True);
        });
        repository.Verify(item => item.GetOwnedAsync(id, It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Once);
        storage.Verify(item => item.DownloadAsync(It.IsAny<ReportStorageLocation>(), It.IsAny<CancellationToken>()), Times.Once);
    }

    [Test]
    public async Task Run_WithZeroLengthBlob_ReturnsZeroContentLength()
    {
        var id = Guid.NewGuid();
        var stream = new MemoryStream();
        var repository = new Mock<IReportStatusRepository>();
        repository.Setup(item => item.GetOwnedAsync(id, It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(CreateRecord(id, ReportStatus.Completed));
        var storage = new Mock<IReportStorage>();
        storage.Setup(item => item.DownloadAsync(It.IsAny<ReportStorageLocation>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ReportStorageDownload(stream, null, 0));
        var request = CreateRequest();
        var function = CreateFunction(repository, storage);

        var result = await function.Run(request, AuthenticationTestSupport.Authenticated("user-a"), id.ToString(), CancellationToken.None);

        Assert.That(result, Is.TypeOf<FileStreamResult>());
        Assert.That(request.HttpContext.Response.ContentLength, Is.EqualTo(0));
    }

    [Test]
    public async Task Run_WhenCompletedBlobIsMissing_ReturnsNotFoundWithoutExposingDetails()
    {
        var id = Guid.NewGuid();
        var repository = new Mock<IReportStatusRepository>();
        repository.Setup(item => item.GetOwnedAsync(id, It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(CreateRecord(id, ReportStatus.Completed));
        var storage = new Mock<IReportStorage>();
        storage.Setup(item => item.DownloadAsync(It.IsAny<ReportStorageLocation>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new ReportBlobNotFoundException());
        var function = CreateFunction(repository, storage);

        var result = await function.Run(CreateRequest(), AuthenticationTestSupport.Authenticated("user-a"), id.ToString(), CancellationToken.None);

        var notFound = result as NotFoundObjectResult;
        Assert.That(notFound, Is.Not.Null);
        Assert.Multiple(() =>
        {
            Assert.That(notFound!.StatusCode, Is.EqualTo(StatusCodes.Status404NotFound));
            Assert.That(notFound.Value!.ToString(), Does.Contain("Report file was not found."));
            Assert.That(notFound.Value.ToString(), Does.Not.Contain("BlobNotFound"));
        });
    }

    [Test]
    public async Task Run_WhenBlobStorageFails_ReturnsServiceUnavailableWithoutExposingDetails()
    {
        var id = Guid.NewGuid();
        var repository = new Mock<IReportStatusRepository>();
        repository.Setup(item => item.GetOwnedAsync(id, It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(CreateRecord(id, ReportStatus.Completed));
        var storage = new Mock<IReportStorage>();
        storage.Setup(item => item.DownloadAsync(It.IsAny<ReportStorageLocation>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException("connection string secret"));
        var function = CreateFunction(repository, storage);

        var result = await function.Run(CreateRequest(), AuthenticationTestSupport.Authenticated("user-a"), id.ToString(), CancellationToken.None);

        var error = result as ObjectResult;
        Assert.That(error!.StatusCode, Is.EqualTo(StatusCodes.Status503ServiceUnavailable));
        Assert.That(error.Value!.ToString(), Does.Not.Contain("connection string secret"));
    }

    [Test]
    public async Task Run_WhenStatusStorageFails_ReturnsServiceUnavailableWithoutAccessingBlob()
    {
        var repository = new Mock<IReportStatusRepository>();
        repository.Setup(item => item.GetOwnedAsync(It.IsAny<Guid>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException("table secret"));
        var storage = new Mock<IReportStorage>();
        var function = CreateFunction(repository, storage);

        var result = await function.Run(CreateRequest(), AuthenticationTestSupport.Authenticated("user-a"), Guid.NewGuid().ToString(), CancellationToken.None);

        var error = result as ObjectResult;
        Assert.That(error!.StatusCode, Is.EqualTo(StatusCodes.Status503ServiceUnavailable));
        Assert.That(error.Value!.ToString(), Does.Not.Contain("table secret"));
        storage.Verify(item => item.DownloadAsync(It.IsAny<ReportStorageLocation>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [TestCase(null)]
    [TestCase("reports/other.csv")]
    public async Task Run_WithInvalidCompletedBlobReference_ReturnsServiceUnavailableWithoutDownloading(
        string? blobName)
    {
        var id = Guid.NewGuid();
        var repository = new Mock<IReportStatusRepository>();
        repository.Setup(item => item.GetOwnedAsync(id, It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ReportStatusRecord
            {
                Id = id,
                Status = ReportStatus.Completed,
                ReportType = "Sales",
                CreatedAt = DateTimeOffset.UtcNow,
                LastUpdatedAt = DateTimeOffset.UtcNow,
                ContainerName = "reports",
                BlobName = blobName
            });
        var storage = new Mock<IReportStorage>();
        var function = CreateFunction(repository, storage);

        var result = await function.Run(CreateRequest(), AuthenticationTestSupport.Authenticated("user-a"), id.ToString(), CancellationToken.None);

        Assert.That(((ObjectResult)result).StatusCode, Is.EqualTo(StatusCodes.Status503ServiceUnavailable));
        storage.Verify(item => item.DownloadAsync(It.IsAny<ReportStorageLocation>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Test]
    public void Run_WhenRepositoryIsCancelled_PropagatesCancellation()
    {
        using var source = new CancellationTokenSource();
        source.Cancel();
        var repository = new Mock<IReportStatusRepository>();
        repository.Setup(item => item.GetOwnedAsync(It.IsAny<Guid>(), It.IsAny<string>(), source.Token))
            .ThrowsAsync(new OperationCanceledException(source.Token));
        var function = CreateFunction(repository, new Mock<IReportStorage>());

        Assert.ThrowsAsync<OperationCanceledException>(() =>
            function.Run(CreateRequest(), AuthenticationTestSupport.Authenticated("user-a"), Guid.NewGuid().ToString(), source.Token));
    }

    [Test]
    public async Task Run_WhenBlobDownloadIsCancelled_PropagatesCancellation()
    {
        using var source = new CancellationTokenSource();
        var id = Guid.NewGuid();
        var repository = new Mock<IReportStatusRepository>();
        repository.Setup(item => item.GetOwnedAsync(id, It.IsAny<string>(), source.Token))
            .ReturnsAsync(CreateRecord(id, ReportStatus.Completed));
        var storage = new Mock<IReportStorage>();
        storage.Setup(item => item.DownloadAsync(It.IsAny<ReportStorageLocation>(), source.Token))
            .ThrowsAsync(new OperationCanceledException(source.Token));
        var function = CreateFunction(repository, storage);

        source.Cancel();
        Assert.ThrowsAsync<OperationCanceledException>(() =>
            function.Run(CreateRequest(), AuthenticationTestSupport.Authenticated("user-a"), id.ToString(), source.Token));
    }

    [Test]
    public async Task Run_DoesNotModifyCompletedStatusRecord()
    {
        var id = Guid.NewGuid();
        var record = CreateRecord(id, ReportStatus.Completed);
        record.CompletedAt = DateTimeOffset.UtcNow.AddMinutes(-1);
        record.ProcessingLeaseId = "none";
        record.AttemptCount = 2;
        var originalCompletedAt = record.CompletedAt;
        var originalAttemptCount = record.AttemptCount;
        var repository = new Mock<IReportStatusRepository>();
        repository.Setup(item => item.GetOwnedAsync(id, It.IsAny<string>(), It.IsAny<CancellationToken>())).ReturnsAsync(record);
        var stream = new MemoryStream([1, 2, 3]);
        var storage = new Mock<IReportStorage>();
        storage.Setup(item => item.DownloadAsync(It.IsAny<ReportStorageLocation>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ReportStorageDownload(stream, null, stream.Length));
        var function = CreateFunction(repository, storage);

        _ = await function.Run(CreateRequest(), AuthenticationTestSupport.Authenticated("user-a"), id.ToString(), CancellationToken.None);

        Assert.Multiple(() =>
        {
            Assert.That(record.Status, Is.EqualTo(ReportStatus.Completed));
            Assert.That(record.CompletedAt, Is.EqualTo(originalCompletedAt));
            Assert.That(record.ProcessingLeaseId, Is.EqualTo("none"));
            Assert.That(record.AttemptCount, Is.EqualTo(originalAttemptCount));
        });
        repository.Verify(item => item.CreatePendingAsync(It.IsAny<ReportStatusRecord>(), It.IsAny<CancellationToken>()), Times.Never);
        repository.Verify(item => item.MarkCompletedAsync(It.IsAny<Guid>(), It.IsAny<string>(), It.IsAny<ReportStorageReference>(), It.IsAny<DateTimeOffset>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Test]
    public async Task FileResultExecution_DisposesStreamAfterResponseExecution()
    {
        var id = Guid.NewGuid();
        var stream = new TrackingStream(Encoding.UTF8.GetBytes("a,b\r\n"));
        var repository = new Mock<IReportStatusRepository>();
        repository.Setup(item => item.GetOwnedAsync(id, It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(CreateRecord(id, ReportStatus.Completed));
        var storage = new Mock<IReportStorage>();
        storage.Setup(item => item.DownloadAsync(It.IsAny<ReportStorageLocation>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ReportStorageDownload(stream, null, stream.Length));
        var request = CreateRequest();
        request.Body = new MemoryStream();
        var function = CreateFunction(repository, storage);

        var result = (FileStreamResult)await function.Run(request, AuthenticationTestSupport.Authenticated("user-a"), id.ToString(), CancellationToken.None);
        var actionContext = new ActionContext(request.HttpContext, new RouteData(), new ActionDescriptor());

        await result.ExecuteResultAsync(actionContext);

        Assert.That(stream.WasDisposed, Is.True);
    }

    private static ReportDownloadFunction CreateFunction(
        Mock<IReportStatusRepository> repository,
        Mock<IReportStorage> storage) => new(
            repository.Object,
            storage.Object,
            NullLogger<ReportDownloadFunction>.Instance);

    private static ReportStatusRecord CreateRecord(Guid id, ReportStatus status) => new()
    {
        Id = id,
        ReportType = "Sales",
        Status = status,
        CreatedAt = DateTimeOffset.UtcNow.AddMinutes(-1),
        LastUpdatedAt = DateTimeOffset.UtcNow,
        CompletedAt = status == ReportStatus.Completed ? DateTimeOffset.UtcNow : null,
        ContainerName = status == ReportStatus.Completed ? "reports" : null,
        BlobName = status == ReportStatus.Completed ? $"reports/{id:N}.csv" : null,
        OwnerId = "user-a",
        FileName = status == ReportStatus.Completed ? $"report-{id:N}.csv" : null
    };

    private static HttpRequest CreateRequest()
    {
        var context = new DefaultHttpContext
        {
            RequestServices = new ServiceCollection()
                .AddLogging()
                .AddMvcCore()
                .Services
                .BuildServiceProvider()
        };
        return context.Request;
    }

    private sealed class TrackingStream : MemoryStream
    {
        public TrackingStream(byte[] buffer)
            : base(buffer)
        {
        }

        public bool WasDisposed { get; private set; }

        protected override void Dispose(bool disposing)
        {
            WasDisposed = true;
            base.Dispose(disposing);
        }
    }
}
