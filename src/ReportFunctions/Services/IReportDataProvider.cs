using ReportFunctions.Models;

namespace ReportFunctions.Services;

public interface IReportDataProvider
{
    string ReportType { get; }

    Task<ReportDataSet> GetDataAsync(
        ReportJob reportJob,
        CancellationToken cancellationToken = default);
}
