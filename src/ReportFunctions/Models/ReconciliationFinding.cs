namespace ReportFunctions.Models;

public sealed record ReconciliationFinding
{
    public required ReconciliationFindingKind Kind { get; init; }

    public required ReconciliationFindingSeverity Severity { get; init; }

    public required string Description { get; init; }

    public Guid? ReportJobId { get; init; }

    public ReportStatus? ReportStatus { get; init; }

    public string? BlobName { get; init; }

    public string? ExpectedBlobName { get; init; }

    public string? ContentType { get; init; }

    public string? ExpectedContentType { get; init; }

    public long? ContentLength { get; init; }

    public long? ExpectedContentLength { get; init; }

    public long? AgeSeconds { get; init; }
}
