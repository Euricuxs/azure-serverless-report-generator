using System.Text;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using NUnit.Framework;
using ReportFunctions.Functions;
using ReportFunctions.Models;
using ReportFunctions.Services;

namespace ReportFunctions.Tests;

[TestFixture]
public sealed class ReportSubmissionFunctionTests
{
    [Test]
    public async Task Run_WithValidRequest_EnqueuesPendingJobAndReturnsAccepted()
    {
        var queue = new Mock<IReportJobQueue>();
        var function = CreateFunction(queue);
        var request = CreateRequest("{\"reportType\":\"Sales\"}");
        var cancellationToken = new CancellationTokenSource().Token;

        var result = await function.Run(request, cancellationToken);

        var accepted = result as ObjectResult;
        Assert.That(accepted, Is.Not.Null);
        Assert.That(accepted!.StatusCode, Is.EqualTo(StatusCodes.Status202Accepted));
        queue.Verify(
            item => item.EnqueueAsync(
                It.Is<ReportJob>(job =>
                    job.Id != Guid.Empty &&
                    job.ReportType == "Sales" &&
                    job.Status == ReportJobStatus.Pending &&
                    job.CompletedAt == null &&
                    job.CreatedAt <= DateTimeOffset.UtcNow),
                It.Is<CancellationToken>(token => token == cancellationToken)),
            Times.Once);
    }

    [TestCase("{}")] 
    [TestCase("{\"reportType\":\"\"}")]
    [TestCase("{\"reportType\":\"   \"}")]
    public async Task Run_WithInvalidRequest_ReturnsBadRequest(string body)
    {
        var queue = new Mock<IReportJobQueue>();
        var function = CreateFunction(queue);
        var request = CreateRequest(body);

        var result = await function.Run(request, CancellationToken.None);

        Assert.That(result, Is.TypeOf<BadRequestObjectResult>());
        Assert.That(((BadRequestObjectResult)result).StatusCode, Is.EqualTo(StatusCodes.Status400BadRequest));
        queue.Verify(item => item.EnqueueAsync(It.IsAny<ReportJob>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Test]
    public async Task Run_WithNullReportType_ReturnsBadRequest()
    {
        var queue = new Mock<IReportJobQueue>();
        var function = CreateFunction(queue);
        var request = CreateRequest("{\"reportType\":null}");

        var result = await function.Run(request, CancellationToken.None);

        Assert.That(result, Is.TypeOf<BadRequestObjectResult>());
        Assert.That(((BadRequestObjectResult)result).StatusCode, Is.EqualTo(StatusCodes.Status400BadRequest));
        queue.Verify(item => item.EnqueueAsync(It.IsAny<ReportJob>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Test]
    public async Task Run_WithReportTypeLongerThan100Characters_ReturnsBadRequest()
    {
        var queue = new Mock<IReportJobQueue>();
        var function = CreateFunction(queue);
        var longReportType = new string('x', 101);
        var request = CreateRequest($"{{\"reportType\":\"{longReportType}\"}}");

        var result = await function.Run(request, CancellationToken.None);

        Assert.That(result, Is.TypeOf<BadRequestObjectResult>());
        Assert.That(((BadRequestObjectResult)result).StatusCode, Is.EqualTo(StatusCodes.Status400BadRequest));
        queue.Verify(item => item.EnqueueAsync(It.IsAny<ReportJob>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Test]
    public async Task Run_WithLeadingAndTrailingWhitespace_TrimsReportTypeBeforeEnqueueing()
    {
        var queue = new Mock<IReportJobQueue>();
        var function = CreateFunction(queue);
        var request = CreateRequest("{\"reportType\":\"  Sales  \"}");

        var result = await function.Run(request, CancellationToken.None);

        Assert.That(result, Is.TypeOf<ObjectResult>());
        queue.Verify(
            item => item.EnqueueAsync(
                It.Is<ReportJob>(job => job.ReportType == "Sales"),
                It.IsAny<CancellationToken>()),
            Times.Once);
    }

    [Test]
    public async Task Run_WhenQueueSubmissionIsCancelled_PropagatesCancellation()
    {
        using var cancellationSource = new CancellationTokenSource();
        var queue = new Mock<IReportJobQueue>();
        queue
            .Setup(item => item.EnqueueAsync(It.IsAny<ReportJob>(), It.IsAny<CancellationToken>()))
            .Callback<ReportJob, CancellationToken>((_, _) => cancellationSource.Cancel())
            .ThrowsAsync(new OperationCanceledException(cancellationSource.Token));
        var function = CreateFunction(queue);
        var request = CreateRequest("{\"reportType\":\"Sales\"}");

        var exception = Assert.ThrowsAsync<OperationCanceledException>(async () =>
            await function.Run(request, cancellationSource.Token));

        Assert.That(exception, Is.Not.Null);
        queue.Verify(
            item => item.EnqueueAsync(It.IsAny<ReportJob>(), It.Is<CancellationToken>(token => token == cancellationSource.Token)),
            Times.Once);
    }

    [Test]
    public async Task Run_WhenQueueSubmissionFails_ReturnsInternalServerError()
    {
        var queue = new Mock<IReportJobQueue>();
        queue
            .Setup(item => item.EnqueueAsync(It.IsAny<ReportJob>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException("Queue unavailable."));
        var function = CreateFunction(queue);
        var request = CreateRequest("{\"reportType\":\"Sales\"}");

        var result = await function.Run(request, CancellationToken.None);

        var error = result as ObjectResult;
        Assert.That(error, Is.Not.Null);
        Assert.That(error!.StatusCode, Is.EqualTo(StatusCodes.Status500InternalServerError));
    }

    private static ReportSubmissionFunction CreateFunction(Mock<IReportJobQueue> queue)
    {
        return new ReportSubmissionFunction(
            queue.Object,
            NullLogger<ReportSubmissionFunction>.Instance);
    }

    private static HttpRequest CreateRequest(string body)
    {
        var context = new DefaultHttpContext();
        var request = context.Request;
        request.ContentType = "application/json";
        request.Body = new MemoryStream(Encoding.UTF8.GetBytes(body));
        return request;
    }
}
