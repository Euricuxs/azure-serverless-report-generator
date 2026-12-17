namespace ReportFunctions.Models;

public sealed record ReconciliationScanFailure(
    string StorageOperation,
    string FailureCategory,
    string ExceptionType,
    int? StatusCode,
    string? ErrorCode);
