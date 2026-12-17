using ReportFunctions.Models;

namespace ReportFunctions.Services;

public interface IReportBlobInspector
{
    Task<ReportBlobScanResult> EnumerateAsync(CancellationToken cancellationToken = default);

    Task<ReportBlobInspectionResult> InspectAsync(
        string blobName,
        CancellationToken cancellationToken = default);
}
