using NUnit.Framework;
using ReportFunctions.Models;
using ReportFunctions.Services;

namespace ReportFunctions.Tests;

[TestFixture]
public sealed class ReportJobValidatorTests
{
    [Test]
    public void Validate_WithValidPendingJob_ReturnsNoErrors()
    {
        var errors = ReportJobValidator.Validate(CreateValidJob());

        Assert.That(errors, Is.Empty);
    }

    [Test]
    public void Normalize_TrimsLeadingAndTrailingReportTypeWhitespace()
    {
        var reportJob = CreateValidJob("  Sales  ");

        var normalized = ReportJobValidator.Normalize(reportJob);

        Assert.That(normalized.ReportType, Is.EqualTo("Sales"));
    }

    [Test]
    public void Normalize_WithWhitespaceOnlyReportTypeProducesEmptyValue()
    {
        var reportJob = CreateValidJob("   ");

        var normalized = ReportJobValidator.Normalize(reportJob);
        var errors = ReportJobValidator.Validate(normalized);

        Assert.That(normalized.ReportType, Is.Empty);
        Assert.That(errors, Does.Contain("ReportType is required."));
    }

    [Test]
    public void Validate_WithReportTypeLongerThan100CharactersAfterNormalization_ReturnsLengthError()
    {
        var reportJob = CreateValidJob($"   {new string('x', 101)}   ");

        var normalized = ReportJobValidator.Normalize(reportJob);
        var errors = ReportJobValidator.Validate(normalized);

        Assert.That(errors, Does.Contain("ReportType must be 100 characters or fewer."));
    }

    [Test]
    public void Validate_WithInvalidFields_ReturnsAllRelevantErrors()
    {
        var reportJob = new ReportJob
        {
            Id = Guid.Empty,
            ReportType = new string('x', 101),
            Status = (ReportJobStatus)999,
            CreatedAt = default,
            CompletedAt = DateTimeOffset.UtcNow
        };

        var errors = ReportJobValidator.Validate(reportJob);

        Assert.That(errors, Has.Count.EqualTo(4));
        Assert.That(errors, Does.Contain("Id is required."));
        Assert.That(errors, Does.Contain("ReportType must be 100 characters or fewer."));
        Assert.That(errors, Does.Contain("Status must be Pending."));
        Assert.That(errors, Does.Contain("CreatedAt is required."));
    }

    [Test]
    public void Validate_WithPendingJobAndCompletedAt_ReturnsCompletedAtError()
    {
        var reportJob = CreateValidJob(completedAt: DateTimeOffset.UtcNow);

        var errors = ReportJobValidator.Validate(reportJob);

        Assert.That(errors, Does.Contain("CompletedAt must be null for a pending report job."));
    }

    [TestCase(null)]
    [TestCase("")]
    [TestCase("   ")]
    public void Validate_WithMissingReportType_ReturnsRequiredError(string? reportType)
    {
        var validJob = CreateValidJob();
        var reportJob = new ReportJob
        {
            Id = validJob.Id,
            ReportType = reportType!,
            Status = validJob.Status,
            CreatedAt = validJob.CreatedAt,
            CompletedAt = validJob.CompletedAt
        };

        var errors = ReportJobValidator.Validate(reportJob);

        Assert.That(errors, Does.Contain("ReportType is required."));
    }

    private static ReportJob CreateValidJob(
        string reportType = "Sales",
        DateTimeOffset? completedAt = null) => new()
    {
        Id = Guid.NewGuid(),
        ReportType = reportType,
        Status = ReportJobStatus.Pending,
        CreatedAt = DateTimeOffset.UtcNow,
        CompletedAt = completedAt
    };
}
