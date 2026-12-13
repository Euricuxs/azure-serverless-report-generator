using Azure;
using Azure.Storage.Blobs;
using Azure.Storage.Blobs.Models;
using Microsoft.Extensions.Options;
using ReportFunctions.Configuration;
using ReportFunctions.Models;

namespace ReportFunctions.Services;

public sealed class AzureBlobReportStorage : IReportStorage
{
    private readonly BlobServiceClient blobServiceClient;
    private readonly ReportStorageOptions options;

    public AzureBlobReportStorage(
        BlobServiceClient blobServiceClient,
        IOptions<ReportStorageOptions> options)
    {
        ArgumentNullException.ThrowIfNull(blobServiceClient);
        ArgumentNullException.ThrowIfNull(options);

        var validationErrors = ReportStorageOptions.Validate(options.Value);
        if (validationErrors.Count > 0)
        {
            throw new InvalidOperationException(string.Join(" ", validationErrors));
        }

        this.blobServiceClient = blobServiceClient;
        this.options = options.Value;
    }

    public async Task<ReportStorageReference> StoreAsync(
        ReportJob reportJob,
        GeneratedReport generatedReport,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(reportJob);
        ArgumentNullException.ThrowIfNull(generatedReport);
        cancellationToken.ThrowIfCancellationRequested();

        var containerClient = blobServiceClient.GetBlobContainerClient(options.ContainerName);
        await containerClient.CreateIfNotExistsAsync(cancellationToken: cancellationToken);

        var blobName = ReportBlobName.For(reportJob);
        var blobClient = containerClient.GetBlobClient(blobName);

        await using var contentStream = new MemoryStream(generatedReport.Content, writable: false);
        var uploadOptions = new BlobUploadOptions
        {
            HttpHeaders = new BlobHttpHeaders
            {
                ContentType = generatedReport.ContentType
            }
            // No request conditions are supplied, so Put Blob explicitly replaces
            // the existing block blob when a retry targets the same deterministic name.
        };

        await blobClient.UploadAsync(contentStream, uploadOptions, cancellationToken);

        return new ReportStorageReference(
            containerClient.Name,
            blobName,
            BlobUriSanitizer.RemoveQueryAndFragment(blobClient.Uri),
            generatedReport.ContentType,
            generatedReport.Content.LongLength);
    }

    public async Task<ReportStorageDownload> DownloadAsync(
        ReportStorageLocation location,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(location);
        ValidateLocation(location);
        cancellationToken.ThrowIfCancellationRequested();

        var blobClient = blobServiceClient
            .GetBlobContainerClient(location.ContainerName)
            .GetBlobClient(location.BlobName);

        try
        {
            var response = await blobClient.DownloadStreamingAsync(cancellationToken: cancellationToken);
            var download = response.Value;

            return new ReportStorageDownload(
                download.Content,
                download.Details.ContentType,
                download.Details.ContentLength);
        }
        catch (RequestFailedException exception) when (exception.Status == 404)
        {
            throw new ReportBlobNotFoundException();
        }
    }

    private void ValidateLocation(ReportStorageLocation location)
    {
        if (!string.Equals(location.ContainerName, options.ContainerName, StringComparison.Ordinal))
        {
            throw new ArgumentException("The report storage container is invalid.", nameof(location));
        }

        if (string.IsNullOrWhiteSpace(location.BlobName) ||
            location.BlobName.StartsWith("/", StringComparison.Ordinal) ||
            location.BlobName.Contains('\\', StringComparison.Ordinal) ||
            location.BlobName.Any(char.IsControl) ||
            location.BlobName.Split('/').Any(segment => segment is "." or ".."))
        {
            throw new ArgumentException("The report storage Blob name is invalid.", nameof(location));
        }
    }
}
