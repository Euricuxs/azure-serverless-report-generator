using ReportFunctions.Models;

namespace ReportFunctions.Services;

public interface IReportStorage
{
    Task<ReportStorageReference> StoreAsync(
        ReportJob reportJob,
        GeneratedReport generatedReport,
        CancellationToken cancellationToken = default);

    Task<ReportStorageDownload> DownloadAsync(
        ReportStorageLocation location,
        CancellationToken cancellationToken = default);
}
