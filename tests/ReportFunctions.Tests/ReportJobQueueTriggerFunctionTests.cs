using System.Text.Json;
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
    public void HostJson_UsesExpectedQueueRetryDelayAndMaximumDequeueCount()
    {
        var functionProjectDirectory = AzuriteTestSupport.FindFunctionProjectDirectory();
        var hostJsonPath = Path.Combine(functionProjectDirectory, "host.json");
        using var document = JsonDocument.Parse(File.ReadAllText(hostJsonPath));
        var queues = document.RootElement.GetProperty("extensions").GetProperty("queues");

        Assert.Multiple(() =>
        {
            Assert.That(queues.GetProperty("visibilityTimeout").GetString(), Is.EqualTo("00:01:00"));
            Assert.That(queues.GetProperty("maxDequeueCount").GetInt32(), Is.EqualTo(5));
        });
    }
    [Test]
    public void QueueRetryDelay_ExceedsProcessingLease()
    {
        Assert.Multiple(() =>
        {
            Assert.That(ReportJobQueueTriggerFunction.QueueRetryDelay, Is.EqualTo(TimeSpan.FromSeconds(60)));
            Assert.That(ReportJobQueueTriggerFunction.ProcessingLeaseDuration, Is.EqualTo(TimeSpan.FromSeconds(45)));
            Assert.That(ReportJobQueueTriggerFunction.QueueRetryDelay, Is.GreaterThan(ReportJobQueueTriggerFunction.ProcessingLeaseDuration));
        });
    }

    [Test]
    public void Run_WithActiveLease_ThrowsAndDoesNotGenerateOrStore()
    {
        var generator = new Mock<IReportCsvGenerator>();
        var storage = new Mock<IReportStorage>();
        var repository = new Mock<IReportStatusRepository>();
        repository
            .Setup(item => item.TryClaimProcessingAsync(
                It.IsAny<Guid>(),
                It.IsAny<string>(),
                It.IsAny<DateTimeOffset>(),
                It.IsAny<TimeSpan>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ReportStatusClaimResult(ReportStatusClaimOutcome.ActiveLease));
        var function = new ReportJobQueueTriggerFunction(
            generator.Object,
            storage.Object,
            repository.Object,
            NullLogger<ReportJobQueueTriggerFunction>.Instance);

        var exception = Assert.ThrowsAsync<InvalidOperationException>(() =>
            function.Run(ReportJobJsonSerializer.Serialize(CreateValidJob()), CancellationToken.None));

        Assert.That(exception!.Message, Does.Contain("currently being processed"));
        generator.Verify(item => item.GenerateAsync(It.IsAny<ReportJob>(), It.IsAny<CancellationToken>()), Times.Never);
        storage.Verify(item => item.StoreAsync(It.IsAny<ReportJob>(), It.IsAny<GeneratedReport>(), It.IsAny<CancellationToken>()), Times.Never);
    }


    [TestCase(ReportStatusClaimOutcome.AlreadyCompleted)]
    [TestCase(ReportStatusClaimOutcome.AlreadyFailed)]
    [TestCase(ReportStatusClaimOutcome.SubmissionFailed)]
    public void Run_WithTerminalClaimResult_DoesNotGenerateOrStore(ReportStatusClaimOutcome outcome)
    {
        var generator = new Mock<IReportCsvGenerator>();
        var storage = new Mock<IReportStorage>();
        var function = CreateFunction(generator.Object, storage.Object, outcome);

        Assert.DoesNotThrowAsync(() => function.Run(ReportJobJsonSerializer.Serialize(CreateValidJob()), CancellationToken.None));

        generator.Verify(item => item.GenerateAsync(It.IsAny<ReportJob>(), It.IsAny<CancellationToken>()), Times.Never);
        storage.Verify(item => item.StoreAsync(It.IsAny<ReportJob>(), It.IsAny<GeneratedReport>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [TestCase(ReportStatusClaimOutcome.Missing)]
    public void Run_WithNonProcessingClaimFailure_DoesNotGenerateOrStore(ReportStatusClaimOutcome outcome)
    {
        var generator = new Mock<IReportCsvGenerator>();
        var storage = new Mock<IReportStorage>();
        var function = CreateFunction(generator.Object, storage.Object, outcome);

        Assert.ThrowsAsync<InvalidDataException>(() => function.Run(ReportJobJsonSerializer.Serialize(CreateValidJob()), CancellationToken.None));

        generator.Verify(item => item.GenerateAsync(It.IsAny<ReportJob>(), It.IsAny<CancellationToken>()), Times.Never);
        storage.Verify(item => item.StoreAsync(It.IsAny<ReportJob>(), It.IsAny<GeneratedReport>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Test]
    public async Task Run_WithConcurrencyConflict_ThrowsRetryableExceptionAndDoesNotGenerateOrStore()
    {
        var generator = new Mock<IReportCsvGenerator>();
        var storage = new Mock<IReportStorage>();
        var function = CreateFunction(generator.Object, storage.Object, ReportStatusClaimOutcome.ConcurrencyConflict);

        var exception = Assert.ThrowsAsync<InvalidOperationException>(() =>
            function.Run(ReportJobJsonSerializer.Serialize(CreateValidJob()), CancellationToken.None));

        Assert.That(exception!.Message, Does.Contain("claim conflicted"));
        generator.Verify(item => item.GenerateAsync(It.IsAny<ReportJob>(), It.IsAny<CancellationToken>()), Times.Never);
        storage.Verify(item => item.StoreAsync(It.IsAny<ReportJob>(), It.IsAny<GeneratedReport>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Test]
    public async Task Run_WithLeaseReclaimed_ContinuesProcessing()
    {
        var generator = new Mock<IReportCsvGenerator>();
        generator.Setup(item => item.GenerateAsync(It.IsAny<ReportJob>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new GeneratedReport("report.csv", ReportCsvGenerator.CsvContentType, [1]));
        var storage = CreateSuccessfulStorage();
        var function = CreateFunction(generator.Object, storage.Object, ReportStatusClaimOutcome.LeaseReclaimed);

        await function.Run(ReportJobJsonSerializer.Serialize(CreateValidJob()), CancellationToken.None);

        generator.Verify(item => item.GenerateAsync(It.IsAny<ReportJob>(), It.IsAny<CancellationToken>()), Times.Once);
        storage.Verify(item => item.StoreAsync(It.IsAny<ReportJob>(), It.IsAny<GeneratedReport>(), It.IsAny<CancellationToken>()), Times.Once);
    }
    [Test]
    public async Task Run_WithValidSerializedReportJob_GeneratesAndStoresReport()
    {
        var reportJob = CreateValidJob();
        var generatedReport = new GeneratedReport("report.csv", ReportCsvGenerator.CsvContentType, [1, 2, 3]);
        var generator = new Mock<IReportCsvGenerator>();
        generator
            .Setup(item => item.GenerateAsync(It.IsAny<ReportJob>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(generatedReport);
        var storage = new Mock<IReportStorage>();
        storage
            .Setup(item => item.StoreAsync(It.IsAny<ReportJob>(), It.IsAny<GeneratedReport>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ReportStorageReference("reports", "reports/report.csv", new Uri("http://localhost/report.csv"), generatedReport.ContentType, generatedReport.Content.Length));
        var function = CreateFunction(generator.Object, storage.Object);

        await function.Run(ReportJobJsonSerializer.Serialize(reportJob), CancellationToken.None);

        generator.Verify(item => item.GenerateAsync(
            It.Is<ReportJob>(job => job.Id == reportJob.Id && job.ReportType == "Sales"),
            It.IsAny<CancellationToken>()), Times.Once);
        storage.Verify(item => item.StoreAsync(
            It.Is<ReportJob>(job => job.Id == reportJob.Id && job.ReportType == "Sales"),
            It.Is<GeneratedReport>(report => report == generatedReport),
            It.IsAny<CancellationToken>()), Times.Once);
    }

    [Test]
    public async Task Run_TrimsReportTypeBeforeGeneratingAndStoring()
    {
        var generator = new Mock<IReportCsvGenerator>();
        generator
            .Setup(item => item.GenerateAsync(It.IsAny<ReportJob>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new GeneratedReport("report.csv", ReportCsvGenerator.CsvContentType, [1]));
        var storage = CreateSuccessfulStorage();
        var function = CreateFunction(generator.Object, storage.Object);
        var job = CreateValidJob("  Sales  ");

        await function.Run(ReportJobJsonSerializer.Serialize(job), CancellationToken.None);

        generator.Verify(item => item.GenerateAsync(
            It.Is<ReportJob>(candidate => candidate.ReportType == "Sales"),
            It.IsAny<CancellationToken>()), Times.Once);
        storage.Verify(item => item.StoreAsync(
            It.Is<ReportJob>(candidate => candidate.ReportType == "Sales"),
            It.IsAny<GeneratedReport>(),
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
        var storage = new Mock<IReportStorage>();
        var function = CreateFunction(generator.Object, storage.Object);

        var actualException = Assert.ThrowsAsync<UnsupportedReportTypeException>(() =>
            function.Run(ReportJobJsonSerializer.Serialize(CreateValidJob()), CancellationToken.None));

        Assert.That(actualException, Is.SameAs(expectedException));
        storage.Verify(item => item.StoreAsync(It.IsAny<ReportJob>(), It.IsAny<GeneratedReport>(), It.IsAny<CancellationToken>()), Times.Never);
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
            .ReturnsAsync(new GeneratedReport("report.csv", ReportCsvGenerator.CsvContentType, [1]));
        var storage = new Mock<IReportStorage>();
        storage
            .Setup(item => item.StoreAsync(It.IsAny<ReportJob>(), It.IsAny<GeneratedReport>(), It.IsAny<CancellationToken>()))
            .Callback<ReportJob, GeneratedReport, CancellationToken>((_, _, token) => Assert.That(token, Is.EqualTo(suppliedToken)))
            .ThrowsAsync(new OperationCanceledException(suppliedToken));
        var function = CreateFunction(generator.Object, storage.Object);

        var exception = Assert.ThrowsAsync<OperationCanceledException>(() =>
            function.Run(ReportJobJsonSerializer.Serialize(CreateValidJob()), suppliedToken));

        Assert.Multiple(() =>
        {
            Assert.That(generatorInvoked, Is.True);
            Assert.That(exception!.CancellationToken, Is.EqualTo(suppliedToken));
        });
    }

    [Test]
    public void Run_PropagatesGeneratorFailureAndDoesNotStore()
    {
        var generator = new Mock<IReportCsvGenerator>();
        generator
            .Setup(item => item.GenerateAsync(It.IsAny<ReportJob>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException("generation failed"));
        var storage = new Mock<IReportStorage>();
        var function = CreateFunction(generator.Object, storage.Object);

        var exception = Assert.ThrowsAsync<InvalidOperationException>(() =>
            function.Run(ReportJobJsonSerializer.Serialize(CreateValidJob()), CancellationToken.None));

        Assert.That(exception!.Message, Is.EqualTo("generation failed"));
        storage.Verify(item => item.StoreAsync(It.IsAny<ReportJob>(), It.IsAny<GeneratedReport>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Test]
    public void Run_PropagatesStorageFailure()
    {
        var generator = new Mock<IReportCsvGenerator>();
        generator
            .Setup(item => item.GenerateAsync(It.IsAny<ReportJob>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new GeneratedReport("report.csv", ReportCsvGenerator.CsvContentType, [1]));
        var expectedException = new InvalidOperationException("storage failed");
        var storage = new Mock<IReportStorage>();
        storage
            .Setup(item => item.StoreAsync(It.IsAny<ReportJob>(), It.IsAny<GeneratedReport>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(expectedException);
        var function = CreateFunction(generator.Object, storage.Object);

        var exception = Assert.ThrowsAsync<InvalidOperationException>(() =>
            function.Run(ReportJobJsonSerializer.Serialize(CreateValidJob()), CancellationToken.None));

        Assert.That(exception, Is.SameAs(expectedException));
    }

    [Test]
    public void Run_WithInvalidJson_ThrowsInvalidDataExceptionAndDoesNotGenerateOrStore()
    {
        var generator = new Mock<IReportCsvGenerator>();
        var storage = new Mock<IReportStorage>();
        var function = CreateFunction(generator.Object, storage.Object);

        var exception = Assert.ThrowsAsync<InvalidDataException>(() => function.Run("not-json", CancellationToken.None));

        Assert.That(exception!.InnerException, Is.TypeOf<System.Text.Json.JsonException>());
        generator.Verify(item => item.GenerateAsync(It.IsAny<ReportJob>(), It.IsAny<CancellationToken>()), Times.Never);
        storage.Verify(item => item.StoreAsync(It.IsAny<ReportJob>(), It.IsAny<GeneratedReport>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Test]
    public void Run_WithInvalidReportJob_ThrowsInvalidDataExceptionAndDoesNotGenerateOrStore()
    {
        var generator = new Mock<IReportCsvGenerator>();
        var storage = new Mock<IReportStorage>();
        var function = CreateFunction(generator.Object, storage.Object);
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
        generator.Verify(item => item.GenerateAsync(It.IsAny<ReportJob>(), It.IsAny<CancellationToken>()), Times.Never);
        storage.Verify(item => item.StoreAsync(It.IsAny<ReportJob>(), It.IsAny<GeneratedReport>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Test]
    public void Run_WhenCancelled_PropagatesCancellation()
    {
        using var cancellationSource = new CancellationTokenSource();
        cancellationSource.Cancel();
        var function = CreateFunction(Mock.Of<IReportCsvGenerator>(), Mock.Of<IReportStorage>());

        Assert.ThrowsAsync<OperationCanceledException>(() =>
            function.Run(ReportJobJsonSerializer.Serialize(CreateValidJob()), cancellationSource.Token));
    }

    private static ReportJobQueueTriggerFunction CreateFunction(IReportCsvGenerator generator, IReportStorage storage, ReportStatusClaimOutcome claimOutcome = ReportStatusClaimOutcome.Claimed)
    {
        var statusRepository = new Mock<IReportStatusRepository>();
        statusRepository
            .Setup(item => item.TryClaimProcessingAsync(
                It.IsAny<Guid>(),
                It.IsAny<string>(),
                It.IsAny<DateTimeOffset>(),
                It.IsAny<TimeSpan>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ReportStatusClaimResult(claimOutcome));
        statusRepository
            .Setup(item => item.MarkCompletedAsync(
                It.IsAny<Guid>(),
                It.IsAny<string>(),
                It.IsAny<ReportStorageReference>(),
                It.IsAny<DateTimeOffset>(),
                It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);

        return new ReportJobQueueTriggerFunction(
            generator,
            storage,
            statusRepository.Object,
            NullLogger<ReportJobQueueTriggerFunction>.Instance);
    }
    private static Mock<IReportStorage> CreateSuccessfulStorage()
    {
        var storage = new Mock<IReportStorage>();
        storage
            .Setup(item => item.StoreAsync(It.IsAny<ReportJob>(), It.IsAny<GeneratedReport>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ReportStorageReference(
                "reports",
                "reports/report.csv",
                new Uri("http://localhost/report.csv"),
                ReportCsvGenerator.CsvContentType,
                1));
        return storage;
    }

    private static ReportJob CreateValidJob(string reportType = "Sales") => new()
    {
        Id = Guid.NewGuid(),
        ReportType = reportType,
        Status = ReportJobStatus.Pending,
        CreatedAt = DateTimeOffset.UtcNow,
        CompletedAt = null
    };
}
