namespace ReportFunctions.Models;

public sealed class ReportStatusRecord
{
    public Guid Id { get; init; }

    public string ETag { get; set; } = string.Empty;

    public string ReportType { get; init; } = string.Empty;

    public string? OwnerId { get; init; }

    public ReportStatus Status { get; set; }

    public DateTimeOffset CreatedAt { get; init; }

    public DateTimeOffset? StartedAt { get; set; }

    public DateTimeOffset? CompletedAt { get; set; }

    public DateTimeOffset LastUpdatedAt { get; set; }

    public string? ProcessingLeaseId { get; set; }

    public DateTimeOffset? ProcessingLeaseExpiresAt { get; set; }

    public int AttemptCount { get; set; }

    public string? FailureCode { get; set; }

    public string? FailureMessage { get; set; }

    public string? FileName { get; set; }

    public string? ContainerName { get; set; }

    public string? BlobName { get; set; }

    public string? ContentType { get; set; }

    public long? ContentLength { get; set; }

    public string? BlobUri { get; set; }
}
