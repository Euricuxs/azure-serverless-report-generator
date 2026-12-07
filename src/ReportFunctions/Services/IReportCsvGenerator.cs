using ReportFunctions.Models;

namespace ReportFunctions.Services;

public interface IReportCsvGenerator
{
    Task<GeneratedReport> GenerateAsync(
        ReportJob reportJob,
        CancellationToken cancellationToken = default);
}
