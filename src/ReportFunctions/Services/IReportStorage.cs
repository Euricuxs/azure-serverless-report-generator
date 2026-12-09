using ReportFunctions.Models;

namespace ReportFunctions.Services;

public interface IReportStorage
{
    Task<ReportStorageReference> StoreAsync(
        ReportJob reportJob,
        GeneratedReport generatedReport,
        CancellationToken cancellationToken = default);
}
