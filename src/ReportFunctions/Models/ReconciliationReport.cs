namespace ReportFunctions.Models;

public sealed record ReconciliationReport(
    DateTimeOffset StartedAt,
    DateTimeOffset CompletedAt,
    bool TableScanComplete,
    bool BlobScanComplete,
    IReadOnlyList<ReconciliationFinding> Findings)
{
    public bool IsComplete => TableScanComplete && BlobScanComplete;
}
