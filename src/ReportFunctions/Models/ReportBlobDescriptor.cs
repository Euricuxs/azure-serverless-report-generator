namespace ReportFunctions.Models;

public sealed record ReportBlobDescriptor(
    string ContainerName,
    string BlobName,
    string? ContentType,
    long? ContentLength,
    DateTimeOffset? LastModified);
