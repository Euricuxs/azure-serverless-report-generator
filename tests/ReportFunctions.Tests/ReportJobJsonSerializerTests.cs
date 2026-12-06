using ReportFunctions.Models;
using ReportFunctions.Services;
using NUnit.Framework;

namespace ReportFunctions.Tests;

[TestFixture]
public sealed class ReportJobJsonSerializerTests
{
    [Test]
    public void SerializeThenDeserialize_PreservesReportJobContract()
    {
        var reportJob = new ReportJob
        {
            Id = Guid.NewGuid(),
            ReportType = "Sales",
            Status = ReportJobStatus.Pending,
            CreatedAt = DateTimeOffset.UtcNow,
            CompletedAt = null
        };

        var message = ReportJobJsonSerializer.Serialize(reportJob);
        var deserialized = ReportJobJsonSerializer.Deserialize(message);

        Assert.That(deserialized.Id, Is.EqualTo(reportJob.Id));
        Assert.That(deserialized.ReportType, Is.EqualTo(reportJob.ReportType));
        Assert.That(deserialized.Status, Is.EqualTo(reportJob.Status));
        Assert.That(deserialized.CreatedAt, Is.EqualTo(reportJob.CreatedAt));
        Assert.That(deserialized.CompletedAt, Is.EqualTo(reportJob.CompletedAt));
    }

    [Test]
    public void Deserialize_WithStringEnum_UsesExistingQueueContract()
    {
        var id = Guid.NewGuid();
        var message = $"{{\"id\":\"{id}\",\"reportType\":\"Sales\",\"status\":\"Pending\",\"createdAt\":\"2026-12-06T00:00:00+00:00\",\"completedAt\":null}}";

        var reportJob = ReportJobJsonSerializer.Deserialize(message);

        Assert.That(reportJob.Id, Is.EqualTo(id));
        Assert.That(reportJob.Status, Is.EqualTo(ReportJobStatus.Pending));
    }

    [Test]
    public void Deserialize_WithInvalidJson_ThrowsJsonException()
    {
        Assert.Throws<System.Text.Json.JsonException>(() => ReportJobJsonSerializer.Deserialize("not-json"));
    }
}
