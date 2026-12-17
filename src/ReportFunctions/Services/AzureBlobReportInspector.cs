using Azure;
using Azure.Storage.Blobs;
using Azure.Storage.Blobs.Models;
using Microsoft.Extensions.Options;
using ReportFunctions.Configuration;
using ReportFunctions.Logging;
using ReportFunctions.Models;

namespace ReportFunctions.Services;

public sealed class AzureBlobReportInspector : IReportBlobInspector
{
    private readonly BlobContainerClient containerClient;

    public AzureBlobReportInspector(
        BlobServiceClient blobServiceClient,
        IOptions<ReportStorageOptions> options)
    {
        ArgumentNullException.ThrowIfNull(blobServiceClient);
        ArgumentNullException.ThrowIfNull(options);
        var errors = ReportStorageOptions.Validate(options.Value);
        if (errors.Count > 0)
        {
            throw new InvalidOperationException(string.Join(" ", errors));
        }

        containerClient = blobServiceClient.GetBlobContainerClient(options.Value.ContainerName);
    }

    public async Task<ReportBlobScanResult> EnumerateAsync(CancellationToken cancellationToken = default)
    {
        var blobs = new List<ReportBlobDescriptor>();

        try
        {
            await foreach (var item in containerClient.GetBlobsAsync(
                traits: BlobTraits.None,
                states: BlobStates.None,
                prefix: null,
                cancellationToken: cancellationToken))
            {
                blobs.Add(ToDescriptor(item));
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception exception)
        {
            return new ReportBlobScanResult(
                blobs,
                Array.Empty<ReconciliationFinding>(),
                false,
                CreateFailure(exception, "BlobEnumeration"));
        }

        return new ReportBlobScanResult(blobs, Array.Empty<ReconciliationFinding>(), true, null);
    }

    public async Task<ReportBlobInspectionResult> InspectAsync(
        string blobName,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(blobName))
        {
            throw new ArgumentException("A Blob name is required.", nameof(blobName));
        }

        try
        {
            var response = await containerClient.GetBlobClient(blobName).GetPropertiesAsync(cancellationToken: cancellationToken);
            var properties = response.Value;
            return new ReportBlobInspectionResult(
                true,
                new ReportBlobDescriptor(
                    containerClient.Name,
                    blobName,
                    properties.ContentType,
                    properties.ContentLength,
                    properties.LastModified),
                null);
        }
        catch (RequestFailedException exception) when (exception.Status == 404)
        {
            return new ReportBlobInspectionResult(false, null, null);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception exception)
        {
            return new ReportBlobInspectionResult(
                false,
                null,
                CreateFailure(exception, "BlobInspection"));
        }
    }

    private ReportBlobDescriptor ToDescriptor(BlobItem item) => new(
        containerClient.Name,
        item.Name,
        item.Properties.ContentType,
        item.Properties.ContentLength,
        item.Properties.LastModified);

    private static ReconciliationScanFailure CreateFailure(Exception exception, string operation)
    {
        var metadata = ReportLog.DescribeException(exception);
        return new ReconciliationScanFailure(
            operation,
            "StorageInspection",
            metadata.ExceptionType,
            metadata.StatusCode,
            metadata.ErrorCode);
    }
}
