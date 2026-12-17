using ReportFunctions.Models;

namespace ReportFunctions.Services;

public interface IReportStatusScanner
{
    Task<ReportStatusScanResult> EnumerateAsync(CancellationToken cancellationToken = default);
}
