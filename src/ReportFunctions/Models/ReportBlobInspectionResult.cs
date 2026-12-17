namespace ReportFunctions.Models;

public sealed record ReportBlobInspectionResult(
    bool Exists,
    ReportBlobDescriptor? Blob,
    ReconciliationScanFailure? Failure);
