using Microsoft.Extensions.Options;
using ReportFunctions.Configuration;
using NUnit.Framework;
using ReportFunctions.Models;
using ReportFunctions.Services;

namespace ReportFunctions.Tests;

[TestFixture]
[Category("Integration")]
[NonParallelizable]
public sealed class ReportStatusRepositoryIntegrationTests
{
    private string tableName = string.Empty;
    private AzureTableReportStatusRepository repository = null!;

    [SetUp]
    public async Task RequireAzuriteTableAsync()
    {
        if (!await AzuriteTestSupport.IsTableServiceAvailableAsync())
        {
            Assert.Ignore(
                "Azurite Table service is unavailable at 127.0.0.1:10002. Start it with " +
                "docker compose -f infrastructure/docker-compose.yml up -d before running Integration tests.");
        }

        tableName = $"status{Guid.NewGuid():N}";
        repository = new AzureTableReportStatusRepository(
            AzuriteTestSupport.CreateTableClient(tableName),
            Options.Create(new ReportStatusStorageOptions
            {
                ConnectionString = AzuriteTestSupport.ConnectionString,
                TableName = tableName
            }));
    }


    [Test]
    public async Task Repository_PersistsClaimsCompletionAndTerminalState()
    {
        var id = Guid.NewGuid();
        var createdAt = DateTimeOffset.UtcNow;
        await repository.CreatePendingAsync(new ReportStatusRecord
        {
            Id = id,
            ReportType = "Sales",
            OwnerId = "user-a",
            Status = ReportStatus.Pending,
            CreatedAt = createdAt,
            LastUpdatedAt = createdAt
        });

        var claimTime = DateTimeOffset.UtcNow;
        var first = await repository.TryClaimProcessingAsync(id, "lease-1", claimTime, TimeSpan.FromSeconds(20));
        var active = await repository.TryClaimProcessingAsync(id, "lease-2", claimTime.AddSeconds(1), TimeSpan.FromSeconds(20));
        var completedReference = new ReportStorageReference(
            "reports",
            $"reports/{id:N}.csv",
            new Uri($"http://127.0.0.1/reports/{id:N}.csv"),
            "text/csv; charset=utf-8",
            10);
        await repository.MarkCompletedAsync(id, "lease-1", completedReference, claimTime.AddSeconds(2));
        var final = await repository.GetAsync(id);
        var owned = await repository.GetOwnedAsync(id, "user-a");
        var otherOwner = await repository.GetOwnedAsync(id, "user-b");

        Assert.Multiple(() =>
        {
            Assert.That(first.Outcome, Is.EqualTo(ReportStatusClaimOutcome.Claimed));
            Assert.That(active.Outcome, Is.EqualTo(ReportStatusClaimOutcome.ActiveLease));
            Assert.That(final!.Status, Is.EqualTo(ReportStatus.Completed));
            Assert.That(final.OwnerId, Is.EqualTo("user-a"));
            Assert.That(owned, Is.Not.Null);
            Assert.That(otherOwner, Is.Null);
            Assert.That(final.BlobName, Is.EqualTo(completedReference.BlobName));
            Assert.That(final.ContentLength, Is.EqualTo(10));
            Assert.That(final.ProcessingLeaseId, Is.Null);
        });

        await repository.MarkFailedAsync(id, "LaterFailure");
        await repository.MarkSubmissionFailedAsync(id, "LaterSubmissionFailure");
        Assert.That((await repository.GetAsync(id))!.Status, Is.EqualTo(ReportStatus.Completed));

        foreach (var terminalStatus in new[] { ReportStatus.Failed, ReportStatus.SubmissionFailed })
        {
            var terminalId = Guid.NewGuid();
            await repository.CreatePendingAsync(new ReportStatusRecord
            {
                Id = terminalId,
                ReportType = "Sales",
                Status = terminalStatus,
                CreatedAt = createdAt,
                LastUpdatedAt = createdAt
            });
            await repository.MarkFailedAsync(terminalId, "LaterFailure");
            await repository.MarkSubmissionFailedAsync(terminalId, "LaterSubmissionFailure");
            Assert.That((await repository.GetAsync(terminalId))!.Status, Is.EqualTo(terminalStatus));
        }
    }

    [Test]
    public async Task Repository_OnlyOneCompetingWorkerObtainsLease()
    {
        var competingId = Guid.NewGuid();
        var competingCreatedAt = DateTimeOffset.UtcNow;
        await repository.CreatePendingAsync(new ReportStatusRecord
        {
            Id = competingId,
            ReportType = "Sales",
            OwnerId = "user-a",
            Status = ReportStatus.Pending,
            CreatedAt = competingCreatedAt,
            LastUpdatedAt = competingCreatedAt
        });
        var competingClaims = await Task.WhenAll(
            repository.TryClaimProcessingAsync(competingId, "competing-lease-1", DateTimeOffset.UtcNow, TimeSpan.FromSeconds(20)),
            repository.TryClaimProcessingAsync(competingId, "competing-lease-2", DateTimeOffset.UtcNow, TimeSpan.FromSeconds(20)));
        Assert.That(competingClaims.Count(item => item.Outcome is ReportStatusClaimOutcome.Claimed or ReportStatusClaimOutcome.LeaseReclaimed), Is.EqualTo(1));
        Assert.That(competingClaims.Count(item => item.Outcome is ReportStatusClaimOutcome.ActiveLease or ReportStatusClaimOutcome.ConcurrencyConflict), Is.EqualTo(1));
    }

    [Test]
    public async Task Repository_ReclaimsExpiredLeaseAndRejectsStaleCompletion()
    {
        var id = Guid.NewGuid();
        var now = DateTimeOffset.UtcNow;
        await repository.CreatePendingAsync(new ReportStatusRecord
        {
            Id = id,
            ReportType = "Sales",
            OwnerId = "user-a",
            Status = ReportStatus.Pending,
            CreatedAt = now,
            LastUpdatedAt = now
        });

        await repository.TryClaimProcessingAsync(id, "lease-1", now, TimeSpan.FromSeconds(1));
        var reclaimed = await repository.TryClaimProcessingAsync(id, "lease-2", now.AddSeconds(2), TimeSpan.FromSeconds(20));
        var reference = new ReportStorageReference("reports", "reports/file.csv", new Uri("http://127.0.0.1/file.csv"), "text/csv", 1);

        Assert.That(reclaimed.Outcome, Is.EqualTo(ReportStatusClaimOutcome.LeaseReclaimed));
        Assert.ThrowsAsync<ReportStatusConcurrencyException>(() => repository.MarkCompletedAsync(id, "lease-1", reference, now.AddSeconds(3)));
        await repository.MarkCompletedAsync(id, "lease-2", reference, now.AddSeconds(4));
    }

    [TearDown]
    public async Task CleanupAsync()
    {
        if (string.IsNullOrWhiteSpace(tableName))
        {
            return;
        }

        try
        {
            await AzuriteTestSupport.CreateTableClient(tableName).DeleteAsync();
        }
        catch (Exception exception)
        {
            TestContext.Error.WriteLine($"Failed to clean up Table '{tableName}': {exception}");
        }
    }
}
