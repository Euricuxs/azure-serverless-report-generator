using System.Reflection;
using Microsoft.Azure.Functions.Worker;
using Microsoft.Extensions.Logging.Abstractions;
using NUnit.Framework;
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
        var functionAttribute = method?.GetCustomAttribute<FunctionAttribute>();
        var triggerAttribute = method?.GetParameters()[0].GetCustomAttribute<QueueTriggerAttribute>();

        Assert.That(functionAttribute, Is.Not.Null);
        Assert.That(functionAttribute!.Name, Is.EqualTo("ProcessReportJob"));
        Assert.That(triggerAttribute, Is.Not.Null);
        Assert.That(triggerAttribute!.QueueName, Is.EqualTo(AzureQueueReportJobQueue.QueueName));
        Assert.That(triggerAttribute.Connection, Is.EqualTo("AzureWebJobsStorage"));
    }

    [Test]
    public async Task Run_WithValidSerializedReportJob_CompletesSuccessfully()
    {
        var reportJob = CreateValidJob();
        var function = CreateFunction();

        Assert.DoesNotThrowAsync(async () =>
            await function.Run(ReportJobJsonSerializer.Serialize(reportJob), CancellationToken.None));
    }

    [Test]
    public void Run_WithInvalidJson_ThrowsInvalidDataException()
    {
        var function = CreateFunction();

        var exception = Assert.ThrowsAsync<InvalidDataException>(() =>
            function.Run("not-json", CancellationToken.None));

        Assert.That(exception!.InnerException, Is.TypeOf<System.Text.Json.JsonException>());
    }

    [Test]
    public void Run_WithInvalidReportJob_ThrowsInvalidDataException()
    {
        var function = CreateFunction();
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
    }

    [Test]
    public void Run_WhenCancelled_PropagatesCancellation()
    {
        using var cancellationSource = new CancellationTokenSource();
        cancellationSource.Cancel();
        var function = CreateFunction();

        Assert.ThrowsAsync<OperationCanceledException>(() =>
            function.Run(ReportJobJsonSerializer.Serialize(CreateValidJob()), cancellationSource.Token));
    }

    private static ReportJobQueueTriggerFunction CreateFunction() =>
        new(NullLogger<ReportJobQueueTriggerFunction>.Instance);

    private static ReportJob CreateValidJob() => new()
    {
        Id = Guid.NewGuid(),
        ReportType = "Sales",
        Status = ReportJobStatus.Pending,
        CreatedAt = DateTimeOffset.UtcNow,
        CompletedAt = null
    };
}


