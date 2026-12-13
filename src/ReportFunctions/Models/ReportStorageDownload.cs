namespace ReportFunctions.Models;

public sealed record ReportStorageDownload(
    Stream Content,
    string? ContentType,
    long? ContentLength);