using Azure;
using Azure.Data.Tables;
using Microsoft.Extensions.Options;
using ReportFunctions.Configuration;
using ReportFunctions.Models;

namespace ReportFunctions.Services;

public sealed class AzureTableReportStatusRepository : IReportStatusRepository
{
    public const string PartitionKeyValue = "ReportJob";
    public const string DefaultFailureMessage = "The report could not be processed.";
    private const int MaxFailureMessageLength = 200;

    private readonly TableClient tableClient;
    private const int MaxPoisonTransitionAttempts = 3;

    public AzureTableReportStatusRepository(
        TableClient tableClient,
        IOptions<ReportStatusStorageOptions> options)
    {
        ArgumentNullException.ThrowIfNull(tableClient);
        ArgumentNullException.ThrowIfNull(options);
        var errors = ReportStatusStorageOptions.Validate(options.Value);
        if (errors.Count > 0)
        {
            throw new InvalidOperationException(string.Join(" ", errors));
        }
        this.tableClient = tableClient;
    }

    public async Task CreatePendingAsync(ReportStatusRecord record, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(record);
        cancellationToken.ThrowIfCancellationRequested();
        await tableClient.CreateIfNotExistsAsync(cancellationToken);
        await tableClient.AddEntityAsync(ToEntity(record), cancellationToken);
    }

    public async Task<ReportStatusRecord?> GetAsync(Guid reportId, CancellationToken cancellationToken = default)
    {
        if (reportId == Guid.Empty)
        {
            return null;
        }

        cancellationToken.ThrowIfCancellationRequested();
        await tableClient.CreateIfNotExistsAsync(cancellationToken);

        try
        {
            var response = await tableClient.GetEntityAsync<TableEntity>(
                PartitionKeyValue,
                ToRowKey(reportId),
                cancellationToken: cancellationToken);
            return FromEntity(response.Value);
        }
        catch (RequestFailedException exception) when (exception.Status == 404)
        {
            return null;
        }
    }

    public async Task<ReportStatusRecord?> GetOwnedAsync(
        Guid reportId,
        string ownerId,
        CancellationToken cancellationToken = default)
    {
        if (reportId == Guid.Empty || string.IsNullOrWhiteSpace(ownerId))
        {
            return null;
        }

        var record = await GetAsync(reportId, cancellationToken);
        return record is not null &&
               !string.IsNullOrWhiteSpace(record.OwnerId) &&
               string.Equals(record.OwnerId, ownerId, StringComparison.Ordinal)
            ? record
            : null;
    }
    public async Task<ReportStatusClaimResult> TryClaimProcessingAsync(
        Guid reportId,
        string leaseId,
        DateTimeOffset now,
        TimeSpan leaseDuration,
        CancellationToken cancellationToken = default)
    {
        if (reportId == Guid.Empty)
        {
            return new ReportStatusClaimResult(ReportStatusClaimOutcome.Missing);
        }

        if (string.IsNullOrWhiteSpace(leaseId))
        {
            throw new ArgumentException("A processing lease ID is required.", nameof(leaseId));
        }

        if (leaseDuration <= TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(leaseDuration));
        }

        var record = await GetAsync(reportId, cancellationToken);

        if (record is null)
        {
            return new ReportStatusClaimResult(ReportStatusClaimOutcome.Missing);
        }

        if (record.Status == ReportStatus.Completed)
        {
            return new ReportStatusClaimResult(ReportStatusClaimOutcome.AlreadyCompleted, record);
        }

        if (record.Status == ReportStatus.Failed)
        {
            return new ReportStatusClaimResult(ReportStatusClaimOutcome.AlreadyFailed, record);
        }

        if (record.Status == ReportStatus.SubmissionFailed)
        {
            return new ReportStatusClaimResult(ReportStatusClaimOutcome.SubmissionFailed, record);
        }

        var reclaiming = record.Status == ReportStatus.Processing;
        if (reclaiming && record.ProcessingLeaseExpiresAt > now)
        {
            return new ReportStatusClaimResult(ReportStatusClaimOutcome.ActiveLease, record);
        }

        record.Status = ReportStatus.Processing;
        record.ProcessingLeaseId = leaseId;
        record.ProcessingLeaseExpiresAt = now.Add(leaseDuration);
        record.StartedAt ??= now;
        record.LastUpdatedAt = now;
        record.AttemptCount++;

        try
        {
            var updatedEntity = ToEntity(record);
            await tableClient.UpdateEntityAsync(
                updatedEntity,
                new ETag(record.ETag),
                TableUpdateMode.Replace,
                cancellationToken);
            record.ETag = updatedEntity.ETag.ToString();
        }
        catch (RequestFailedException exception) when (exception.Status == 412)
        {
            return new ReportStatusClaimResult(ReportStatusClaimOutcome.ConcurrencyConflict);
        }

