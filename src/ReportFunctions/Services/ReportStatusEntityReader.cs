using Azure.Data.Tables;
using ReportFunctions.Models;

namespace ReportFunctions.Services;

internal static class ReportStatusEntityReader
{
    public static ReportStatusRecord FromEntity(TableEntity entity)
    {
        ArgumentNullException.ThrowIfNull(entity);

        var statusText = entity.GetString("Status")
            ?? throw new InvalidDataException("Report status entity has no Status.");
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
}
