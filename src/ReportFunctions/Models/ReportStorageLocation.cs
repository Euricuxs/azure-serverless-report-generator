namespace ReportFunctions.Models;

public sealed record ReportStorageLocation(
    string ContainerName,
    string BlobName);