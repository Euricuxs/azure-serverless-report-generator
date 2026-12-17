namespace ReportFunctions.Models;

public sealed record ReportStatusScanResult(
    IReadOnlyList<ReportStatusRecord> Records,
    IReadOnlyList<ReconciliationFinding> Findings,
    bool IsComplete,
    ReconciliationScanFailure? Failure);