        return new ReportStatusClaimResult(
            reclaiming ? ReportStatusClaimOutcome.LeaseReclaimed : ReportStatusClaimOutcome.Claimed,
            record);
    }

    public async Task MarkSubmissionFailedAsync(
        Guid reportId,
        string failureCode,
        CancellationToken cancellationToken = default)
    {
        var record = await GetRequiredAsync(reportId, cancellationToken);

        if (record.Status is ReportStatus.Completed or ReportStatus.Failed or ReportStatus.SubmissionFailed)
        {
            return;
        }

        record.Status = ReportStatus.SubmissionFailed;
        record.FailureCode = Truncate(failureCode, 100);
        record.FailureMessage = null;
        record.ProcessingLeaseId = null;
        record.ProcessingLeaseExpiresAt = null;
        record.LastUpdatedAt = DateTimeOffset.UtcNow;
        await ReplaceAsync(record, cancellationToken);
    }

    public async Task MarkCompletedAsync(
        Guid reportId,
        string leaseId,
        ReportStorageReference storageReference,
        DateTimeOffset completedAt,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(storageReference);
        var record = await GetRequiredAsync(reportId, cancellationToken);

        if (record.Status == ReportStatus.Completed)
        {
            return;
        }

        if (record.Status != ReportStatus.Processing ||
            !string.Equals(record.ProcessingLeaseId, leaseId, StringComparison.Ordinal) ||
            record.ProcessingLeaseExpiresAt <= completedAt)
        {
            throw new ReportStatusConcurrencyException("The processing lease is no longer valid.");
        }

        record.Status = ReportStatus.Completed;
        record.CompletedAt = completedAt;
        record.LastUpdatedAt = completedAt;
        record.ProcessingLeaseId = null;
        record.ProcessingLeaseExpiresAt = null;
        record.FileName = ReportBlobFileName(reportId);
        record.ContainerName = storageReference.ContainerName;
        record.BlobName = storageReference.BlobName;
        record.ContentType = storageReference.ContentType;
        record.ContentLength = storageReference.ContentLength;
        record.BlobUri = storageReference.BlobUri.AbsoluteUri;
        await ReplaceAsync(record, cancellationToken);
    }

    public async Task<ReportPoisonTransitionResult> TryMarkPoisonFailedAsync(
        Guid reportId,
        string failureCode,
        string? failureMessage,
        DateTimeOffset now,
        CancellationToken cancellationToken = default)
    {
        if (reportId == Guid.Empty)
        {
            return new ReportPoisonTransitionResult(ReportPoisonTransitionOutcome.Missing);
        }

        for (var attempt = 0; attempt < MaxPoisonTransitionAttempts; attempt++)
        {
            var record = await GetAsync(reportId, cancellationToken);

            if (record is null)
            {
                return new ReportPoisonTransitionResult(ReportPoisonTransitionOutcome.Missing);
            }

            switch (record.Status)
            {
                case ReportStatus.Completed:
                    return new ReportPoisonTransitionResult(ReportPoisonTransitionOutcome.AlreadyCompleted);
                case ReportStatus.Failed:
                    return new ReportPoisonTransitionResult(ReportPoisonTransitionOutcome.AlreadyFailed);
                case ReportStatus.SubmissionFailed:
                    return new ReportPoisonTransitionResult(ReportPoisonTransitionOutcome.SubmissionFailed);
                case ReportStatus.Processing when record.ProcessingLeaseExpiresAt > now:
                    return new ReportPoisonTransitionResult(ReportPoisonTransitionOutcome.ActiveLease);
            }

            record.Status = ReportStatus.Failed;
            record.FailureCode = Truncate(failureCode, 100);
            record.FailureMessage = Truncate(string.IsNullOrWhiteSpace(failureMessage) ? DefaultFailureMessage : failureMessage, MaxFailureMessageLength);
            record.ProcessingLeaseId = null;
            record.ProcessingLeaseExpiresAt = null;
            record.LastUpdatedAt = now;

            try
            {
                await ReplaceAsync(record, cancellationToken);
                return new ReportPoisonTransitionResult(ReportPoisonTransitionOutcome.MarkedFailed);
            }
            catch (ReportStatusConcurrencyException)
            {
                if (attempt < MaxPoisonTransitionAttempts - 1)
                {
                    // Re-read before making another decision. A newer worker may have
                    // claimed the report or reached a terminal state.
                    continue;
                }
            }
        }

        return new ReportPoisonTransitionResult(ReportPoisonTransitionOutcome.ConcurrencyConflict);
    }
    public async Task MarkFailedAsync(
        Guid reportId,
        string failureCode,
        string? failureMessage = null,
        CancellationToken cancellationToken = default)
    {
        var record = await GetRequiredAsync(reportId, cancellationToken);

        if (record.Status is ReportStatus.Completed or ReportStatus.Failed or ReportStatus.SubmissionFailed)
        {
            return;
        }

        record.Status = ReportStatus.Failed;
        record.FailureCode = Truncate(failureCode, 100);
        record.FailureMessage = Truncate(string.IsNullOrWhiteSpace(failureMessage) ? DefaultFailureMessage : failureMessage, MaxFailureMessageLength);
        record.ProcessingLeaseId = null;
        record.ProcessingLeaseExpiresAt = null;
        record.LastUpdatedAt = DateTimeOffset.UtcNow;
        await ReplaceAsync(record, cancellationToken);
    }

    private async Task<ReportStatusRecord> GetRequiredAsync(Guid reportId, CancellationToken cancellationToken)
    {
        var record = await GetAsync(reportId, cancellationToken);
        return record ?? throw new ReportStatusNotFoundException(reportId);
    }

    private async Task ReplaceAsync(ReportStatusRecord record, CancellationToken cancellationToken)
    {
        try
        {
            var updatedEntity = ToEntity(record);
            await tableClient.UpdateEntityAsync(
                updatedEntity,
                new ETag(record.ETag),
                TableUpdateMode.Replace,
                cancellationToken);
            record.ETag = updatedEntity.ETag.ToString();
        }
        catch (RequestFailedException exception) when (exception.Status == 412)
        {
            throw new ReportStatusConcurrencyException("The report status was modified by another worker.", exception);
        }
    }

    private static TableEntity ToEntity(ReportStatusRecord record)
    {
        var entity = new TableEntity(PartitionKeyValue, ToRowKey(record.Id))
        {
            ETag = string.IsNullOrEmpty(record.ETag) ? ETag.All : new ETag(record.ETag),
            ["ReportType"] = record.ReportType,
            ["Status"] = record.Status.ToString(),
            ["CreatedAt"] = record.CreatedAt,
            ["LastUpdatedAt"] = record.LastUpdatedAt,
            ["AttemptCount"] = record.AttemptCount
        };

        AddIfPresent(entity, "OwnerId", record.OwnerId);
        AddIfPresent(entity, "StartedAt", record.StartedAt);
        AddIfPresent(entity, "CompletedAt", record.CompletedAt);
        AddIfPresent(entity, "ProcessingLeaseId", record.ProcessingLeaseId);
        AddIfPresent(entity, "ProcessingLeaseExpiresAt", record.ProcessingLeaseExpiresAt);
        AddIfPresent(entity, "FailureCode", record.FailureCode);
        AddIfPresent(entity, "FailureMessage", record.FailureMessage);
        AddIfPresent(entity, "FileName", record.FileName);
        AddIfPresent(entity, "ContainerName", record.ContainerName);
        AddIfPresent(entity, "BlobName", record.BlobName);
        AddIfPresent(entity, "ContentType", record.ContentType);
        AddIfPresent(entity, "ContentLength", record.ContentLength);
        AddIfPresent(entity, "BlobUri", record.BlobUri);

        return entity;
    }

    private static void AddIfPresent(TableEntity entity, string propertyName, object? value)
    {
        if (value is not null)
        {
            entity[propertyName] = value;
        }
    }

    private static ReportStatusRecord FromEntity(TableEntity entity)
    {
        var statusText = entity.GetString("Status") ?? throw new InvalidDataException("Report status entity has no Status.");
        if (!Enum.TryParse<ReportStatus>(statusText, ignoreCase: false, out var status))
        {
            throw new InvalidDataException("Report status entity contains an unknown Status.");
        }

        return new ReportStatusRecord
        {
            Id = Guid.Parse(entity.RowKey),
            ETag = entity.ETag.ToString(),
            ReportType = entity.GetString("ReportType") ?? string.Empty,
            OwnerId = entity.GetString("OwnerId"),
            Status = status,
            CreatedAt = entity.GetDateTimeOffset("CreatedAt") ?? default,
            StartedAt = entity.GetDateTimeOffset("StartedAt"),
            CompletedAt = entity.GetDateTimeOffset("CompletedAt"),
            LastUpdatedAt = entity.GetDateTimeOffset("LastUpdatedAt") ?? default,
            ProcessingLeaseId = entity.GetString("ProcessingLeaseId"),
            ProcessingLeaseExpiresAt = entity.GetDateTimeOffset("ProcessingLeaseExpiresAt"),
            AttemptCount = entity.GetInt32("AttemptCount") ?? 0,
            FailureCode = entity.GetString("FailureCode"),
            FailureMessage = entity.GetString("FailureMessage"),
            FileName = entity.GetString("FileName"),
            ContainerName = entity.GetString("ContainerName"),
            BlobName = entity.GetString("BlobName"),
            ContentType = entity.GetString("ContentType"),
            ContentLength = entity.GetInt64("ContentLength"),
            BlobUri = entity.GetString("BlobUri")
        };
    }

    private static string ToRowKey(Guid reportId) => reportId.ToString("N");

    private static string ReportBlobFileName(Guid reportId) => $"report-{reportId:N}.csv";

    private static string? Truncate(string? value, int maxLength) =>
        value is null ? null : value.Length <= maxLength ? value : value[..maxLength];
}
