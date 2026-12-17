namespace ReportFunctions.Models;

public sealed record ReportBlobScanResult(
    IReadOnlyList<ReportBlobDescriptor> Blobs,
    IReadOnlyList<ReconciliationFinding> Findings,
    bool IsComplete,
    ReconciliationScanFailure? Failure);
