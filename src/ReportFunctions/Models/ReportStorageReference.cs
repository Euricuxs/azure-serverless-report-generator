namespace ReportFunctions.Models;

public sealed record ReportStorageReference(
    string ContainerName,
    string BlobName,
    Uri BlobUri,
    string ContentType,
    long ContentLength);
