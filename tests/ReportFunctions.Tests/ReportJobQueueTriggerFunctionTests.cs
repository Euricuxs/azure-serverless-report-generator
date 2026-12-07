using Microsoft.Azure.Functions.Worker;
using NUnit.Framework;
using Moq;
using Microsoft.Extensions.Logging.Abstractions;
using ReportFunctions.Functions;
using ReportFunctions.Models;
using ReportFunctions.Services;

namespace ReportFunctions.Tests;

[TestFixture]
public sealed class ReportJobQueueTriggerFunctionTests
{
    [Test]
    public void Function_IsRegisteredWithExpectedQueueTrigger()
    {
        var method = typeof(ReportJobQueueTriggerFunction).GetMethod(nameof(ReportJobQueueTriggerFunction.Run));
        var functionAttribute = method?.GetCustomAttributes(typeof(FunctionAttribute), inherit: false).Cast<FunctionAttribute>().SingleOrDefault();
        var triggerAttribute = method?.GetParameters()[0].GetCustomAttributes(typeof(QueueTriggerAttribute), inherit: false).Cast<QueueTriggerAttribute>().SingleOrDefault();

        Assert.That(functionAttribute, Is.Not.Null);
        Assert.That(functionAttribute!.Name, Is.EqualTo("ProcessReportJob"));
        Assert.That(triggerAttribute, Is.Not.Null);
        Assert.That(triggerAttribute!.QueueName, Is.EqualTo(AzureQueueReportJobQueue.QueueName));
        Assert.That(triggerAttribute.Connection, Is.EqualTo("AzureWebJobsStorage"));
    }

    [Test]
    public async Task Run_WithValidSerializedReportJob_GeneratesReport()
    {
        var reportJob = CreateValidJob();
        var generator = new Mock<IReportCsvGenerator>();
        generator
            .Setup(item => item.GenerateAsync(It.IsAny<ReportJob>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new GeneratedReport("report.csv", ReportCsvGenerator.CsvContentType, [1, 2, 3]));
        var function = CreateFunction(generator.Object);

        await function.Run(ReportJobJsonSerializer.Serialize(reportJob), CancellationToken.None);

        generator.Verify(
            item => item.GenerateAsync(
                It.Is<ReportJob>(job => job.Id == reportJob.Id && job.ReportType == "Sales"),
                It.IsAny<CancellationToken>()),
            Times.Once);
    }

    [Test]
    public async Task Run_TrimsReportTypeBeforeGenerating()
    {
        var generator = new Mock<IReportCsvGenerator>();
        generator
            .Setup(item => item.GenerateAsync(It.IsAny<ReportJob>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new GeneratedReport("report.csv", ReportCsvGenerator.CsvContentType, [1]));
        var function = CreateFunction(generator.Object);
        var job = CreateValidJob("  Sales  ");

        await function.Run(ReportJobJsonSerializer.Serialize(job), CancellationToken.None);

        generator.Verify(item => item.GenerateAsync(
            It.Is<ReportJob>(candidate => candidate.ReportType == "Sales"),
            It.IsAny<CancellationToken>()), Times.Once);
    }

    [Test]
    public void Run_PropagatesUnsupportedReportTypeException()
    {
        var expectedException = new UnsupportedReportTypeException("Inventory");
        var generator = new Mock<IReportCsvGenerator>();
        generator
            .Setup(item => item.GenerateAsync(It.IsAny<ReportJob>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(expectedException);
        var function = CreateFunction(generator.Object);

        var actualException = Assert.ThrowsAsync<UnsupportedReportTypeException>(() =>
            function.Run(ReportJobJsonSerializer.Serialize(CreateValidJob()), CancellationToken.None));

        Assert.That(actualException, Is.SameAs(expectedException));
        generator.Verify(
            item => item.GenerateAsync(It.IsAny<ReportJob>(), It.IsAny<CancellationToken>()),
            Times.Once);
    }

    [Test]
    public void Run_PropagatesMidOperationCancellationAndSuppliesCancellationToken()
    {
        using var cancellationSource = new CancellationTokenSource();
        var suppliedToken = cancellationSource.Token;
        var generatorInvoked = false;
        var generator = new Mock<IReportCsvGenerator>();
        generator
            .Setup(item => item.GenerateAsync(It.IsAny<ReportJob>(), It.IsAny<CancellationToken>()))
            .Callback<ReportJob, CancellationToken>((_, token) =>
            {
                generatorInvoked = true;
                Assert.That(token, Is.EqualTo(suppliedToken));
            })
            .ThrowsAsync(new OperationCanceledException(suppliedToken));
        var function = CreateFunction(generator.Object);

        var exception = Assert.ThrowsAsync<OperationCanceledException>(() =>
            function.Run(ReportJobJsonSerializer.Serialize(CreateValidJob()), suppliedToken));

        Assert.Multiple(() =>
        {
            Assert.That(generatorInvoked, Is.True);
            Assert.That(exception!.CancellationToken, Is.EqualTo(suppliedToken));
        });
        generator.Verify(
            item => item.GenerateAsync(It.IsAny<ReportJob>(), suppliedToken),
            Times.Once);
    }
    [Test]
    public void Run_PropagatesGeneratorFailure()
    {
        var generator = new Mock<IReportCsvGenerator>();
        generator
            .Setup(item => item.GenerateAsync(It.IsAny<ReportJob>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException("generation failed"));
        var function = CreateFunction(generator.Object);

        var exception = Assert.ThrowsAsync<InvalidOperationException>(() =>
            function.Run(ReportJobJsonSerializer.Serialize(CreateValidJob()), CancellationToken.None));

        Assert.That(exception!.Message, Is.EqualTo("generation failed"));
    }

    [Test]
    public void Run_PropagatesCancellationToken()
    {
        using var cancellationSource = new CancellationTokenSource();
        var generator = new Mock<IReportCsvGenerator>();
        generator
            .Setup(item => item.GenerateAsync(It.IsAny<ReportJob>(), cancellationSource.Token))
            .ReturnsAsync(new GeneratedReport("report.csv", ReportCsvGenerator.CsvContentType, [1]));
        var function = CreateFunction(generator.Object);

        Assert.DoesNotThrowAsync(() =>
            function.Run(ReportJobJsonSerializer.Serialize(CreateValidJob()), cancellationSource.Token));
        generator.Verify(item => item.GenerateAsync(It.IsAny<ReportJob>(), cancellationSource.Token), Times.Once);
    }

    [Test]
    public void Run_WithInvalidJson_ThrowsInvalidDataExceptionAndDoesNotGenerate()
    {
        var generator = new Mock<IReportCsvGenerator>();
        var function = CreateFunction(generator.Object);

        var exception = Assert.ThrowsAsync<InvalidDataException>(() => function.Run("not-json", CancellationToken.None));

        Assert.That(exception!.InnerException, Is.TypeOf<System.Text.Json.JsonException>());
        generator.Verify(
            item => item.GenerateAsync(It.IsAny<ReportJob>(), It.IsAny<CancellationToken>()),
            Times.Never);
    }

    [Test]
    public void Run_WithInvalidReportJob_ThrowsInvalidDataExceptionAndDoesNotGenerate()
    {
        var generator = new Mock<IReportCsvGenerator>();
        var function = CreateFunction(generator.Object);
        var invalidJob = new ReportJob
        {
            Id = Guid.Empty,
            ReportType = "Sales",
            Status = ReportJobStatus.Pending,
            CreatedAt = default,
            CompletedAt = null
        };

        var exception = Assert.ThrowsAsync<InvalidDataException>(() =>
            function.Run(ReportJobJsonSerializer.Serialize(invalidJob), CancellationToken.None));

        Assert.That(exception!.Message, Does.Contain("Id is required."));
        generator.Verify(
            item => item.GenerateAsync(It.IsAny<ReportJob>(), It.IsAny<CancellationToken>()),
            Times.Never);
    }

    [Test]
    public void Run_WhenCancelled_PropagatesCancellation()
    {
        using var cancellationSource = new CancellationTokenSource();
        cancellationSource.Cancel();
        var function = CreateFunction(Mock.Of<IReportCsvGenerator>());

        Assert.ThrowsAsync<OperationCanceledException>(() =>
            function.Run(ReportJobJsonSerializer.Serialize(CreateValidJob()), cancellationSource.Token));
    }

    private static ReportJobQueueTriggerFunction CreateFunction(IReportCsvGenerator generator) =>
        new(generator, NullLogger<ReportJobQueueTriggerFunction>.Instance);

    private static ReportJob CreateValidJob(string reportType = "Sales") => new()
    {
        Id = Guid.NewGuid(),
        ReportType = reportType,
        Status = ReportJobStatus.Pending,
        CreatedAt = DateTimeOffset.UtcNow,
        CompletedAt = null
    };
}
